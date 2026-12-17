using System.Buffers.Binary;
using System.IO.Compression;
using VSDirector.Data;

internal static class ReplayWorldPageChecks
{
    internal static void Run()
    {
        var snapshot = new DirectorReplayWorldSnapshot();
        Require(!ReplayWorldPages.Group(snapshot).Any(), "Empty terrain generated an entity page.");
        snapshot.Chunks.Add(new() { ChunkX = -1, ChunkY = 1, ChunkZ = -2 });
        snapshot.BlockEntities.Add(new() { X = -1, Y = 32, Z = -33, Data = [1, 0, 255] });
        snapshot.BlockEntities.Add(new() { X = 2048, Y = 0, Z = 41, Data = [7] });
        snapshot.BlockEntities.Add(new() { X = -32, Y = 63, Z = -64, Data = [] });
        snapshot.BlockEntities.Add(new() { X = -1, Y = 32, Z = -33, Dimension = 1, Data = [8] });
        snapshot.BlockEntities.Add(new() { X = -1, Y = 32, Z = -33, Data = [42, 43] });

        var groups = ReplayWorldPages.Group(snapshot).ToArray();
        Require(groups.Length == 3, "Entities from different chunks or dimensions were combined.");
        var first = groups.Single(g => g.ChunkX == -1 && g.Dimension == 0);
        Require(first.ChunkY == 1 && first.ChunkZ == -2 && first.Indices.SequenceEqual([0, 2, 4]),
            "Negative coordinates, duplicate positions or empty payloads changed entity order.");
        Require(groups.Single(g => g.ChunkX == 64).Indices.SequenceEqual([1])
            && groups.Single(g => g.Dimension == 1).Indices.SequenceEqual([3]),
            "An entity with no corresponding terrain was omitted.");

        using var stream = new MemoryStream();
        ReplayWorldPages.Write(stream, snapshot, first.Indices);
        byte[] page = stream.ToArray();
        stream.Position = 0;
        var restored = ReplayWorldPages.Read(stream, first.Indices.Length);
        Require(restored[0].SequenceEqual(new byte[] { 1, 0, 255 }) && restored[1].Length == 0
            && restored[2].SequenceEqual(new byte[] { 42, 43 }),
            "Independent payloads did not survive the entity offset table.");

        // BE01 and entity count precede the relative payload offsets.
        Reject(page, 2);
        Reject(page[..^1], 3);
        Reject([.. page, 0], 3);
        foreach (var (offset, value) in new[] { (0, 0), (4, -1), (8, 1), (12, -1), (16, 2), (20, int.MaxValue) })
        {
            byte[] broken = (byte[])page.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(offset), value);
            Reject(broken, 3);
        }

        var dense = new DirectorReplayWorldSnapshot();
        for (int i = 0; i < 257; i++)
            dense.BlockEntities.Add(new() { X = i & 31, Z = i >> 5, Data = [(byte)i] });
        dense.BlockEntities.Add(new() { X = 32, Data = new byte[110 * 1024] });
        dense.BlockEntities.Add(new() { X = 33, Data = new byte[110 * 1024] });
        dense.BlockEntities.Add(new() { X = 34, Data = new byte[200 * 1024] });
        dense.BlockEntities[^1].Data[^1] = 91;
        dense.BlockEntities.Add(new() { X = 35, Data = [99] });
        var pages = ReplayWorldPages.Group(dense).ToArray();
        Require(pages.Length == 6 && pages.All(g => g.Indices.Length is > 0 and <= 256)
            && pages.SelectMany(g => g.Indices).Order().SequenceEqual(Enumerable.Range(0, dense.BlockEntities.Count)),
            "Count and byte limits did not split a dense chunk without omissions or duplicates.");
        foreach (var group in pages)
        {
            using var encoded = new MemoryStream();
            using (var compressor = new BrotliStream(encoded, CompressionLevel.Fastest, true))
                ReplayWorldPages.Write(compressor, dense, group.Indices);
            encoded.Position = 0;
            using var decompressor = new BrotliStream(encoded, CompressionMode.Decompress);
            var decoded = ReplayWorldPages.Read(decompressor, group.Indices.Length);
            for (int i = 0; i < decoded.Length; i++)
                Require(decoded[i].AsSpan().SequenceEqual(dense.BlockEntities[group.Indices[i]].Data),
                    "A compressed or oversized entity payload changed during decoding.");
        }
        Console.WriteLine("PASS chunk-grouped block entities preserve offsets, dimension, orphan data and large payloads");
    }

    private static void Reject(byte[] page, int count)
    {
        using var input = new MemoryStream(page);
        try { _ = ReplayWorldPages.Read(input, count); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Corrupt block entity page was accepted.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
