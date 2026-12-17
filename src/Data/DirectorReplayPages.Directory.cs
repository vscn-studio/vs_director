namespace VSDirector.Data;

public sealed partial class DirectorReplayPages
{
    private static List<ChunkIndex> BuildChunkIndex(Header h)
    {
        var snapshot = h.Document.WorldSnapshot;
        var chunks = new Dictionary<(int X, int Y, int Z, int Dimension), (int Terrain, List<int> Pages)>();
        for (int i = 0; i < snapshot.Chunks.Count; i++)
        {
            var terrain = snapshot.Chunks[i];
            chunks.Add((terrain.ChunkX, terrain.ChunkY, terrain.ChunkZ, snapshot.Dimension), (i, new()));
        }
        for (int i = 0; i < h.BlockEntityGroups.Count; i++)
        {
            var entity = snapshot.BlockEntities[h.BlockEntityGroups[i][0]];
            var key = (entity.X >> 5, entity.Y >> 5, entity.Z >> 5, entity.Dimension);
            if (!chunks.TryGetValue(key, out var chunk)) chunks.Add(key, chunk = (-1, new()));
            chunk.Pages.Add(i);
        }
        return chunks.Select(pair => new ChunkIndex(pair.Key.X, pair.Key.Y, pair.Key.Z, pair.Key.Dimension,
            pair.Value.Terrain, pair.Value.Pages.ToArray())).ToList();
    }

    // Validate metadata alone. Opening a large file must not read any event,
    // native state, animation, or terrain payloads.
    private static void ValidateDirectory(Header h)
    {
        foreach (Page entry in h.Entries.Values)
        {
            if (entry.Times is { } times)
            {
                if (entry.TimeTicks is not { } ticks || ticks.Length != times.Length)
                    throw new InvalidDataException("Missing integer replay time index.");
                for (int i = 0; i < times.Length; i++)
                    if (!double.IsFinite(times[i]) || times[i] < 0d
                        || (i > 0 && times[i] < times[i - 1])
                        || ticks[i] != ToTimeTicks(times[i]))
                        throw new InvalidDataException("Replay integer and precise time indexes disagree.");
            }
            else if (entry.TimeTicks is { Length: > 0 } && entry.StreamType != "actor-position")
                throw new InvalidDataException("Replay page has an orphan time index.");
        }
        if (h.ActorIndex.Count != h.Document.Actors.Count)
            throw new InvalidDataException("Incomplete replay actor index.");
        for (int i = 0; i < h.Document.Actors.Count; i++)
        {
            string samples = $"actor/{i}/samples", positions = $"actor/{i}/positions";
            if (h.ActorIndex.GetValueOrDefault(h.Document.Actors[i].ActorKey, -1) != i
                || !h.Counts.TryGetValue(samples, out int count) || h.Counts.GetValueOrDefault(positions, -1) != count
                || !h.SegmentStarts.TryGetValue(samples, out var starts)
                || !h.SegmentStarts.TryGetValue(positions, out var other) || !starts.SequenceEqual(other))
                throw new InvalidDataException("Invalid replay actor directory.");
            for (int page = 0; page < starts.Count; page++)
            {
                if (!h.Entries.TryGetValue(samples + "/" + page, out var details)
                    || !h.Entries.TryGetValue(positions + "/" + page, out var position)
                    || details.TrackId != i || position.TrackId != i || details.StreamType != "actor-details"
                    || position.StreamType != "actor-position" || details.Times is not { Length: > 0 } times
                    || details.TimeTicks is not { } ticks || position.TimeTicks is not { } positionTicks
                    || !ticks.SequenceEqual(positionTicks)
                    || position.UncompressedBytes != times.Length * ReplayPositionColumns.BytesPerPosition
                    || details.StartSeconds != times[0] || details.EndSeconds != times[^1]
                    || position.StartSeconds != times[0] || position.EndSeconds != times[^1])
                    throw new InvalidDataException("Position page and detail page disagree.");
                position.Times = times;
            }
        }

        var world = h.Document.WorldSnapshot;
        var terrain = new bool[world.Chunks.Count];
        var groups = new bool[h.BlockEntityGroups.Count];
        var coordinates = new HashSet<(int, int, int, int)>();
        foreach (var chunk in h.Chunks)
        {
            var key = (chunk.X, chunk.Y, chunk.Z, chunk.Dimension);
            if (!coordinates.Add(key) || chunk.Terrain < -1 || chunk.Terrain >= terrain.Length)
                throw new InvalidDataException("Invalid replay chunk index.");
            if (chunk.Terrain >= 0)
            {
                var baseline = world.Chunks[chunk.Terrain];
                if (terrain[chunk.Terrain] || key != (baseline.ChunkX, baseline.ChunkY, baseline.ChunkZ, world.Dimension))
                    throw new InvalidDataException("Mismatched replay terrain index.");
                terrain[chunk.Terrain] = true;
            }
            foreach (int page in chunk.EntityPages)
            {
                if ((uint)page >= (uint)groups.Length || groups[page] || h.BlockEntityGroups[page].Length is < 1 or > 256
                    || !h.Entries.TryGetValue($"worldbe/{page}", out var entry) || entry.StreamType != "world-block-entities")
                    throw new InvalidDataException("Invalid block entity group.");
                groups[page] = true;
                foreach (int index in h.BlockEntityGroups[page])
                {
                    if ((uint)index >= (uint)world.BlockEntities.Count) throw new InvalidDataException("Invalid block entity.");
                    var entity = world.BlockEntities[index];
                    if (key != (entity.X >> 5, entity.Y >> 5, entity.Z >> 5, entity.Dimension))
                        throw new InvalidDataException("Block entity belongs to a different chunk.");
                }
            }
        }
        if (terrain.Contains(false) || groups.Contains(false) || (world.BlockEntities.Count > 0 && groups.Length == 0))
            throw new InvalidDataException("Incomplete replay world index.");
        int blockCount = h.Counts.GetValueOrDefault("blocks");
        if (blockCount < 0 || h.Blocks.Sum(b => (long)b.Indices.Length) != blockCount)
            throw new InvalidDataException("Incomplete replay block event index.");
        var seen = new System.Collections.BitArray(blockCount);
        coordinates.Clear();
        foreach (var block in h.Blocks)
        {
            if (!coordinates.Add((block.X, block.Y, block.Z, block.Dimension)) || block.Indices.Length == 0)
                throw new InvalidDataException("Duplicate or empty replay block history.");
            int last = -1;
            foreach (int ordinal in block.Indices)
            {
                if (ordinal <= last || ordinal >= blockCount || seen[ordinal])
                    throw new InvalidDataException("Invalid replay block event ordinal.");
                seen[ordinal] = true;
                last = ordinal;
            }
        }
    }
}
