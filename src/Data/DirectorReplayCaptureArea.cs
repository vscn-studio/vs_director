namespace VSDirector.Data;

/// <summary>Prioritize uncaptured chunks near the player and director camera as recording moves.</summary>
public static class DirectorReplayCaptureArea
{
    public static IReadOnlyList<(int X, int Y, int Z)> MissingChunks(DirectorReplayWorldSnapshot snapshot,
        IEnumerable<(double X, double Y, double Z, int Dimension)> centers, int radius)
        => MissingChunks(snapshot, centers, radius, null, null);

    internal static IReadOnlyList<(int X, int Y, int Z)> MissingChunks(DirectorReplayWorldSnapshot snapshot,
        IEnumerable<(double X, double Y, double Z, int Dimension)> centers, int radius,
        ISet<(int X, int Y, int Z)>? knownChunks, ISet<(int X, int Y, int Z)>? scheduledChunks)
    {
        radius = Math.Clamp(radius, 0, 16);
        HashSet<(int X, int Y, int Z)>? known = null;
        if (knownChunks is null)
        {
            known = new HashSet<(int X, int Y, int Z)>();
            foreach (DirectorReplayChunkSnapshot chunk in snapshot.Chunks)
                known.Add((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ));
        }
        var missing = new Dictionary<(int X, int Y, int Z), int>();
        int height = Math.Max(1, (snapshot.MapSizeY + 31) / 32);
        foreach (var center in centers)
        {
            if (center.Dimension != snapshot.Dimension || !double.IsFinite(center.X)
                || !double.IsFinite(center.Y) || !double.IsFinite(center.Z)) continue;
            int cx = (int)Math.Floor(center.X / 32), cy = (int)Math.Floor(center.Y / 32), cz = (int)Math.Floor(center.Z / 32);
            for (int z = cz - radius; z <= cz + radius; z++)
                for (int x = cx - radius; x <= cx + radius; x++)
                    for (int y = 0; y < height; y++)
                    {
                        var key = (x, y, z);
                        if ((knownChunks?.Contains(key) ?? known!.Contains(key))
                            || scheduledChunks?.Contains(key) == true) continue;
                        int distance = Math.Abs(x - cx) + Math.Abs(z - cz) + Math.Abs(y - cy);
                        if (!missing.TryGetValue(key, out int previous) || distance < previous) missing[key] = distance;
                    }
        }
        return missing.OrderBy(item => item.Value).Select(item => item.Key).ToArray();
    }
}
