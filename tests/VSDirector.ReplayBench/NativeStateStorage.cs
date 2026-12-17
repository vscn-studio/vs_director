using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using VSDirector.Data;

// Actor States only. Common page offsets and Times stay in memory; the files
// contain just the independently compressed payloads, without a container header.
internal static class NativeStateStorage
{
    private enum Format { Json, Binary, Xor }
    private sealed record Page(DirectorReplayActorState[] Rows, double[] Times, int PayloadBytes);

    internal static void Run(DirectorReplayDocument doc, int rounds)
    {
        var pages = Split(doc);
        if (pages.Count == 0) return;

        // Keep verified fixtures open for the warm sequential read comparison.
        using var json = TemporaryFile();
        using var binary = TemporaryFile();
        using var xor = TemporaryFile();
        int[] Prepare(FileStream file, Format format)
        {
            var sizes = new int[pages.Count];
            var written = Write(pages, format, file, sizes);
            if (Read(pages, format, file, sizes, verify: true) != written)
                throw new InvalidDataException($"Native state {format} metrics differ after readback.");
            return sizes;
        }
        var jsonSizes = Prepare(json, Format.Json);
        var binarySizes = Prepare(binary, Format.Binary);
        var xorSizes = Prepare(xor, Format.Xor);

        Metric WriteOnce(Format format)
        {
            using var file = TemporaryFile();
            return Write(pages, format, file, new int[pages.Count]);
        }
        Bench.Compare("Native state pages, Brotli Optimal + durable flush", rounds,
            ("JSON", () => WriteOnce(Format.Json)),
            ("Binary", () => WriteOnce(Format.Binary)),
            ("Binary XOR", () => WriteOnce(Format.Xor)));
        Bench.Compare("Native state pages, warm sequential read + decode", rounds,
            ("JSON", () => Read(pages, Format.Json, json, jsonSizes)),
            ("Binary", () => Read(pages, Format.Binary, binary, binarySizes)),
            ("Binary XOR", () => Read(pages, Format.Xor, xor, xorSizes)));
    }

    private static FileStream TemporaryFile() =>
        new(Path.Combine(Path.GetTempPath(), $"vsdirector-native-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose | FileOptions.SequentialScan);

    private static List<Page> Split(DirectorReplayDocument doc)
    {
        var pages = new List<Page>();
        long count = 0, bytes = 0, adjacent = 0, equal = 0, pageEqual = 0;
        foreach (var actor in doc.Actors)
        {
            var states = actor.States;
            for (int first = 0; first < states.Count;)
            {
                int payload = 0, next = first;
                while (next < states.Count && next - first < 16)
                {
                    var data = states[next].Data;
                    if (next > first && payload + (long)data.Length > 192 * 1024) break;
                    if (next > 0)
                    {
                        adjacent++;
                        if (data.AsSpan().SequenceEqual(states[next - 1].Data))
                        {
                            equal++;
                            if (next > first) pageEqual++;
                        }
                    }
                    payload += data.Length;
                    next++;
                }
                var rows = new DirectorReplayActorState[next - first];
                for (int i = 0; i < rows.Length; i++) rows[i] = states[first + i];
                pages.Add(new Page(rows, Array.ConvertAll(rows, row => row.TimeSeconds), payload));
                bytes += payload;
                count += rows.Length;
                first = next;
            }
        }
        Console.WriteLine($"Native States excluding InitialState. Rows={count}, raw bytes={bytes}, pages={pages.Count}, " +
            $"identical adjacent pairs per actor={equal}/{adjacent} ({(adjacent == 0 ? 0 : equal / (double)adjacent):P2}), " +
            $"within pages={pageEqual}/{count - pages.Count}.");
        return pages;
    }

    private static Metric Write(List<Page> pages, Format format, FileStream file, int[] sizes)
    {
        long checksum = unchecked((long)14695981039346656037UL), count = 0;
        for (int i = 0; i < pages.Count; i++)
        {
            Page page = pages[i];
            byte[] payload = format == Format.Json
                ? JsonSerializer.SerializeToUtf8Bytes(page.Rows)
                : EncodeBinary(page, format == Format.Xor);
            long start = file.Position;
            using (var stream = new BrotliStream(file, CompressionLevel.Optimal, leaveOpen: true))
                stream.Write(payload);
            sizes[i] = checked((int)(file.Position - start));
            foreach (var row in page.Rows) checksum = Accumulate(checksum, row);
            count += page.Rows.Length;
        }
        file.Flush(flushToDisk: true);
        return new Metric(count, file.Position, pages.Count, checksum);
    }

    private static byte[] EncodeBinary(Page page, bool delta)
    {
        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked(page.PayloadBytes + sizeof(int) * page.Rows.Length));
        Span<byte> remaining = bytes;
        ReadOnlySpan<byte> previous = [];
        foreach (var row in page.Rows)
        {
            BinaryPrimitives.WriteInt32LittleEndian(remaining, row.Data.Length);
            remaining = remaining[sizeof(int)..];
            row.Data.AsSpan().CopyTo(remaining);
            if (delta) Xor(remaining[..row.Data.Length], previous);
            remaining = remaining[row.Data.Length..];
            previous = row.Data;
        }
        return bytes;
    }

    private static Metric Read(List<Page> pages, Format format, FileStream file, int[] sizes, bool verify = false)
    {
        file.Position = 0;
        long count = 0, checksum = unchecked((long)14695981039346656037UL);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(sizes.Max());
        try
        {
            for (int i = 0; i < pages.Count; i++)
            {
                Page page = pages[i];
                file.ReadExactly(buffer.AsSpan(0, sizes[i]));
                using var memory = new MemoryStream(buffer, 0, sizes[i], writable: false);
                using var stream = new BrotliStream(memory, CompressionMode.Decompress);
                var rows = format == Format.Json
                    ? JsonSerializer.Deserialize<DirectorReplayActorState[]>(stream)
                    : DecodeBinary(stream, page.Times, format == Format.Xor);
                if (rows is null || rows.Length != page.Times.Length)
                    throw new InvalidDataException($"Native state row count differs at page {i}.");
                for (int j = 0; j < rows.Length; j++)
                {
                    var row = rows[j];
                    if (verify && (BitConverter.DoubleToInt64Bits(row.TimeSeconds) != BitConverter.DoubleToInt64Bits(page.Times[j])
                        || !row.Data.AsSpan().SequenceEqual(page.Rows[j].Data)))
                        throw new InvalidDataException($"Native state {format} differs at page {i}, row {j}.");
                    checksum = Accumulate(checksum, row);
                }
                count += rows.Length;
            }
            return new Metric(count, file.Position, pages.Count, checksum);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static DirectorReplayActorState[] DecodeBinary(Stream stream, double[] times, bool delta)
    {
        var rows = new DirectorReplayActorState[times.Length];
        Span<byte> length = stackalloc byte[sizeof(int)];
        for (int i = 0; i < rows.Length; i++)
        {
            stream.ReadExactly(length);
            var data = GC.AllocateUninitializedArray<byte>(BinaryPrimitives.ReadInt32LittleEndian(length));
            stream.ReadExactly(data);
            if (delta && i > 0) Xor(data, rows[i - 1].Data);
            rows[i] = new DirectorReplayActorState { TimeSeconds = times[i], Data = data };
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException("Unexpected bytes after native state page.");
        return rows;
    }

    // Prefix XOR is its own inverse. Longer records retain a literal tail.
    private static void Xor(Span<byte> current, ReadOnlySpan<byte> previous)
    {
        int shared = Math.Min(current.Length, previous.Length);
        int i = 0;
        for (; i <= shared - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            var values = new Vector<byte>(current[i..]) ^ new Vector<byte>(previous[i..]);
            values.CopyTo(current[i..]);
        }
        for (; i < shared; i++) current[i] ^= previous[i];
    }

    // Full byte comparisons are outside timing. Keep the measured read/write checks cheap.
    private static long Accumulate(long checksum, DirectorReplayActorState row)
    {
        ulong hash = unchecked((ulong)checksum);
        ulong time = unchecked((ulong)BitConverter.DoubleToInt64Bits(row.TimeSeconds));
        for (int i = 0; i < sizeof(long); i++)
        {
            hash ^= (byte)(time >> (i * 8));
            hash *= 1099511628211UL;
        }
        foreach (byte value in row.Data)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
        return unchecked((long)hash);
    }
}
