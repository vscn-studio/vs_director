using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using VSDirector.Data;

internal static class ReplayElementSamplingChecks
{
    private static readonly JsonSerializerOptions CompareOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal static void Run()
    {
        CompareRandomizedSamples();
        CompareStableSortTiesAndNonFiniteKeyTimes();
        MeasureHotSampling();
    }

    private static void CompareRandomizedSamples()
    {
        var random = new Random(0x5eed);
        Guid selectedTrack = Id(1);
        var queries = new List<double> { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -1, 0 };
        for (int i = 0; i < 40; i++)
        {
            double time = i * .05;
            queries.Add(time);
            queries.Add(time + 0.0000005d);
            queries.Add(time + 0.000001d);
            queries.Add(time + 0.0000015d);
        }
        for (int i = 0; i < 30; i++) queries.Add(random.NextDouble() * 2d);

        for (int fixture = 0; fixture < 80; fixture++)
        {
            var frames = new List<DirectorReplayElementKeyframe>();
            for (int i = 0; i < 24; i++)
            {
                int timeBin = random.Next(0, 40);
                frames.Add(new DirectorReplayElementKeyframe
                {
                    Id = Id(fixture * 32 + i + 2),
                    TrackId = random.Next(5) == 0 ? Id(999) : selectedTrack,
                    TrackType = random.Next(9) == 0
                        ? DirectorReplayElementTrackType.Weather
                        : DirectorReplayElementTrackType.CameraShake,
                    TimeSeconds = timeBin * .05,
                    InterpolationToNext = (DirectorReplayElementInterpolation)random.Next(
                        Enum.GetValues<DirectorReplayElementInterpolation>().Length),
                    EndsElement = random.Next(11) == 0,
                    X = random.NextDouble() * 20 - 10,
                    Y = random.NextDouble() * 20 - 10,
                    Z = random.NextDouble() * 20 - 10,
                    Distance = random.NextDouble() * 20,
                    Yaw = (float)(random.NextDouble() * 360 - 180),
                    Pitch = (float)(random.NextDouble() * 180 - 90),
                    Roll = (float)(random.NextDouble() * 360 - 180),
                    Fov = (float)(random.NextDouble() * 149 + 1),
                    TickRate = (float)(random.NextDouble() * 60),
                    TimelapseTick = random.Next(0, 24000),
                    TimeOfDayTick = random.Next(0, 24000),
                    FrequencyX = (float)random.NextDouble() * 10,
                    AmplitudeY = (float)random.NextDouble() * 4,
                    GradeContrast = (float)random.NextDouble() * 2 - 1,
                    GradeVignette = (float)random.NextDouble(),
                    Volume = (float)random.NextDouble(),
                    AudioPitch = (float)(random.NextDouble() * 2),
                    Text = "frame-" + i
                });
            }
            if (fixture % 7 == 0) frames.Add(null!);

            foreach (double time in queries)
            {
                bool optimizedFound = DirectorReplayElementTimeline.TrySample(
                    frames, DirectorReplayElementTrackType.CameraShake, selectedTrack, time,
                    out DirectorReplayElementKeyframe optimized);
                bool referenceFound = DirectorReplayElementTimeline.TrySampleOrdered(
                    frames, DirectorReplayElementTrackType.CameraShake, selectedTrack, time,
                    out DirectorReplayElementKeyframe reference);
                Require(optimizedFound == referenceFound, $"Sampling availability differed at {time:R}.");
                Require(SamplesMatch(optimized, reference, optimizedFound),
                    $"Sampling output differed at {time:R} in fixture {fixture}.");
            }

            // The runtime path has no retained index, so direct inspector edits
            // are visible on the very next playback sample.
            DirectorReplayElementKeyframe editable = frames.First(frame =>
                frame is not null && frame.TrackId == selectedTrack
                && frame.TrackType == DirectorReplayElementTrackType.CameraShake);
            editable.TimeSeconds = .333;
            editable.Fov = 123f;
            bool afterEdit = DirectorReplayElementTimeline.TrySample(
                frames, DirectorReplayElementTrackType.CameraShake, selectedTrack, .333,
                out DirectorReplayElementKeyframe editedSample);
            bool referenceAfterEdit = DirectorReplayElementTimeline.TrySampleOrdered(
                frames, DirectorReplayElementTrackType.CameraShake, selectedTrack, .333,
                out DirectorReplayElementKeyframe referenceEdit);
            Require(afterEdit == referenceAfterEdit
                && SamplesMatch(editedSample, referenceEdit, afterEdit),
                "A same-list edit was not reflected by the next sample.");
        }
        Console.WriteLine("PASS replay element sampling matches sorted reference across randomized keys, duplicate times, edits and non-finite seeks");
    }

    private static void CompareStableSortTiesAndNonFiniteKeyTimes()
    {
        Guid trackId = Id(6000);
        Guid duplicateId = Id(6001);
        var frames = new List<DirectorReplayElementKeyframe>
        {
            MakeFrame(duplicateId, trackId, double.NaN, 31),
            MakeFrame(Id(6002), trackId, 0, 10),
            MakeFrame(duplicateId, trackId, 1, 20),
            MakeFrame(duplicateId, trackId, 1, 21),
            MakeFrame(Id(6003), trackId, double.NegativeInfinity, -10),
            MakeFrame(Id(6004), trackId, double.PositiveInfinity, 40),
            MakeFrame(Id(6005), Id(6006), 0.5, 100)
        };

        foreach (double time in new[] { -1d, 0d, 0.5d, 1d, 2d, double.NaN, double.NegativeInfinity, double.PositiveInfinity })
        {
            bool optimizedFound = DirectorReplayElementTimeline.TrySample(
                frames, DirectorReplayElementTrackType.Sky, trackId, time,
                out DirectorReplayElementKeyframe optimized);
            bool referenceFound = DirectorReplayElementTimeline.TrySampleOrdered(
                frames, DirectorReplayElementTrackType.Sky, trackId, time,
                out DirectorReplayElementKeyframe reference);
            Require(optimizedFound == referenceFound && SamplesMatch(optimized, reference, optimizedFound),
                $"Stable-sort ties or non-finite key times differed at {time:R}.");
        }
        Console.WriteLine("PASS replay element sampling preserves stable ordering for tied IDs and non-finite key times");
    }

    private static DirectorReplayElementKeyframe MakeFrame(Guid id, Guid trackId, double time, double value)
        => new()
        {
            Id = id,
            TrackId = trackId,
            TrackType = DirectorReplayElementTrackType.Sky,
            TimeSeconds = time,
            X = value,
            InterpolationToNext = DirectorReplayElementInterpolation.Smooth
        };

    private static bool SamplesMatch(
        DirectorReplayElementKeyframe optimized,
        DirectorReplayElementKeyframe reference,
        bool found)
    {
        // An unsuccessful TrySample returns a fresh default keyframe with a random ID.
        // That identity is intentionally not stable, so compare the remaining output.
        DirectorReplayElementKeyframe comparable = optimized;
        if (!found)
        {
            comparable = optimized.DeepClone();
            comparable.Id = reference.Id;
        }
        return JsonSerializer.Serialize(comparable, CompareOptions)
            == JsonSerializer.Serialize(reference, CompareOptions);
    }

    private static void MeasureHotSampling()
    {
        Guid trackId = Id(7000);
        foreach (int count in new[] { 3, 30, 300, 3000 })
        {
            var frames = new List<DirectorReplayElementKeyframe>(count);
            for (int i = 0; i < count; i++)
                frames.Add(new DirectorReplayElementKeyframe
                {
                    Id = Id(i + 7001),
                    TrackId = trackId,
                    TrackType = DirectorReplayElementTrackType.Sky,
                    TimeSeconds = i / 30d,
                    Fov = 60 + i * .001f,
                    InterpolationToNext = DirectorReplayElementInterpolation.Smooth
                });

            double time = frames[^1].TimeSeconds * .623d;
            DirectorReplayElementKeyframe sample = null!;
            bool Optimized() => DirectorReplayElementTimeline.TrySample(
                frames, DirectorReplayElementTrackType.Sky, trackId, time, out sample);
            bool Ordered() => DirectorReplayElementTimeline.TrySampleOrdered(
                frames, DirectorReplayElementTrackType.Sky, trackId, time, out sample);
            int iterations = Math.Clamp(30_000 / count, 25, 10_000);
            var optimized = Measure(Optimized, iterations);
            var ordered = Measure(Ordered, iterations);
            Require(optimized.Found == ordered.Found && sample is not null,
                "Sampling benchmark fixture did not produce a value.");
            Console.WriteLine($"PASS {count} element keyframes, {iterations} samples: "
                + $"{ordered.Milliseconds:F2} vs {optimized.Milliseconds:F2} ms, "
                + $"{ordered.Bytes} vs {optimized.Bytes} B (5-round median)");
        }
    }

    private static (double Milliseconds, long Bytes, bool Found) Measure(Func<bool> sample, int iterations)
    {
        for (int i = 0; i < 32; i++) sample();
        var times = new long[5];
        var allocations = new long[5];
        bool found = false;
        for (int round = 0; round < times.Length; round++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) found = sample();
            times[round] = Stopwatch.GetTimestamp() - start;
            allocations[round] = GC.GetAllocatedBytesForCurrentThread() - bytes;
        }
        Array.Sort(times);
        Array.Sort(allocations);
        return (times[2] * 1000d / Stopwatch.Frequency, allocations[2], found);
    }

    private static Guid Id(int value)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return new Guid(bytes);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
