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
    private readonly List<CaptureCandidate> captureScan = new(), captureCandidates = new();
    private bool captureOrderDirty;
    private readonly MemoryStream captureItemBytes = new(1024);
    private BinaryWriter? captureItemWriter;
    private long recordingRecoveredMotionSamples;
    private ActorCaptureScratch? captureScratch;

    // Only borrowed until the current pose has been copied into the session.
    // Standalone actions and preview ghosts retain independently owned samples.
    private sealed class ActorCaptureScratch
    {
        internal readonly DirectorReplayActorSample Pose = new();
        internal readonly AnimationCaptureBuffer Primary = new(), ThirdPerson = new();
        private readonly List<byte[]> emptyEquipment = new(), emptyBackpack = new();

        internal DirectorReplayActorSample Prepare()
        {
            Pose.Animations.Clear();
            // Inventory lists belong to their watches. Detach, never clear them.
            Pose.EquipmentItems = emptyEquipment;
            Pose.BackpackItems = emptyBackpack;
            Pose.RightHandItem = Pose.LeftHandItem = Array.Empty<byte>();
            Pose.HasItemRenderState = false;
            Pose.ItemRenderElapsedMilliseconds = Pose.ItemTouchGroundAgeMilliseconds = 0;
            Pose.ItemScaleRandom = Pose.ItemYawRandom = Pose.ItemRenderAccumulator = 0f;
            Pose.ItemRenderXAngle = Pose.ItemRenderYAngle = Pose.ItemRenderZAngle = 0f;
            return Pose;
        }
    }

    private sealed class AnimationCaptureBuffer
    {
        internal readonly List<DirectorReplayAnimationSample> States = new();
        private readonly List<DirectorReplayAnimationSample> layers = new();

        internal DirectorReplayAnimationSample Next()
        {
            int index = States.Count;
            if (index == layers.Count) layers.Add(new());
            DirectorReplayAnimationSample state = layers[index];
            state.ElementWeights.Clear();
            state.ElementBlendModes.Clear();
            States.Add(state);
            return state;
        }
    }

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
        // A mod callback may synchronously trigger another spawn during capture.
        ActorCaptureScratch? scratch = recordingSession is null ? null : captureScratch ?? new();
        captureScratch = null;
        try
        {
            var sample = CaptureSample(entity, time, scratch);
            if (motion?.Buffer is not null && recoveryBudget > 0 && recoveryTicks > 0
                && recordingSession?.ReadBeforeGap(track, time, Math.Max(.1d, 1.75d / recording!.SampleRate)) is { } previous)
            {
                RecoverActorMotion(motion.Buffer, track, previous, sample, ref recoveryBudget, ref recoveryTicks);
            }
            StoreRecordingSample(track, sample);
        }
        finally { captureScratch = scratch; }
    }

    // Only allocate the callback on a real gap, never on the regular sampling path.
    private void RecoverActorMotion(DirectorReplayServerMotionBuffer buffer, DirectorReplayActorTrack track,
        DirectorReplayActorSample previous, DirectorReplayActorSample sample, ref int recoveryBudget, ref long recoveryTicks)
    {
        long started = Stopwatch.GetTimestamp();
        int recovered = buffer.Recover(track, sample, Math.Min(64, recoveryBudget), started + recoveryTicks,
            previous, recoveredSample => StoreRecordingSample(track, recoveredSample));
        recoveryTicks -= Stopwatch.GetTimestamp() - started;
        recoveryBudget -= recovered;
        recordingRecoveredMotionSamples += recovered;
        // The old rendered position can still trail the packets just drained
        // after a stall. Use the latest native position for this boundary.
        if (recovered == 0) buffer.TryApplyLatest(previous.TimeSeconds, sample.TimeSeconds, sample);
    }

    private void StoreRecordingSample(DirectorReplayActorTrack track, DirectorReplayActorSample sample)
    {
        if (recordingSession is null)
        {
            // A re-entrant stop can detach the session while a scratch-backed
            // capture is in progress. Transfer ownership before the buffer is reused.
            AddOrReplaceSample(track, sample.DeepClone());
            return;
        }
        recordingSession.Capture(track, sample);
    }

    private void PruneServerMotionCaptures(double time)
    {
        expiredServerMotionCaptures.Clear();
        foreach (var pair in serverMotionCaptures)
            if (pair.Value.LastCapture != time) expiredServerMotionCaptures.Add(pair.Key);
        foreach (long id in expiredServerMotionCaptures) serverMotionCaptures.Remove(id);
    }

    private const int TransientPriority = 32;
    private readonly record struct CaptureCandidate(Entity Entity, long Id, int Priority);

    // Recheck eligibility on every pass. Items can die and falling blocks can
    // stop rendering without a change to the client's loaded entity table.
    private int RefreshCaptureCandidates()
    {
        int count = 0, transients = 0, reserveEligible = 0;
        // With no cap, movement never changes eligibility. Avoid distance
        // calculations and re-sorts when the player or camera crosses a band.
        bool unlimited = CaptureMaxActors == DirectorReplayActorSchedulingPolicy.UnlimitedActors;
        var player = unlimited ? null : game.EntityPlayer?.Pos;
        var camera = unlimited ? null : controller?.CapturePosition;
        foreach (Entity entity in game.LoadedEntities.Values)
        {
            if (!TryGetRecordingEligibility(entity, out bool ghost)) continue;
            int priority = CapturePriority(entity, ghost, player, camera);
            if (priority >= TransientPriority) reserveEligible++;
            if (priority == TransientPriority) transients++;
            if (count < captureScan.Count)
            {
                CaptureCandidate previous = captureScan[count];
                if (!ReferenceEquals(previous.Entity, entity) || previous.Id != entity.EntityId
                    || previous.Priority != priority)
                {
                    captureOrderDirty = true;
                    captureScan[count] = new(entity, entity.EntityId, priority);
                }
            }
            else
            {
                captureOrderDirty = true;
                captureScan.Add(new(entity, entity.EntityId, priority));
            }
            count++;
        }
        if (count < captureScan.Count)
        {
            captureOrderDirty = true;
            captureScan.RemoveRange(count, captureScan.Count - count);
        }
        if (captureOrderDirty)
        {
            captureCandidates.Clear();
            captureCandidates.AddRange(captureScan);
            captureCandidates.Sort(static (left, right) => left.Priority != right.Priority
                ? right.Priority.CompareTo(left.Priority) : left.Id.CompareTo(right.Id));
            // Actors outside the current capacity still count as loaded when
            // deciding whether to close a lifetime as a despawn.
            recordingLoadedEntityIds.Clear();
            foreach (var candidate in captureScan) recordingLoadedEntityIds.Add(candidate.Id);
            captureOrderDirty = false;
        }
        if (unlimited) return count;
        // Players, workflow actors and transients sort ahead of ordinary actors.
        // Cut the sorted list once for both pose samples and state checkpoints.
        int maximum = Math.Clamp(CaptureMaxActors, 1, 2048);
        int stableLimit = maximum - DirectorReplayActorSchedulingPolicy.ResolveTransientActorReserve(maximum);
        return Math.Min(Math.Min(count, maximum), Math.Max(reserveEligible, stableLimit + transients));
    }

    // Rank by coarse distance bands to avoid a re-sort for every small movement.
    // Mods often represent placed objects as ordinary entities, sometimes even
    // reporting IsCreature. A distant herd must not crowd them out of the shot.
    private static int CapturePriority(Entity entity, bool ghost, EntityPos? player,
        (double X, double Y, double Z, int Dimension)? camera)
    {
        if (ghost) return 64;
        if (entity is EntityPlayer) return 48;
        if (IsReusableTransientCaptureEntity(entity)) return TransientPriority;
        if (player is null && camera is null) return entity.IsCreature ? 1 : 0;
        var pos = entity.Pos;
        double distance = double.PositiveInfinity;
        if (player is not null && player.Dimension == pos.Dimension)
            distance = pos.SquareDistanceTo(player);
        if (camera is { } view && view.Dimension == pos.Dimension)
        {
            double x = pos.X - view.X, y = pos.Y - view.Y, z = pos.Z - view.Z;
            distance = Math.Min(distance, x * x + y * y + z * z);
        }
        int band = distance <= 16 * 16 ? 4 : distance <= 32 * 32 ? 3
            : distance <= 64 * 64 ? 2 : distance <= 96 * 96 ? 1 : 0;
        int prop = band > 0 && entity is not EntityAgent ? 2 : 0;
        return band * 4 + prop + (entity.IsCreature ? 1 : 0);
    }

    private void ClearCaptureCandidates()
    {
        captureScan.Clear();
        captureCandidates.Clear();
        recordingLoadedEntityIds.Clear();
        captureOrderDirty = false;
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
