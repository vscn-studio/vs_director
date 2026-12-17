using System.Diagnostics;
using Vintagestory.API.MathTools;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private readonly Queue<ChunkKey> pendingInitialWorldCapture = new();
    private readonly HashSet<ChunkKey> pendingInitialWorldCaptureKeys = new();
    private readonly HashSet<ChunkKey> initialWorldCaptureKeys = new();
    private readonly Queue<ChunkKey> pendingWorldCapture = new();
    private readonly HashSet<ChunkKey> pendingWorldCaptureKeys = new();
    private readonly HashSet<(int X, int Y, int Z)> recordingSnapshotChunkCoordinates = new();
    private readonly HashSet<(int X, int Y, int Z)> scheduledWorldCaptureCoordinates = new();
    private double nextWorldCaptureScan;
    private bool recordingStopDrainPending;

    private void CaptureAdditionalWorldChunks()
    {
        if (recording is not { } active || recordingPaused || !CaptureWorld || applyingReplayState) return;
        var timer = Stopwatch.StartNew();
        int attempts = 0;
        CaptureInitialWorldChunks(timer, ref attempts);
        if (recordingElapsedSeconds >= nextWorldCaptureScan)
        {
            nextWorldCaptureScan = recordingElapsedSeconds + .5;
            var centers = new List<(double X, double Y, double Z, int Dimension)>();
            if (capi.World.Player?.Entity is { } player)
                centers.Add((player.Pos.X, player.Pos.Y, player.Pos.Z, player.Pos.Dimension));
            if (controller.CurrentPose is { } camera)
                centers.Add((camera.X, camera.Y, camera.Z, camera.Dimension));
            foreach (var chunk in DirectorReplayCaptureArea.MissingChunks(active.WorldSnapshot, centers,
                Math.Clamp(config.ReplaySnapshotRadiusChunks, 0, 16),
                recordingSnapshotChunkCoordinates, scheduledWorldCaptureCoordinates))
            {
                ChunkKey key = new(chunk.X, chunk.Y, chunk.Z, active.WorldSnapshot.Dimension);
                if (pendingWorldCaptureKeys.Add(key))
                {
                    scheduledWorldCaptureCoordinates.Add((chunk.X, chunk.Y, chunk.Z));
                    pendingWorldCapture.Enqueue(key);
                }
            }
        }
        if (pendingInitialWorldCapture.Count > 0) return;
        while (attempts < 4 && pendingWorldCapture.Count > 0)
        {
            if (attempts > 0 && timer.Elapsed.TotalMilliseconds >= 4) break;
            ChunkKey key = pendingWorldCapture.Dequeue();
            if (!pendingWorldCaptureKeys.Contains(key)) continue;
            attempts++;
            CaptureScheduledChunk(key, pendingWorldCaptureKeys, initial: false);
        }
    }

    private void CaptureInitialWorldChunks()
    {
        var timer = Stopwatch.StartNew();
        int attempts = 0;
        CaptureInitialWorldChunks(timer, ref attempts);
    }

    private void DrainInitialWorldCaptureSynchronously()
    {
        while (pendingInitialWorldCapture.TryDequeue(out ChunkKey key))
            CaptureScheduledChunk(key, pendingInitialWorldCaptureKeys, initial: true);
        while (pendingWorldCapture.TryDequeue(out ChunkKey key))
            CaptureScheduledChunk(key, pendingWorldCaptureKeys, initial: false);
    }

    private bool HasPendingWorldCapture
        => pendingInitialWorldCapture.Count > 0 || pendingWorldCapture.Count > 0;

    private void CaptureStopDrainWorldChunks()
    {
        var timer = Stopwatch.StartNew();
        int attempts = 0;
        CaptureInitialWorldChunks(timer, ref attempts);
        while (attempts < 4 && pendingWorldCapture.Count > 0)
        {
            if (attempts > 0 && timer.Elapsed.TotalMilliseconds >= 4) break;
            ChunkKey key = pendingWorldCapture.Dequeue();
            if (!pendingWorldCaptureKeys.Contains(key)) continue;
            attempts++;
            CaptureScheduledChunk(key, pendingWorldCaptureKeys, initial: false);
        }
    }

    private void CaptureInitialWorldChunks(Stopwatch timer, ref int attempts)
    {
        while (attempts < 4 && pendingInitialWorldCapture.Count > 0)
        {
            if (attempts > 0 && timer.Elapsed.TotalMilliseconds >= 4) break;
            ChunkKey key = pendingInitialWorldCapture.Dequeue();
            if (!pendingInitialWorldCaptureKeys.Contains(key)) continue;
            attempts++;
            CaptureScheduledChunk(key, pendingInitialWorldCaptureKeys, initial: true);
        }
    }

    private void CaptureScheduledChunk(ChunkKey key, HashSet<ChunkKey> scheduledKeys, bool initial)
    {
        // An arrival notification can invalidate a pending initial baseline.
        if (!scheduledKeys.Contains(key)) return;
        // The membership flags determine both the initial timestamp and whether
        // an already scheduled chunk may finish while recording is paused.
        try
        {
            if (!recordingSnapshotChunks.ContainsKey(key)) CaptureRecordingChunk(key);
        }
        finally
        {
            scheduledKeys.Remove(key);
            if (initial) initialWorldCaptureKeys.Remove(key);
            scheduledWorldCaptureCoordinates.Remove((key.X, key.Y, key.Z));
        }
    }

    // Capture before the first write, including all blocks in a tree's chunk.
    // Tick capture alone can lose a fast block change immediately after moving.
    internal void CaptureBlockBeforeChange(BlockPos position)
    {
        if (recording is not { } active || !CaptureWorld || !ShouldTrackDirectBlockChanges
            || !WithinObservedCaptureWorld(active, position)) return;
        ChunkKey key = ChunkKey.FromBlock(BlockKey.From(position));
        bool scheduledForSnapshot = pendingInitialWorldCaptureKeys.Contains(key) || pendingWorldCaptureKeys.Contains(key);
        if (recordingStopDrainPending && !scheduledForSnapshot) return;
        if (recordingPaused && !recordingStopDrainPending && !scheduledForSnapshot) return;
        CaptureRecordingChunk(key);
    }

    private bool CaptureRecordingChunk(ChunkKey key)
    {
        if (recording is not { } active
            || (recordingPaused && !recordingStopDrainPending
                && !pendingInitialWorldCaptureKeys.Contains(key) && !pendingWorldCaptureKeys.Contains(key))
            || !CaptureWorld || applyingReplayState
            || key.Dimension != active.WorldSnapshot.Dimension || key.Y < 0
            || key.Y * 32 >= active.WorldSnapshot.MapSizeY) return false;
        if (recordingSnapshotChunks.ContainsKey(key)) return true;
        var addition = new DirectorReplayWorldSnapshot { Dimension = key.Dimension };
        double capturedAtSeconds = initialWorldCaptureKeys.Contains(key) ? 0d : recordingElapsedSeconds;
        if (!DirectorReplayWorldCapture.CaptureChunk(capi, game, addition, key.X, key.Y, key.Z, capturedAtSeconds))
            return false;
        var captured = addition.Chunks.Single();
        active.WorldSnapshot.FollowCaptureArea = true;
        active.WorldSnapshot.Chunks.Add(captured);
        active.WorldSnapshot.BlockEntities.AddRange(addition.BlockEntities);
        foreach (DirectorReplayBlockEntitySnapshot blockEntity in addition.BlockEntities)
        {
            recordingBlockEntities[BlockKey.From(blockEntity)] = new CachedBlockEntity(
                blockEntity.ClassName,
                CloneBytes(blockEntity.Data));
        }
        recordingSnapshotChunks.Add(key, captured);
        recordingSnapshotChunkCoordinates.Add((key.X, key.Y, key.Z));
        active.IncludesWorldSnapshot = true;
        active.CaptureScope = DirectorReplayDocument.ClientWorldCaptureScope;
        return true;
    }

    private DirectorReplayWorldSnapshot BeginInitialWorldCapture(int radiusChunks, CameraPreset? cameraCenter)
    {
        pendingInitialWorldCapture.Clear();
        pendingInitialWorldCaptureKeys.Clear();
        initialWorldCaptureKeys.Clear();
        DirectorReplayWorldSnapshot snapshot = DirectorReplayWorldCapture.CreateScheduledCapture(
            capi,
            radiusChunks,
            cameraCenter,
            (target, chunkX, chunkY, chunkZ) =>
            {
                ChunkKey key = new(chunkX, chunkY, chunkZ, target.Dimension);
                pendingInitialWorldCapture.Enqueue(key);
                pendingInitialWorldCaptureKeys.Add(key);
                initialWorldCaptureKeys.Add(key);
                scheduledWorldCaptureCoordinates.Add((chunkX, chunkY, chunkZ));
            });
        return snapshot;
    }
}
