using System.Buffers;

namespace VSDirector.Data;

/// <summary>Independent page encoding for item payloads and remaining actor details.</summary>
internal static class ReplayDetailPage
{
    private const uint Magic = 0x31445052; // RPD1
    private const int MaximumSamples = 4096;
    private const int MaximumDefinitions = 4096;
    private const int MaximumItemBytes = 8 * 1024 * 1024;
    private const int MaximumPageItemBytes = 16 * 1024 * 1024;
    private const int MaximumEquipmentSlots = 64;
    private const int MaximumBackpackSlots = 16;
    private const int MaximumDetailBytes = 64 * 1024 * 1024;
    private static readonly byte[] Empty = [];

    // The item deltas precede the compact pose stream. Only retain their
    // values until ReadCompact has created the editable samples.
    private readonly record struct ItemRow(byte[] Right, byte[] Left,
        List<byte[]>? Equipment, List<byte[]>? Backpack);

    private sealed class ItemComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? left, byte[]? right)
            => ReferenceEquals(left, right) || left is not null && right is not null
                && left.AsSpan().SequenceEqual(right);

        public int GetHashCode(byte[] value)
        {
            var hash = new HashCode();
            hash.AddBytes(value);
            return hash.ToHashCode();
        }
    }

    internal static long Write(Stream output, DirectorReplayActorSample[] poses)
    {
        using var compact = new MemoryStream();
        using var items = new MemoryStream();
        return Write(output, poses, compact, items);
    }

    // The V3 writer reuses these small scratch streams across adjacent pages.
    // Their lifetime remains confined to one synchronous container write.
    internal static long Write(Stream output, DirectorReplayActorSample[] poses,
        MemoryStream compact, MemoryStream items)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(poses);
        ArgumentNullException.ThrowIfNull(compact);
        ArgumentNullException.ThrowIfNull(items);
        if (!output.CanWrite || poses.Length is < 1 or > MaximumSamples)
            throw new InvalidDataException("Invalid replay detail page.");
        if (!compact.CanRead || !compact.CanWrite || !compact.CanSeek
            || !items.CanRead || !items.CanWrite || !items.CanSeek)
            throw new ArgumentException("Replay detail scratch streams must be readable, writable and seekable.");

        var definitionIds = new Dictionary<byte[], int>(new ItemComparer());
        var definitions = new List<byte[]> { Empty };
        definitionIds.Add(Empty, 0);
        long uniquePayloadBytes = 0;

        int ItemId(byte[]? item)
        {
            if (item is null || item.Length == 0) return 0;
            if (item.Length > MaximumItemBytes)
                throw new InvalidDataException("Replay item payload is too large.");
            if (definitionIds.TryGetValue(item, out int existing)) return existing;
            if (definitions.Count >= MaximumDefinitions
                || item.Length > MaximumPageItemBytes - uniquePayloadBytes)
                throw new InvalidDataException("Replay detail item definitions exceed the page limit.");

            byte[] frozen = (byte[])item.Clone();
            int id = definitions.Count;
            definitions.Add(frozen);
            definitionIds.Add(frozen, id);
            uniquePayloadBytes += frozen.Length;
            return id;
        }

        Reset(compact);
        long expandedEstimate = DirectorReplaySampleCodec.WriteCompact(compact, poses,
            omitPosition: true, omitItems: true);
        if (compact.Length > MaximumDetailBytes)
            throw new InvalidDataException("Replay detail page is too large.");

        // Freeze the complete page-local item table before writing its header.
        foreach (DirectorReplayActorSample pose in poses)
        {
            ItemId(pose.RightHandItem);
            ItemId(pose.LeftHandItem);
            if (pose.EquipmentItems.Count > MaximumEquipmentSlots
                || pose.BackpackItems.Count > MaximumBackpackSlots)
                throw new InvalidDataException("Replay item slot count exceeds its limit.");
            foreach (byte[]? item in pose.EquipmentItems) ItemId(item);
            foreach (byte[]? item in pose.BackpackItems) ItemId(item);
        }
        long expandedItemEstimate = 0;
        Reset(items);
        using (var writer = new BinaryWriter(items, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(poses.Length);
            writer.Write(definitions.Count);
            writer.Write(checked((int)uniquePayloadBytes));
            for (int i = 0; i < definitions.Count; i++)
            {
                byte[] definition = definitions[i];
                writer.Write(definition.Length);
                writer.Write(definition);
            }

            byte[] previousRight = Empty;
            byte[] previousLeft = Empty;
            byte[][] previousEquipment = [];
            byte[][] previousBackpack = [];
            for (int row = 0; row < poses.Length; row++)
            {
                DirectorReplayActorSample pose = poses[row];
                byte[] right = pose.RightHandItem ?? Empty;
                byte[] left = pose.LeftHandItem ?? Empty;
                bool rightChanged = row == 0 || !Equal(previousRight, right);
                bool leftChanged = row == 0 || !Equal(previousLeft, left);
                WriteHand(writer, rightChanged, rightChanged ? ItemId(right) : 0);
                WriteHand(writer, leftChanged, leftChanged ? ItemId(left) : 0);
                previousRight = right;
                previousLeft = left;
                expandedItemEstimate += right.Length + left.Length + 48L;

                WriteSlots(writer, pose.EquipmentItems, ref previousEquipment,
                    MaximumEquipmentSlots, row == 0, ItemId);
                WriteSlots(writer, pose.BackpackItems, ref previousBackpack,
                    MaximumBackpackSlots, row == 0, ItemId);
                expandedItemEstimate += ItemListEstimate(pose.EquipmentItems)
                    + ItemListEstimate(pose.BackpackItems) + 32L;
            }

            writer.Write(checked((int)compact.Length));
            compact.Position = 0;
            compact.CopyTo(items);
        }

        if (items.Length > MaximumDetailBytes || items.Length > int.MaxValue)
            throw new InvalidDataException("Replay detail page is too large.");
        items.Position = 0;
        items.CopyTo(output);
        return expandedEstimate + expandedItemEstimate;
    }

    private static void Reset(MemoryStream stream)
    {
        stream.Position = 0;
        stream.SetLength(0);
    }

    internal static DirectorReplayActorSample[] Read(Stream input, double[] times)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(times);
        if (!input.CanRead || !input.CanSeek || times.Length is < 1 or > MaximumSamples)
            throw new InvalidDataException("Invalid replay detail page stream.");

        try
        {
            using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != times.Length)
                throw new InvalidDataException("Replay detail page header differs from the time index.");

            int definitionCount = reader.ReadInt32();
            int totalPayloadBytes = reader.ReadInt32();
            if (definitionCount is < 1 or > MaximumDefinitions || totalPayloadBytes is < 0 or > MaximumPageItemBytes)
                throw new InvalidDataException("Invalid replay detail definition table.");

            long remaining = input.Length - input.Position;
            if (remaining < 0 || remaining > MaximumDetailBytes)
                throw new InvalidDataException("Replay detail page exceeds its size limit.");

            var definitions = new byte[definitionCount][];
            int bytesRead = 0;
            for (int i = 0; i < definitions.Length; i++)
            {
                int length = reader.ReadInt32();
                if (length < 0 || length > MaximumItemBytes || length > totalPayloadBytes - bytesRead
                    || length > input.Length - input.Position)
                    throw new InvalidDataException("Invalid replay item definition length.");
                byte[] data = length == 0 ? Empty : GC.AllocateUninitializedArray<byte>(length);
                input.ReadExactly(data);
                definitions[i] = data;
                bytesRead += length;
                if (i == 0 && length != 0)
                    throw new InvalidDataException("The first replay item definition must be empty.");
            }
            if (bytesRead != totalPayloadBytes)
                throw new InvalidDataException("Replay item definition byte count differs.");

            var rows = ArrayPool<ItemRow>.Shared.Rent(times.Length);
            try
            {
                var previous = new ItemRow(Empty, Empty, null, null);
                for (int i = 0; i < times.Length; i++)
                {
                    previous = new ItemRow(
                        ReadHand(reader, previous.Right, definitions, first: i == 0),
                        ReadHand(reader, previous.Left, definitions, first: i == 0),
                        ReadSlots(reader, previous.Equipment, definitions, MaximumEquipmentSlots, first: i == 0),
                        ReadSlots(reader, previous.Backpack, definitions, MaximumBackpackSlots, first: i == 0));
                    rows[i] = previous;
                }

                // The compact payload must occupy the exact remainder of this
                // page. ReadCompact consumes the stream from here through EOF.
                int compactLength = reader.ReadInt32();
                if (compactLength < 0 || compactLength > MaximumDetailBytes
                    || compactLength != input.Length - input.Position)
                    throw new InvalidDataException("Invalid replay detail payload length.");
                DirectorReplayActorSample[] details = DirectorReplaySampleCodec.ReadCompact(input, times);
                if (input.Position != input.Length)
                    throw new InvalidDataException("Unexpected trailing replay detail data.");

                for (int i = 0; i < details.Length; i++)
                {
                    var sample = details[i];
                    ref readonly ItemRow row = ref rows[i];
                    sample.RightHandItem = row.Right;
                    sample.LeftHandItem = row.Left;
                    sample.EquipmentItems = row.Equipment ?? EmptySlots(sample.EquipmentItems);
                    sample.BackpackItems = row.Backpack ?? EmptySlots(sample.BackpackItems);
                }
                return details;
            }
            finally { ArrayPool<ItemRow>.Shared.Return(rows, clearArray: true); }
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("Truncated replay detail page.", exception);
        }
    }

    private static void WriteHand(BinaryWriter writer, bool changed, int id)
    {
        writer.Write(changed);
        if (changed) writer.Write7BitEncodedInt(id);
    }

    private static byte[] ReadHand(BinaryReader reader, byte[] previous, byte[][] definitions, bool first)
    {
        bool changed = reader.ReadBoolean();
        if (first && !changed) throw new InvalidDataException("First replay hand state must be self-contained.");
        return changed ? CloneDefinition(ReadItemId(reader, definitions), definitions) : CloneValue(previous);
    }

    private static void WriteSlots(
        BinaryWriter writer,
        List<byte[]>? items,
        ref byte[][] previous,
        int maximum,
        bool first,
        Func<byte[]?, int> itemId)
    {
        int count = items?.Count ?? 0;
        if (count > maximum) throw new InvalidDataException("Replay item slot count exceeds its limit.");
        bool countChanged = first || count != previous.Length;
        writer.Write(countChanged);
        if (countChanged) writer.Write7BitEncodedInt(count);
        for (int i = 0; i < count; i++)
        {
            byte[] current = items![i] ?? Empty;
            byte[] old = !first && i < previous.Length ? previous[i] : Empty;
            bool changed = first || i >= previous.Length || !Equal(old, current);
            writer.Write(changed);
            if (changed)
            {
                writer.Write7BitEncodedInt(itemId(current));
                if (previous.Length == count) previous[i] = current;
            }
        }

        if (countChanged)
        {
            var copy = count == 0 ? [] : new byte[count][];
            for (int i = 0; i < count; i++) copy[i] = items![i] ?? Empty;
            previous = copy;
        }
    }

    // Compact samples normally own distinct empty lists. Keep these when no
    // slots were recorded, ignoring any item data from the compact stream.
    private static List<byte[]> EmptySlots(List<byte[]>? existing)
        => existing is { Count: 0 } ? existing : [];

    private static List<byte[]>? ReadSlots(
        BinaryReader reader,
        List<byte[]>? previous,
        byte[][] definitions,
        int maximum,
        bool first)
    {
        bool countChanged = reader.ReadBoolean();
        if (first && !countChanged) throw new InvalidDataException("First replay slot state must be self-contained.");
        int previousCount = previous?.Count ?? 0;
        int count = countChanged ? reader.Read7BitEncodedInt() : previousCount;
        if (count < 0 || count > maximum) throw new InvalidDataException("Invalid replay item slot count.");
        if (count == 0) return null;
        var result = new List<byte[]>(count);
        for (int i = 0; i < count; i++)
        {
            bool changed = reader.ReadBoolean();
            if (first && !changed) throw new InvalidDataException("First replay slot must be self-contained.");
            if (changed)
                result.Add(CloneDefinition(ReadItemId(reader, definitions), definitions));
            else if (i < previousCount)
                result.Add(CloneValue(previous![i]));
            else
                throw new InvalidDataException("A newly added replay slot has no value.");
        }
        return result;
    }

    private static int ReadItemId(BinaryReader reader, byte[][] definitions)
    {
        int id = reader.Read7BitEncodedInt();
        if ((uint)id >= (uint)definitions.Length) throw new InvalidDataException("Invalid replay item definition index.");
        return id;
    }

    private static byte[] CloneDefinition(int id, byte[][] definitions) => CloneValue(definitions[id]);

    private static byte[] CloneValue(byte[] value)
        => value.Length == 0 ? Empty : (byte[])value.Clone();

    private static bool Equal(byte[] left, byte[] right)
        => ReferenceEquals(left, right) || left.AsSpan().SequenceEqual(right);

    private static long ItemListEstimate(List<byte[]>? items)
    {
        long bytes = 16;
        if (items is null) return bytes;
        foreach (byte[]? item in items) bytes += (item?.Length ?? 0) + 16L;
        return bytes;
    }
}
