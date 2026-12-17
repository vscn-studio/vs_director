namespace VSDirector.Data;

// Copies only value data from native server updates. It owns no Entity objects.
internal readonly record struct DirectorReplayServerMotion(
    int Tick, double ArrivalSeconds, double X, double Y, double Z, int Dimension,
    float Yaw, float Pitch, float Roll, float HeadYaw, float HeadPitch, float BodyYaw,
    double MotionX, double MotionY, double MotionZ, int Controls, bool Teleport)
{
    internal void ApplyTo(DirectorReplayActorSample sample)
    {
        sample.X = X;
        sample.Y = Y;
        sample.Z = Z;
        sample.Dimension = Dimension;
        sample.Yaw = Yaw;
        sample.Pitch = Pitch;
        sample.Roll = Roll;
        sample.HeadYaw = HeadYaw;
        sample.HeadPitch = HeadPitch;
        sample.BodyYaw = sample.BodyYawServer = BodyYaw;
        sample.HasMotion = true;
        sample.MotionX = MotionX;
        sample.MotionY = MotionY;
        sample.MotionZ = MotionZ;
        sample.Controls = sample.ServerControls = Controls;
        // Reuse the existing observer-pose reconstruction during save.
        sample.HasThirdPersonPose = false;
    }
}

internal sealed class DirectorReplayServerMotionBuffer
{
    internal const int Capacity = 128;
    private readonly DirectorReplayServerMotion[] points = new DirectorReplayServerMotion[Capacity];
    private readonly double[] times = new double[Capacity];
    private int start, count;
    private double discontinuitySeconds = double.NegativeInfinity;

    internal int Count => count;
    internal DirectorReplayServerMotion Latest => At(count - 1);
    private DirectorReplayServerMotion At(int index) => points[(start + index) % Capacity];

    internal void Add(DirectorReplayServerMotion point)
    {
        if (!double.IsFinite(point.ArrivalSeconds) || !double.IsFinite(point.X)
            || point.ArrivalSeconds < 0 || !double.IsFinite(point.Y) || !double.IsFinite(point.Z)
            || !float.IsFinite(point.Yaw) || !float.IsFinite(point.Pitch) || !float.IsFinite(point.Roll)
            || !float.IsFinite(point.HeadYaw) || !float.IsFinite(point.HeadPitch) || !float.IsFinite(point.BodyYaw)
            || !double.IsFinite(point.MotionX) || !double.IsFinite(point.MotionY) || !double.IsFinite(point.MotionZ)) return;
        if (count > 0)
        {
            DirectorReplayServerMotion previous = At(count - 1);
            if (point.Tick == previous.Tick || point.ArrivalSeconds < previous.ArrivalSeconds) return;
            if (point.Tick < previous.Tick)
            {
                start = count = 0;
                discontinuitySeconds = point.ArrivalSeconds;
            }
            if (point.Dimension != previous.Dimension)
            {
                start = count = 0;
                discontinuitySeconds = point.ArrivalSeconds;
            }
        }
        if (point.Teleport) discontinuitySeconds = point.ArrivalSeconds;
        if (count == Capacity)
        {
            start = (start + 1) % Capacity;
            count--;
        }
        points[(start + count++) % Capacity] = point;
    }

    // Used only for actual capture gaps. Ordinary frames keep their rendered pose.
    // Native interpolation uses tick * 1/15 second in both supported game versions.
    internal int Recover(
        DirectorReplayActorTrack track, DirectorReplayActorSample right, int maximum,
        long deadline = long.MaxValue,
        DirectorReplayActorSample? previousSample = null,
        Action<DirectorReplayActorSample>? captureRecovered = null)
    {
        if (count < 2 || maximum <= 0 || (previousSample is null && track.Samples.Count == 0)) return 0;
        DirectorReplayActorSample left = previousSample ?? track.Samples[^1];
        double gap = right.TimeSeconds - left.TimeSeconds;
        if (gap < 0.1d || left.Dimension != right.Dimension) return 0;
        times[count - 1] = Math.Min(right.TimeSeconds, At(count - 1).ArrivalSeconds);
        for (int i = count - 2; i >= 0; i--)
        {
            double interval = Math.Clamp((long)At(i + 1).Tick - At(i).Tick, 1L, 5L) / 15d;
            times[i] = Math.Min(At(i).ArrivalSeconds, times[i + 1] - interval);
        }
        for (int i = 0; i < count; i++)
        {
            if (times[i] > left.TimeSeconds && times[i] <= right.TimeSeconds
                && (At(i).Teleport || At(i).Dimension != right.Dimension)
                || At(i).ArrivalSeconds >= right.TimeSeconds && At(i).Dimension != right.Dimension) return 0;
        }
        if (discontinuitySeconds > left.TimeSeconds && discontinuitySeconds <= right.TimeSeconds) return 0;

        int first = 0, last = count - 1;
        while (first < count && times[first] <= left.TimeSeconds + 0.00001d) first++;
        while (last >= first && times[last] >= right.TimeSeconds - 0.00001d) last--;
        int available = last - first + 1;
        int selected = Math.Min(available, maximum);
        int recovered = 0;
        for (int index = 0; index < selected; index++)
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) break;
            int i = selected == 1 ? last : first + (int)((long)index * (available - 1) / (selected - 1));
            double time = times[i];
            DirectorReplayServerMotion point = At(i);
            var sample = new DirectorReplayActorSample();
            DirectorReplayMath.InterpolateSample(track, left, right, time, sample);
            point.ApplyTo(sample);
            if (captureRecovered is null) track.Samples.Add(sample);
            else captureRecovered(sample);
            recovered++;
        }
        return recovered;
    }

    internal bool TryApplyLatest(double afterSeconds, double throughSeconds, DirectorReplayActorSample sample)
    {
        if (count == 0) return false;
        double time = Math.Min(throughSeconds, At(count - 1).ArrivalSeconds);
        if (time <= afterSeconds + 0.00001d || time > throughSeconds)
            return false;
        At(count - 1).ApplyTo(sample);
        return true;
    }
}
