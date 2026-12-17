using System.Buffers;
using System.Text;

namespace VSDirector.Data;

// Each page starts with a kind/version tag and count, then one little-endian
// Int32 length and opaque native payload per entry. Times live in the index.
internal static class ReplayCheckpointPage
{
    private const uint Initial = 0x31304941; // AI01
    private const uint State = 0x31305341;   // AS01
    internal const int MaxCount = 16;
    internal const int PayloadLimit = 192 * 1024;
    // Large mod-defined states get a page of their own, including the tag,
    // count and length within the V3 container's uncompressed-page limit.
    private const int SingletonLimit = 256 * 1024 * 1024 - 3 * sizeof(int);

    internal static long Write(Stream output, byte[][] payloads)
        => WritePage(output, Initial, payloads, static data => data);

    internal static long Write(Stream output, DirectorReplayActorState[] states)
        => WritePage(output, State, states, static state => state.Data);

    internal static byte[][] ReadInitial(Stream input, int count)
        => ReadPage(input, Initial, count, static (_, data) => data);

    internal static DirectorReplayActorState[] ReadStates(Stream input, double[] times)
        => ReadPage(input, State, times.Length,
            (i, data) => new DirectorReplayActorState { TimeSeconds = times[i], Data = data });

    private static long WritePage<T>(Stream output, uint tag, T[] entries, Func<T, byte[]> payload)
    {
        int remaining = Budget(entries.Length);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write(tag);
        writer.Write(entries.Length);
        long expanded = 0;
        foreach (T entry in entries)
        {
            byte[] bytes = payload(entry) ?? Array.Empty<byte>();
            if (bytes.Length > remaining)
                throw new InvalidDataException("Actor checkpoint payload exceeds its page budget.");
            remaining -= bytes.Length;
            writer.Write(bytes.Length);
            writer.Write(bytes);
            // Byte array, reference and optional state wrapper in the decoded page.
            expanded += bytes.Length + (tag == State ? 64L : 32L);
        }
        return expanded;
    }

    private static T[] ReadPage<T>(Stream input, uint tag, int count, Func<int, byte[], T> restore)
    {
        int remaining = Budget(count);
        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != tag || reader.ReadInt32() != count)
                throw new InvalidDataException("Actor checkpoint page does not match its index.");
            var result = new T[count];
            for (int i = 0; i < count; i++)
            {
                int length = reader.ReadInt32();
                if ((uint)length > (uint)remaining || input.CanSeek && length > input.Length - input.Position)
                    throw new InvalidDataException("Invalid actor checkpoint payload length.");
                remaining -= length;
                byte[] data;
                if (!input.CanSeek && length > PayloadLimit)
                    data = ReadLargePayload(input, length);
                else
                {
                    data = length == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>(length);
                    input.ReadExactly(data);
                }
                result[i] = restore(i, data);
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Trailing actor checkpoint data.");
            return result;
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("Truncated actor checkpoint page.", exception);
        }
    }

    private static int Budget(int count)
    {
        if (count is < 1 or > MaxCount) throw new InvalidDataException("Invalid actor checkpoint count.");
        return count == 1 ? SingletonLimit : PayloadLimit;
    }

    private static byte[] ReadLargePayload(Stream input, int length)
    {
        // Non-seekable readers cannot verify a large declared size up front.
        // Grow only as data arrives, using a bounded scratch buffer.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var payload = new MemoryStream();
            while (length > 0)
            {
                int size = Math.Min(length, buffer.Length);
                input.ReadExactly(buffer.AsSpan(0, size));
                payload.Write(buffer, 0, size);
                length -= size;
            }
            return payload.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
