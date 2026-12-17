using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace VSDirector.Data;

internal readonly record struct ReplayWorldGroup(int ChunkX, int ChunkY, int ChunkZ, int Dimension, int[] Indices);

/// <summary>Independent native block-entity payloads, indexed in original snapshot order.</summary>
internal static class ReplayWorldPages
{
    private const uint Magic = 0x31304542; // BE01
    private const int MaxCount = 256;
    private const int PayloadLimit = 192 * 1024;

    internal static IEnumerable<ReplayWorldGroup> Group(DirectorReplayWorldSnapshot snapshot)
    {
        // Group the entities themselves. An older or partial replay can have
        // snapshots in a dimension or chunk absent from the terrain list.
        var chunks = new Dictionary<(int X, int Y, int Z, int Dimension), List<int>>();
        var entities = snapshot.BlockEntities;
        for (int i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            var key = (entity.X >> 5, entity.Y >> 5, entity.Z >> 5, entity.Dimension);
            if (!chunks.TryGetValue(key, out var members)) chunks.Add(key, members = new());
            members.Add(i);
        }

        foreach (var (key, members) in chunks
            .OrderBy(item => item.Key.Dimension)
            .ThenBy(item => item.Key.Y)
            .ThenBy(item => item.Key.Z)
            .ThenBy(item => item.Key.X))
        {
            int start = 0;
            while (start < members.Count)
            {
                int count = 0, bytes = 0;
                while (count < MaxCount && start + count < members.Count)
                {
                    int length = entities[members[start + count]].Data?.Length ?? 0;
                    // Mod-defined entities can exceed the ordinary page budget.
                    // Preserve each such payload intact on a page of its own.
                    if (count > 0 && length > PayloadLimit - bytes) break;
                    count++;
                    bytes += length;
                    if (bytes >= PayloadLimit) break;
                }
                int[] indices = CollectionsMarshal.AsSpan(members).Slice(start, count).ToArray();
                yield return new ReplayWorldGroup(key.X, key.Y, key.Z, key.Dimension, indices);
                start += count;
            }
        }
    }

    internal static void Write(Stream output, DirectorReplayWorldSnapshot snapshot, int[] indices)
    {
        if (indices.Length is < 1 or > MaxCount)
            throw new InvalidDataException("Invalid block entity page count.");
        var payloads = new byte[indices.Length][];
        int total = 0;
        for (int i = 0; i < indices.Length; i++)
        {
            if ((uint)indices[i] >= (uint)snapshot.BlockEntities.Count)
                throw new InvalidDataException("Invalid block entity snapshot index.");
            var data = snapshot.BlockEntities[indices[i]].Data ?? Array.Empty<byte>();
            if (indices.Length > 1 && data.Length > PayloadLimit - total)
                throw new InvalidDataException("Oversized block entity page.");
            payloads[i] = data;
            total += data.Length;
        }

        // All offsets are relative to the payload area. The final sentinel
        // gives the length of the last entry even for a non-seekable stream.
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(indices.Length);
        int offset = 0;
        writer.Write(offset);
        foreach (var data in payloads)
        {
            offset += data.Length;
            writer.Write(offset);
        }
        foreach (var data in payloads) writer.Write(data);
    }

    internal static byte[][] Read(Stream input, int count)
    {
        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            if (count is < 1 or > MaxCount || reader.ReadUInt32() != Magic || reader.ReadInt32() != count)
                throw new InvalidDataException("Invalid block entity page header.");
            Span<int> offsets = stackalloc int[count + 1];
            for (int i = 0; i <= count; i++)
            {
                int offset = reader.ReadInt32();
                if (i == 0 ? offset != 0 : offset < offsets[i - 1])
                    throw new InvalidDataException("Invalid block entity page offset.");
                offsets[i] = offset;
            }
            int total = offsets[count];
            if (total > Array.MaxLength || count > 1 && total > PayloadLimit
                || input.CanSeek && input.Length - input.Position != total)
                throw new InvalidDataException("Invalid block entity page length.");

            var payloads = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                int length = offsets[i + 1] - offsets[i];
                if (length > PayloadLimit && !input.CanSeek)
                {
                    payloads[i] = ReadLargeEntity(input, length);
                    continue;
                }
                byte[] data = length == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>(length);
                input.ReadExactly(data);
                payloads[i] = data;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Trailing block entity page data.");
            return payloads;
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("Truncated block entity page.", exception);
        }
    }

    private static byte[] ReadLargeEntity(Stream input, int length)
    {
        // Do not allocate based on a large unverified offset in a compressed stream.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var data = new MemoryStream();
            while (length > 0)
            {
                int size = Math.Min(length, buffer.Length);
                input.ReadExactly(buffer.AsSpan(0, size));
                data.Write(buffer, 0, size);
                length -= size;
            }
            return data.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
