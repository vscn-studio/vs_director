using System.Buffers.Binary;
using System.IO.Compression;
using VSDirector.Data;

internal static class ReplayCheckpointChecks
{
    internal static void Run()
    {
        byte[] shared = [0, 255, 19, 0, 128];
        byte[][] original = [shared, [], shared];
        using var initial = new MemoryStream();
        long cost = ReplayCheckpointPage.Write(initial, original);
        if (initial.Length != 8 + original.Length * 4 + 2 * shared.Length || cost < 2 * shared.Length)
            throw new InvalidOperationException("Unexpected binary checkpoint size.");
        initial.Position = 0;
        var decoded = ReplayCheckpointPage.ReadInitial(initial, original.Length);
        for (int i = 0; i < original.Length; i++) Equal(original[i], decoded[i]);
        decoded[0][0] = 3;
        if (decoded[2][0] != 0 || shared[0] != 0)
            throw new InvalidOperationException("Initial checkpoints share mutable storage.");

        // Only the external index supplies time, even for repeated timestamps.
        double[] times = [-0d, Math.BitIncrement(1d), Math.BitIncrement(1d)];
        var states = original.Select(data => new DirectorReplayActorState { TimeSeconds = 12, Data = data }).ToArray();
        using var encoded = new MemoryStream();
        ReplayCheckpointPage.Write(encoded, states);
        encoded.Position = 0;
        var restored = ReplayCheckpointPage.ReadStates(encoded, times);
        for (int i = 0; i < states.Length; i++)
        {
            Equal(states[i].Data, restored[i].Data);
            if (BitConverter.DoubleToInt64Bits(times[i]) != BitConverter.DoubleToInt64Bits(restored[i].TimeSeconds))
                throw new InvalidOperationException("Actor checkpoint ignored index time.");
        }
        restored[0].Data[1] = 0;
        if (restored[2].Data[1] != 255 || shared[1] != 255)
            throw new InvalidOperationException("State checkpoint payloads alias each other.");

        var exact = new byte[16][];
        for (int i = 0; i < exact.Length; i++)
            exact[i] = new byte[192 * 1024 / exact.Length];
        using var full = new MemoryStream();
        ReplayCheckpointPage.Write(full, exact);
        full.Position = 0;
        if (ReplayCheckpointPage.ReadInitial(full, 16).Sum(row => row.Length) != 192 * 1024)
            throw new InvalidOperationException("Checkpoint count or byte boundary changed.");

        byte[] large = new byte[200 * 1024];
        large[0] = 1;
        large[^1] = 231;
        using var compressed = new MemoryStream();
        using (var compressor = new BrotliStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            ReplayCheckpointPage.Write(compressor, new DirectorReplayActorState[] { new() { Data = large } });
        compressed.Position = 0;
        using (var decompressor = new BrotliStream(compressed, CompressionMode.Decompress))
            Equal(large, ReplayCheckpointPage.ReadStates(decompressor, [0])[0].Data);
        using var singleton = new MemoryStream();
        ReplayCheckpointPage.Write(singleton, new byte[][] { large });
        singleton.Position = 0;
        Equal(large, ReplayCheckpointPage.ReadInitial(singleton, 1)[0]);

        Reject(() => ReplayCheckpointPage.Write(Stream.Null, Array.Empty<byte[]>()));
        Reject(() => ReplayCheckpointPage.Write(Stream.Null, new byte[17][]));
        Reject(() => ReplayCheckpointPage.Write(Stream.Null, new byte[][] { large, [] }));
        Reject(() => ReplayCheckpointPage.Write(Stream.Null, new byte[][] { new byte[192 * 1024], [0] }));
        byte[] page = initial.ToArray();
        Reject(() => ReplayCheckpointPage.ReadStates(new MemoryStream(page), times));
        Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream(page), 2));
        Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream(page), int.MaxValue));
        Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream(page[..^1]), 3));
        Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream([.. page, 0]), 3));
        foreach (var (offset, value) in new[] { (0, 0), (4, -1), (8, -1), (8, int.MaxValue), (8, 192 * 1024 + 1) })
        {
            byte[] broken = (byte[])page.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(offset), value);
            Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream(broken), 3));
        }
        byte[] oversized = singleton.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(8), int.MaxValue);
        Reject(() => ReplayCheckpointPage.ReadInitial(new MemoryStream(oversized), 1));
    }

    private static void Equal(byte[] expected, byte[] actual)
    {
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Opaque actor checkpoint payload changed.");
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid actor checkpoint page was accepted.");
    }
}
