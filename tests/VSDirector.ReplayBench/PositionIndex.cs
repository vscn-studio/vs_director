using VSDirector.Data;

// Offline, position-only copy of the replay samples. Array payload accounting
// excludes CLR array headers and object alignment, and includes actor ranges.
internal sealed class PositionIndex
{
    private const double TimeEpsilon = 0.000001d;

    private readonly ActorRange[] actors;
    private readonly double[] times;
    private readonly double[] x;
    private readonly double[] y;
    private readonly double[] z;
    private readonly int[] dimensions;

    internal PositionIndex(DirectorReplayDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        List<DirectorReplayActorTrack> tracks = doc.Actors;
        actors = new ActorRange[tracks.Count];

        int totalSamples = 0;
        for (int actor = 0; actor < tracks.Count; actor++)
        {
            DirectorReplayList<DirectorReplayActorSample> samples = tracks[actor].Samples;
            EnsureResident(samples, actor);
            totalSamples = checked(totalSamples + samples.Count);
        }

        times = new double[totalSamples];
        x = new double[totalSamples];
        y = new double[totalSamples];
        z = new double[totalSamples];
        dimensions = new int[totalSamples];

        int first = 0;
        for (int actor = 0; actor < tracks.Count; actor++)
        {
            DirectorReplayList<DirectorReplayActorSample> samples = tracks[actor].Samples;
            actors[actor] = new ActorRange(first, samples.Count);
            for (int sampleIndex = 0; sampleIndex < samples.Count; sampleIndex++)
            {
                DirectorReplayActorSample sample = samples[sampleIndex];
                int destination = first + sampleIndex;
                times[destination] = sample.TimeSeconds;
                x[destination] = sample.X;
                y[destination] = sample.Y;
                z[destination] = sample.Z;
                dimensions[destination] = sample.Dimension;
            }

            first += samples.Count;
        }

        PayloadBytes = checked((long)totalSamples * (sizeof(double) * 4 + sizeof(int))
            + (long)actors.Length * (sizeof(int) * 2));
    }

    // Counts array element payloads only. It excludes the five sample-array
    // headers, the range-array header, and any CLR alignment padding.
    internal long PayloadBytes { get; }

    internal bool TrySample(int actor, double time, out DirectorReplayActorPosition position)
    {
        position = default;
        if ((uint)actor >= (uint)actors.Length)
        {
            return false;
        }

        ActorRange range = actors[actor];
        if (range.Count == 0)
        {
            return false;
        }

        double normalizedTime = double.IsFinite(time) ? Math.Max(0d, time) : 0d;
        int first = range.Start;
        int end = first + range.Count;

        if (LowerBound(first, end, normalizedTime) == first)
        {
            position = PositionAt(first);
            return true;
        }

        int high = UpperBound(first, end, normalizedTime);
        if (high == end)
        {
            position = PositionAt(end - 1);
            return true;
        }

        high = Math.Clamp(high, first + 1, end - 1);
        int low = high - 1;
        double duration = times[high] - times[low];
        if (dimensions[low] != dimensions[high] || duration <= TimeEpsilon)
        {
            position = normalizedTime - times[low] <= times[high] - normalizedTime
                ? PositionAt(low)
                : PositionAt(high);
            return true;
        }

        double amount = Math.Clamp((normalizedTime - times[low]) / duration, 0d, 1d);
        position = new DirectorReplayActorPosition(
            Lerp(x[low], x[high], amount),
            Lerp(y[low], y[high], amount),
            Lerp(z[low], z[high], amount),
            dimensions[low]);
        return true;
    }

    internal void Validate(DirectorReplayDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Actors.Count != actors.Length)
        {
            throw new InvalidDataException("Position index actor count differs from the source replay.");
        }

        for (int actor = 0; actor < actors.Length; actor++)
        {
            DirectorReplayList<DirectorReplayActorSample> samples = doc.Actors[actor].Samples;
            EnsureResident(samples, actor);
            ActorRange range = actors[actor];
            if (samples.Count != range.Count)
            {
                throw new InvalidDataException($"Position index sample count differs for actor {actor}.");
            }

            if (range.Count == 0)
            {
                Verify(actor, double.NaN, doc);
                continue;
            }

            Verify(actor, double.NegativeInfinity, doc);
            Verify(actor, -1d, doc);
            Verify(actor, 0d, doc);
            Verify(actor, double.NaN, doc);
            Verify(actor, double.PositiveInfinity, doc);

            int first = range.Start;
            int end = first + range.Count;
            Verify(actor, Math.BitDecrement(times[first]), doc);
            Verify(actor, times[first], doc);
            for (int sample = first + 1; sample < end; sample++)
            {
                Verify(actor, times[sample], doc);
                double midpoint = times[sample - 1]
                    + (times[sample] - times[sample - 1]) * 0.5d;
                Verify(actor, midpoint, doc);
            }

            Verify(actor, times[end - 1], doc);
            Verify(actor, Math.BitIncrement(times[end - 1]), doc);
        }
    }

    private void Verify(int actor, double time, DirectorReplayDocument doc)
    {
        bool expectedSuccess = DirectorReplayMath.TrySamplePosition(
            doc.Actors[actor], time, out DirectorReplayActorPosition expected);
        bool actualSuccess = TrySample(actor, time, out DirectorReplayActorPosition actual);
        if (expectedSuccess != actualSuccess || !SameBits(expected, actual))
        {
            throw new InvalidDataException($"Position index differs from replay sampling at actor {actor}, time {time:R}.");
        }
    }

    private DirectorReplayActorPosition PositionAt(int index)
        => new(x[index], y[index], z[index], dimensions[index]);

    private int LowerBound(int first, int end, double time)
    {
        int low = first;
        int high = end;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (times[middle] < time)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private int UpperBound(int first, int end, double time)
    {
        int low = first;
        int high = end;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (times[middle] <= time)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static double Lerp(double from, double to, double amount)
        => from + (to - from) * amount;

    private static bool SameBits(DirectorReplayActorPosition left, DirectorReplayActorPosition right)
        => BitConverter.DoubleToInt64Bits(left.X) == BitConverter.DoubleToInt64Bits(right.X)
            && BitConverter.DoubleToInt64Bits(left.Y) == BitConverter.DoubleToInt64Bits(right.Y)
            && BitConverter.DoubleToInt64Bits(left.Z) == BitConverter.DoubleToInt64Bits(right.Z)
            && left.Dimension == right.Dimension;

    private static void EnsureResident(
        DirectorReplayList<DirectorReplayActorSample> samples,
        int actor)
    {
        if (samples.IsPaged)
        {
            throw new InvalidOperationException(
                $"Position index requires resident actor samples. Materialize actor {actor} before benchmarking.");
        }
    }

    private readonly record struct ActorRange(int Start, int Count);
}
