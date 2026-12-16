using System.Buffers;
using VSDirector.Compatibility;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Data;

namespace VSDirector.Replay;

internal static class DirectorReplayWorldCapture
{
    private const int ChunkSize = GlobalConstants.ChunkSize;
    private const int ChunkBlockCount = ChunkSize * ChunkSize * ChunkSize;

    public static DirectorReplayWorldSnapshot Capture(
        ICoreClientAPI capi,
        ClientMain game,
        int requestedRadiusChunks,
        CameraPreset? cameraCenter = null)
    {
        DirectorReplayWorldSnapshot snapshot = CreateScheduledCapture(
            capi,
            requestedRadiusChunks,
            cameraCenter,
            (target, chunkX, chunkY, chunkZ) => CaptureChunk(capi, game, target, chunkX, chunkY, chunkZ, 0));
        return snapshot;
    }

    internal static DirectorReplayWorldSnapshot CreateScheduledCapture(
        ICoreClientAPI capi,
        int requestedRadiusChunks,
        CameraPreset? cameraCenter,
        Action<DirectorReplayWorldSnapshot, int, int, int> scheduleChunk)
    {
        ArgumentNullException.ThrowIfNull(scheduleChunk);
        if (capi.World.Player?.Entity is not { } player)
        {
            return new DirectorReplayWorldSnapshot();
        }

        bool useCameraCenter = cameraCenter is not null
            && double.IsFinite(cameraCenter.X)
            && double.IsFinite(cameraCenter.Z);
        int dimension = useCameraCenter ? cameraCenter!.Dimension : player.Pos.Dimension;
        double centerX = useCameraCenter ? cameraCenter!.X : player.Pos.X;
        double centerZ = useCameraCenter ? cameraCenter!.Z : player.Pos.Z;
        int centerChunkX = (int)Math.Floor(centerX / ChunkSize);
        int centerChunkZ = (int)Math.Floor(centerZ / ChunkSize);
        int radius = Math.Clamp(requestedRadiusChunks, 0, 16);
        int verticalChunks = Math.Max(1, (capi.World.MapSizeY + ChunkSize - 1) / ChunkSize);
        DirectorReplayWorldSnapshot snapshot = new()
        {
            Dimension = dimension,
            CenterChunkX = centerChunkX,
            CenterChunkZ = centerChunkZ,
            RadiusChunks = radius,
            MapSizeY = capi.World.MapSizeY,
            FollowCaptureArea = true
        };
        var playerChunk = player.Pos.Dimension == dimension
            ? (
                X: (int)Math.Floor(player.Pos.X / ChunkSize),
                Y: (int)Math.Floor(player.Pos.Y / ChunkSize),
                Z: (int)Math.Floor(player.Pos.Z / ChunkSize))
            : ((int X, int Y, int Z)?)null;
        var cameraChunk = useCameraCenter && cameraCenter!.Dimension == dimension
            ? (
                X: (int)Math.Floor(cameraCenter.X / ChunkSize),
                Y: (int)Math.Floor(cameraCenter.Y / ChunkSize),
                Z: (int)Math.Floor(cameraCenter.Z / ChunkSize))
            : ((int X, int Y, int Z)?)null;
        var orderedChunks = new List<(int X, int Y, int Z, long Distance)>(
            checked((radius * 2 + 1) * (radius * 2 + 1) * verticalChunks));
        for (int chunkZ = centerChunkZ - radius; chunkZ <= centerChunkZ + radius; chunkZ++)
            for (int chunkX = centerChunkX - radius; chunkX <= centerChunkX + radius; chunkX++)
                for (int chunkY = 0; chunkY < verticalChunks; chunkY++)
                {
                    long distance = long.MaxValue;
                    if (playerChunk is { } playerAt)
                    {
                        distance = ChunkDistanceSquared(chunkX, chunkY, chunkZ, playerAt);
                    }
                    if (cameraChunk is { } cameraAt)
                    {
                        distance = Math.Min(distance, ChunkDistanceSquared(chunkX, chunkY, chunkZ, cameraAt));
                    }
                    orderedChunks.Add((chunkX, chunkY, chunkZ, distance));
                }
        orderedChunks.Sort(static (left, right) =>
        {
            int byDistance = left.Distance.CompareTo(right.Distance);
            if (byDistance != 0) return byDistance;
            int byY = left.Y.CompareTo(right.Y);
            if (byY != 0) return byY;
            int byZ = left.Z.CompareTo(right.Z);
            return byZ != 0 ? byZ : left.X.CompareTo(right.X);
        });
        foreach (var chunk in orderedChunks)
            scheduleChunk(snapshot, chunk.X, chunk.Y, chunk.Z);
        return snapshot;
    }

    private static long ChunkDistanceSquared(int x, int y, int z, (int X, int Y, int Z) center)
    {
        long dx = x - (long)center.X;
        long dy = y - (long)center.Y;
        long dz = z - (long)center.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    // Shared by the initial snapshot, bounded moving-area capture and the
    // pre-mutation hook. Never retain references to mutable game chunk storage.
    internal static bool CaptureChunk(ICoreClientAPI capi, ClientMain game,
        DirectorReplayWorldSnapshot snapshot, int chunkX, int chunkY, int chunkZ, double time)
    {
        int dimension = snapshot.Dimension;
        IWorldChunk? chunk = game.WorldMap.GetChunk(chunkX,
            chunkY + dimension * GlobalConstants.DimensionSizeInChunks, chunkZ);
        if (chunk is null || chunk.Disposed || (!chunk.Unpack_ReadOnly() && chunk.Data is null)) return false;
        IChunkBlocks? data = chunk.Data;
        if (data is null) return false;
        int[] solid = ArrayPool<int>.Shared.Rent(ChunkBlockCount);
        int[] fluid = ArrayPool<int>.Shared.Rent(ChunkBlockCount);
        try
        {
            data.TakeBulkReadLock();
            try
            {
                for (int index = 0; index < ChunkBlockCount; index++)
                {
                    solid[index] = data.GetBlockIdUnsafe(index);
                    fluid[index] = data.GetFluid(index);
                }
            }
            finally { data.ReleaseBulkReadLock(); }
            snapshot.Chunks.Add(new DirectorReplayChunkSnapshot
            {
                ChunkX = chunkX, ChunkY = chunkY, ChunkZ = chunkZ, CapturedAtSeconds = time,
                SolidRuns = DirectorReplayChunkCodec.Encode(solid.AsSpan(0, ChunkBlockCount)),
                FluidRuns = DirectorReplayChunkCodec.Encode(fluid.AsSpan(0, ChunkBlockCount))
            });
        }
        finally
        {
            ArrayPool<int>.Shared.Return(solid);
            ArrayPool<int>.Shared.Return(fluid);
        }
        foreach (BlockEntity blockEntity in DirectorGameCompatibility.BlockEntities(chunk))
        {
            BlockPos position = blockEntity.Pos.Copy();
            if (position.dimension != dimension)
            {
                position.dimension = dimension;
                position.Y %= BlockPos.DimensionBoundary;
            }
            try { snapshot.BlockEntities.Add(DirectorReplaySerialization.CaptureBlockEntity(capi, position, blockEntity)); }
            catch (Exception exception)
            {
                capi.Logger.Warning("VS Director: could not snapshot block entity at {0}: {1}", position, exception.Message);
            }
        }
        return true;
    }
}
