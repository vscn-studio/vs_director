using System.Buffers.Binary;
using VSDirector.Data;

internal static class ReplayPositionChecks
{
    internal static void Run()
    {
        DirectorReplayActorSample[] poses =
        [
            new() { TimeSeconds = 1, X = -0d, Y = double.Epsilon, Z = Math.BitIncrement(512000d), Dimension = -1 },
            new() { TimeSeconds = 1, X = 11, Y = 31, Z = -67, Dimension = -1 },
            new() { TimeSeconds = 2, X = Math.PI, Y = -12, Z = Math.E, Dimension = -1, Yaw = 1f },
            new() { TimeSeconds = 2, X = 22, Y = -55, Z = 33, Dimension = -1 },
            new() { TimeSeconds = 3, X = 33, Y = 13, Z = 43, Dimension = int.MaxValue },
            new() { TimeSeconds = 3.0000005, X = 34, Y = 10, Z = 40, Dimension = int.MaxValue },
            new() { TimeSeconds = 4, X = 44, Y = 12, Z = 45, Dimension = int.MaxValue }
        ];
        var positions = RoundTrip(poses);
        var resident = new DirectorReplayActorTrack { Samples = new(poses) };
        var paged = Indexed(poses, positions);
        double[] queries =
        [
            double.NegativeInfinity, double.NaN, double.PositiveInfinity, -1, 0, 1, Math.BitIncrement(1),
            1.5, Math.BitDecrement(2), 2, 2.5, Math.BitIncrement(2.5), 3, 3.0000001, 3.0000004,
            3.0000005, 3.8, 4, double.MaxValue
        ];
        foreach (double time in queries)
        foreach (bool interpolate in new[] { true, false })
        {
            bool expected = DirectorReplayMath.TrySamplePosition(resident, time, interpolate, out var a);
            bool actual = DirectorReplayMath.TrySamplePosition(paged, time, interpolate, out var b);
            if (!expected || !actual || !SameBits(a, b))
                throw new InvalidDataException($"Position query differs at {time:R} with interpolation={interpolate}.");
        }

        // Explicit expectations guard against a shared regression in both paths.
        Expect(paged, 1, positions[0]);
        Expect(paged, 2, positions[3]);
        Expect(paged, 2.5, positions[3]);
        Expect(paged, Math.BitIncrement(2.5), positions[4]);
        Expect(paged, 3.0000004, positions[5]);
        Expect(paged, double.NaN, positions[0]);
        Expect(paged, double.MaxValue, positions[^1]);
        Expect(Indexed([poses[0]], [positions[0]]), 20, positions[0]);
        if (DirectorReplayMath.TrySamplePosition(Indexed([], []), 0, out _))
            throw new InvalidDataException("Empty actor had a position.");

        using var details = new MemoryStream();
        DirectorReplaySampleCodec.WriteCompact(details, poses, omitPosition: true);
        details.Position = 0;
        var decoded = DirectorReplaySampleCodec.ReadCompact(details, poses.Select(p => p.TimeSeconds).ToArray());
        for (int i = 0; i < poses.Length; i++)
        {
            var pose = decoded[i];
            if (pose.X != 0 || pose.Y != 0 || pose.Z != 0 || pose.Dimension != 0 || pose.Yaw != poses[i].Yaw)
                throw new InvalidDataException("Pose details duplicated positions or lost orientation.");
        }

        CheckDetailPage();
        CheckDetailReadOverhead();
    }

    private static void CheckDetailPage()
    {
        byte[] shared = [1, 2, 3, 0xff];
        byte[] other = [7, 8, 9];
        var poses = new[]
        {
            new DirectorReplayActorSample
            {
                TimeSeconds = .25, Yaw = .125f, RightHandItem = shared, LeftHandItem = other,
                EquipmentItems = [shared, [], other], BackpackItems = [shared, other],
                Animations = ["walk"],
                AnimationStates = [new() { Code = "walk", StateCode = "move", ElementWeights = new() { ["arm"] = -0f } }]
            },
            new DirectorReplayActorSample
            {
                TimeSeconds = .5, Yaw = .25f, RightHandItem = (byte[])shared.Clone(), LeftHandItem = [],
                EquipmentItems = [shared, [], []], BackpackItems = [],
                Animations = ["walk"],
                AnimationStates = [new() { Code = "walk", StateCode = "move", ElementWeights = new() { ["arm"] = -0f } }]
            },
            new DirectorReplayActorSample
            {
                TimeSeconds = .75, Yaw = .5f, RightHandItem = other, LeftHandItem = other,
                EquipmentItems = [shared, other], BackpackItems = [[], shared],
                Animations = ["run"],
                AnimationStates = [new() { Code = "run", StateCode = "move", ElementWeights = new() { ["leg"] = 1f } }]
            },
            new DirectorReplayActorSample
            {
                TimeSeconds = 1, Yaw = 1f, RightHandItem = other, LeftHandItem = other,
                EquipmentItems = [shared, other], BackpackItems = [[], shared],
                Animations = ["run"],
                AnimationStates = [new() { Code = "run", StateCode = "move", ElementWeights = new() { ["leg"] = 1f } }]
            }
        };
        string before = System.Text.Json.JsonSerializer.Serialize(poses);
        using var stream = new MemoryStream();
        long estimate = ReplayDetailPage.Write(stream, poses);
        if (estimate <= 0 || stream.Length == 0
            || System.Text.Json.JsonSerializer.Serialize(poses) != before)
            throw new InvalidDataException("Detail encoding mutated the source or returned an empty size estimate.");

        stream.Position = 0;
        DirectorReplayActorSample[] decoded = ReplayDetailPage.Read(stream, poses.Select(p => p.TimeSeconds).ToArray());
        for (int i = 0; i < poses.Length; i++)
        {
            if (!ItemsEqual(poses[i], decoded[i]) || poses[i].Yaw != decoded[i].Yaw
                || !poses[i].Animations.SequenceEqual(decoded[i].Animations)
                || poses[i].AnimationStates.Count != decoded[i].AnimationStates.Count
                || poses[i].AnimationStates[0].Code != decoded[i].AnimationStates[0].Code
                || BitConverter.SingleToInt32Bits(poses[i].AnimationStates[0].ElementWeights.Values.Single())
                    != BitConverter.SingleToInt32Bits(decoded[i].AnimationStates[0].ElementWeights.Values.Single()))
                throw new InvalidDataException($"Replay detail state differs at sample {i}.");
        }

        if (decoded[1].RightHandItem.Length != 4 || decoded[1].LeftHandItem.Length != 0
            || decoded[1].EquipmentItems.Count != 3 || decoded[1].EquipmentItems[2].Length != 0
            || decoded[1].BackpackItems.Count != 0 || decoded[2].EquipmentItems.Count != 2
            || decoded[2].BackpackItems.Count != 2 || decoded[2].BackpackItems[0].Length != 0)
            throw new InvalidDataException("Replay item clear, resize, or slot changes were lost.");

        // Unchanged IDs resolve to independent arrays and cannot mutate another sample.
        decoded[0].RightHandItem[0] = 99;
        decoded[0].EquipmentItems[0][0] = 98;
        decoded[2].LeftHandItem[0] = 97;
        decoded[2].BackpackItems[1][0] = 96;
        decoded[2].EquipmentItems.Clear();
        if (decoded[0].BackpackItems[0][0] != 1
            || decoded[1].RightHandItem[0] != 1 || decoded[1].EquipmentItems[0][0] != 1
            || decoded[2].RightHandItem[0] != 7 || !ItemsEqual(poses[3], decoded[3]))
            throw new InvalidDataException("Decoded samples share mutable item payloads.");

        byte[] corrupt = stream.ToArray();
        using (var malformed = new MemoryStream(corrupt, writable: true))
        using (var reader = new BinaryReader(malformed, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            _ = reader.ReadUInt32();
            _ = reader.ReadInt32();
            int definitionCount = reader.ReadInt32();
            _ = reader.ReadInt32();
            for (int i = 0; i < definitionCount; i++)
            {
                int length = reader.ReadInt32();
                malformed.Position += length;
            }
            _ = reader.ReadBoolean();
            malformed.WriteByte(0x7f); // Invalid item-definition index.
        }
        bool invalidIndexRejected = false;
        try { _ = ReplayDetailPage.Read(new MemoryStream(corrupt, writable: false), poses.Select(p => p.TimeSeconds).ToArray()); }
        catch (InvalidDataException) { invalidIndexRejected = true; }
        if (!invalidIndexRejected) throw new InvalidDataException("Invalid item definition index was accepted.");
    }

    private static void CheckDetailReadOverhead()
    {
        // The same compact segment is decoded in both paths. Empty slots
        // should only add page metadata, even when the segment is large.
        var poses = new DirectorReplayActorSample[64];
        var times = new double[poses.Length];
        for (int i = 0; i < poses.Length; i++)
        {
            times[i] = i / 30d;
            poses[i] = new() { TimeSeconds = times[i], ClimbingOnFace = new string((char)('a' + i % 26), 512) };
        }
        using var compact = new MemoryStream();
        DirectorReplaySampleCodec.WriteCompact(compact, poses, omitPosition: true, omitItems: true);
        using var page = new MemoryStream();
        page.Write([0xff, 0xff, 0xff]);
        long pageStart = page.Position;
        ReplayDetailPage.Write(page, poses);
        int lengthOffset = checked((int)(page.Length - compact.Length - sizeof(int)));
        int payloadBytes = checked((int)compact.Length);
        if (!page.GetBuffer().AsSpan(lengthOffset + sizeof(int), payloadBytes)
                .SequenceEqual(compact.GetBuffer().AsSpan(0, payloadBytes)))
            throw new InvalidDataException("The compact control segment differs from the detail page.");

        long Measure(bool full)
        {
            Stream input = full ? page : compact;
            input.Position = full ? pageStart : 0;
            long start = GC.GetAllocatedBytesForCurrentThread();
            var rows = full ? ReplayDetailPage.Read(input, times) : DirectorReplaySampleCodec.ReadCompact(input, times);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            if (input.Position != input.Length || rows[^1].ClimbingOnFace != poses[^1].ClimbingOnFace)
                throw new InvalidDataException("Compact decoding ignored the stream offset or end of the page.");
            rows[0].EquipmentItems.Add([1]);
            rows[0].BackpackItems.Add([2]);
            if (rows[0].EquipmentItems.Count != 1 || rows[1].EquipmentItems.Count != 0 || rows[1].BackpackItems.Count != 0)
                throw new InvalidDataException("Decoded empty inventories share mutable lists.");
            return allocated;
        }

        long bestCompact = long.MaxValue, bestPage = long.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            bestCompact = Math.Min(bestCompact, Measure(false));
            bestPage = Math.Min(bestPage, Measure(true));
        }
        if (bestPage - bestCompact > 8192)
            throw new InvalidDataException($"Reading empty inventory rows allocated {bestPage - bestCompact} extra bytes.");

        void RejectLength(int declared)
        {
            BinaryPrimitives.WriteInt32LittleEndian(page.GetBuffer().AsSpan(lengthOffset), declared);
            page.Position = pageStart;
            try { ReplayDetailPage.Read(page, times); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException($"Accepted malformed compact payload length {declared}.");
        }
        RejectLength(-1);
        RejectLength(int.MaxValue);
        RejectLength(payloadBytes - 1);
        RejectLength(payloadBytes + 1);
        BinaryPrimitives.WriteInt32LittleEndian(page.GetBuffer().AsSpan(lengthOffset), payloadBytes);
        Measure(true);
        Console.WriteLine($"PASS V3 detail decode overhead {bestPage - bestCompact} B over compact for {poses.Length} rows ({payloadBytes} B payload)");
    }

    private static bool ItemsEqual(DirectorReplayActorSample expected, DirectorReplayActorSample actual)
    {
        static bool EqualBytes(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);
        static bool EqualLists(List<byte[]> left, List<byte[]> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (!EqualBytes(left[i], right[i])) return false;
            return true;
        }

        return EqualBytes(expected.RightHandItem, actual.RightHandItem)
            && EqualBytes(expected.LeftHandItem, actual.LeftHandItem)
            && EqualLists(expected.EquipmentItems, actual.EquipmentItems)
            && EqualLists(expected.BackpackItems, actual.BackpackItems);
    }

    private static DirectorReplayActorPosition[] RoundTrip(DirectorReplayActorSample[] poses)
    {
        using var stream = new MemoryStream();
        long bytes = ReplayPositionColumns.Write(stream, poses);
        if (bytes != 28L * poses.Length || stream.Length != bytes)
            throw new InvalidDataException("Position payload size differs.");
        stream.Position = 0;
        var positions = ReplayPositionColumns.Read(stream, poses.Length);
        for (int i = 0; i < poses.Length; i++)
        {
            var pose = poses[i];
            if (!SameBits(new(pose.X, pose.Y, pose.Z, pose.Dimension), positions[i]))
                throw new InvalidDataException($"Position precision lost at sample {i}.");
        }

        stream.Position = 0;
        bool trailingRejected = false;
        try { _ = ReplayPositionColumns.Read(stream, poses.Length - 1); }
        catch (InvalidDataException) { trailingRejected = true; }
        if (!trailingRejected) throw new InvalidDataException("Trailing position data was ignored.");
        stream.Position = 0;
        stream.SetLength(bytes - 1);
        bool truncationRejected = false;
        try { _ = ReplayPositionColumns.Read(stream, poses.Length); }
        catch (EndOfStreamException) { truncationRejected = true; }
        if (!truncationRejected) throw new InvalidDataException("A truncated position page was accepted.");
        return positions;
    }

    private static DirectorReplayActorTrack Indexed(
        DirectorReplayActorSample[] poses, DirectorReplayActorPosition[] positions)
    {
        double[] times = poses.Select(p => p.TimeSeconds).ToArray();
        int Search(double time, bool inclusive)
        {
            int i = 0;
            while (i < times.Length && (inclusive ? times[i] <= time : times[i] < time)) i++;
            return i;
        }
        return new DirectorReplayActorTrack
        {
            Samples = new(times.Length, _ => throw new Exception("Position lookup decoded a pose page."), Search),
            Positions = new(positions.Length, i => positions[i], Search),
            PositionTimeAt = i => times[i]
        };
    }

    private static void Expect(DirectorReplayActorTrack track, double time, DirectorReplayActorPosition expected)
    {
        if (!DirectorReplayMath.TrySamplePosition(track, time, out var actual) || !SameBits(actual, expected))
            throw new InvalidDataException($"Unexpected position at {time:R}.");
    }

    private static bool SameBits(DirectorReplayActorPosition a, DirectorReplayActorPosition b)
        => a.Dimension == b.Dimension
            && BitConverter.DoubleToInt64Bits(a.X) == BitConverter.DoubleToInt64Bits(b.X)
            && BitConverter.DoubleToInt64Bits(a.Y) == BitConverter.DoubleToInt64Bits(b.Y)
            && BitConverter.DoubleToInt64Bits(a.Z) == BitConverter.DoubleToInt64Bits(b.Z);
}
