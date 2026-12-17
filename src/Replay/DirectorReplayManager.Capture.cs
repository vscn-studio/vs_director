using System.Diagnostics;
using System.IO;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private readonly DirectorReplayCaptureClock captureClock = new();
    private readonly Dictionary<long, ServerMotionCapture> serverMotionCaptures = new();
    private readonly List<long> expiredServerMotionCaptures = new();
    private readonly List<Entity> captureCandidates = new();
    private Comparison<Entity>? captureCandidateComparison;
    private readonly MemoryStream captureItemBytes = new(1024);
    private BinaryWriter? captureItemWriter;
    private long recordingRecoveredMotionSamples;

    private sealed class ServerMotionCapture(Entity entity)
    {
        internal readonly Entity Entity = entity;
        internal DirectorReplayServerMotionBuffer? Buffer;
        internal double LastCapture;
    }

    private double SynchronizeCaptureClock()
    {
        double previous = recordingElapsedSeconds;
        recordingElapsedSeconds = Math.Max(previous, captureClock.Seconds(game.InWorldEllapsedMs));
        return recordingElapsedSeconds - previous;
    }

    // Called on the client main thread before native interpolation can discard
    // queued packets. Never serializes entities or adds replay samples here.
    internal void CaptureServerMotion(Entity entity, bool teleport)
    {
        if (recording is null || recordingPaused || applyingReplayState
            || !serverMotionCaptures.TryGetValue(entity.EntityId, out ServerMotionCapture? capture)
            || !ReferenceEquals(entity, capture.Entity)) return;
        var pos = entity.Pos;
        EntityAgent? agent = entity as EntityAgent;
        (capture.Buffer ??= new()).Add(new DirectorReplayServerMotion(
            entity.Attributes.GetInt("tick"), captureClock.Seconds(game.InWorldEllapsedMs),
            pos.X, pos.Y, pos.Z, pos.Dimension, pos.Yaw, pos.Pitch, pos.Roll,
            pos.HeadYaw, pos.HeadPitch, agent?.BodyYawServer ?? pos.Yaw,
            pos.Motion.X, pos.Motion.Y, pos.Motion.Z, agent?.ServerControls.ToInt() ?? 0, teleport));
    }

    private void CaptureActorFrame(Entity entity, DirectorReplayActorTrack track, double time,
        ref int recoveryBudget, ref long recoveryTicks)
    {
        bool remote = entity.EntityId != capi.World.Player?.Entity?.EntityId
            && !actionWorkflowRecordingGhosts.ContainsKey(entity);
        ServerMotionCapture? motion = null;
        if (remote)
        {
            if (!serverMotionCaptures.TryGetValue(entity.EntityId, out motion)
                || !ReferenceEquals(motion.Entity, entity))
                serverMotionCaptures[entity.EntityId] = motion = new ServerMotionCapture(entity);
            motion.LastCapture = time;
        }
        DirectorReplayActorSample? previous = recordingLatestSamples.TryGetValue(track, out var lastSample)
            ? lastSample
            : track.Samples.Count > 0 ? track.Samples[^1] : null;
        DirectorReplayActorSample sample;
        capturingInventoryFor = entity as EntityPlayer;
        try { sample = CaptureSample(entity, time, previous); }
        finally { capturingInventoryFor = null; }
        if (motion?.Buffer is not null && previous is not null && recoveryBudget > 0 && recoveryTicks > 0
            && time - previous.TimeSeconds > Math.Max(.1d, 1.75d / recording!.SampleRate))
        {
            long started = Stopwatch.GetTimestamp();
            int recovered = motion.Buffer.Recover(
                track,
                sample,
                Math.Min(64, recoveryBudget),
                started + recoveryTicks,
                previous,
                recoveredSample => StoreRecordingSample(track, recoveredSample));
            recoveryTicks -= Stopwatch.GetTimestamp() - started;
            recoveryBudget -= recovered;
            recordingRecoveredMotionSamples += recovered;
            // The old rendered position can still trail the packets just drained
            // after a stall. Use the latest native position for this boundary.
            _ = recovered > 0 || motion.Buffer.TryApplyLatest(previous.TimeSeconds, time, sample);
        }
        StoreRecordingSample(track, sample);
    }

    private void StoreRecordingSample(DirectorReplayActorTrack track, DirectorReplayActorSample sample)
    {
        if (recordingSession is null)
        {
            AddOrReplaceSample(track, sample);
            return;
        }
        if (recordingLatestSamples.TryGetValue(track, out var previous) && sample.HasPlayerState)
        {
            if (ItemDataEquals(previous.RightHandItem, sample.RightHandItem)) sample.RightHandItem = previous.RightHandItem;
            if (ItemDataEquals(previous.LeftHandItem, sample.LeftHandItem)) sample.LeftHandItem = previous.LeftHandItem;
        }
        recordingSession.Capture(track, sample);
        recordingLatestSamples[track] = sample;
    }

    private void PruneServerMotionCaptures(double time)
    {
        expiredServerMotionCaptures.Clear();
        foreach (var pair in serverMotionCaptures)
            if (pair.Value.LastCapture != time) expiredServerMotionCaptures.Add(pair.Key);
        foreach (long id in expiredServerMotionCaptures) serverMotionCaptures.Remove(id);
        PruneInventoryCaptures(time);
    }

    private int CompareCaptureCandidates(Entity left, Entity right)
    {
        int value = actionWorkflowRecordingGhosts.ContainsKey(right).CompareTo(actionWorkflowRecordingGhosts.ContainsKey(left));
        if (value != 0) return value;
        value = (right is EntityPlayer).CompareTo(left is EntityPlayer);
        if (value != 0) return value;
        value = IsReusableTransientCaptureEntity(right).CompareTo(IsReusableTransientCaptureEntity(left));
        if (value != 0) return value;
        value = right.IsCreature.CompareTo(left.IsCreature);
        return value != 0 ? value : left.EntityId.CompareTo(right.EntityId);
    }

    private byte[] SerializeCaptureItem(ItemStack? stack, byte[]? previous)
    {
        if (stack is null) return Array.Empty<byte>();
        try
        {
            captureItemBytes.Position = 0;
            captureItemBytes.SetLength(0);
            captureItemWriter ??= new BinaryWriter(captureItemBytes, System.Text.Encoding.UTF8, leaveOpen: true);
            stack.ToBytes(captureItemWriter);
            captureItemWriter.Flush();
            ReadOnlySpan<byte> bytes = captureItemBytes.GetBuffer().AsSpan(0, checked((int)captureItemBytes.Length));
            return previous is not null && bytes.SequenceEqual(previous) ? previous : bytes.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
        finally
        {
            // A modded item may contain a huge attribute payload. Keep the
            // ordinary scratch buffer small after serializing it.
            if (captureItemBytes.Capacity > 1024 * 1024)
            {
                captureItemBytes.SetLength(0);
                captureItemBytes.Capacity = 1024;
            }
        }
    }

    private List<byte[]> SerializeCaptureInventory(IInventory? inventory, List<byte[]>? previous)
    {
        int count = inventory?.Count ?? 0;
        List<byte[]>? changed = previous?.Count == count ? null : new List<byte[]>(count);
        for (int index = 0; index < count; index++)
        {
            byte[]? old = previous is not null && index < previous.Count ? previous[index] : null;
            byte[] bytes = SerializeCaptureItem(inventory![index]?.Itemstack, old);
            if (changed is null && !ReferenceEquals(bytes, old))
            {
                changed = new List<byte[]>(count);
                for (int copied = 0; copied < index; copied++) changed.Add(previous![copied]);
            }
            changed?.Add(bytes);
        }
        return changed ?? previous!;
    }
}
