using System.Diagnostics;
using VSDirector.Data;

internal static class ReplayActorBenchmark
{
    internal static int Run(string path)
    {
        var doc = DirectorReplayPages.TryOpen(path) ?? throw new InvalidDataException();
        doc.Pages!.PrefetchEnabled = false;
        using var reads = new DirectorReplayPages.ReadBatch(doc.Pages);
        // Materialize the same source poses once. Keep file I/O outside the two timed loops.
        var tracks = doc.Actors.Where(a => a.Samples.Count > 1).Take(128).Select(a => new DirectorReplayActorTrack
        {
            ActorKey = a.ActorKey, EntityCode = a.EntityCode, PlayerUid = a.PlayerUid,
            Samples = a.Samples.Take(256).ToList()
        }).ToList();
        int count = tracks.Sum(t => t.Samples.Count);
        Console.WriteLine($"{tracks.Count} actors, {count} poses, {tracks.Sum(t => t.Samples.Sum(s => s.AnimationStates.Count))} layers");
        var target = new DirectorReplayDocument { Actors = tracks.Select(t => new DirectorReplayActorTrack { ActorKey = t.ActorKey }).ToList() };
        var destinations = tracks.Select(_ => new DirectorReplayActorSample()).ToArray();
        void Record()
        {
            using var session = new ReplayRecordingSession(target);
            foreach (var actor in target.Actors) session.Register(actor);
            for (int frame = 0; frame < 256; frame++)
                for (int i = 0; i < tracks.Count; i++)
                    if (frame < tracks[i].Samples.Count) session.Capture(target.Actors[i], tracks[i].Samples[frame]);
            session.Freeze();
            if (target.Actors.Sum(a => a.Samples.Count) != count) throw new InvalidDataException();
        }
        double checksum = 0;
        void Play()
        {
            double sum = 0;
            for (int frame = 1; frame < 256; frame++)
                for (int i = 0; i < tracks.Count; i++)
                {
                    var t = tracks[i];
                    if (frame >= t.Samples.Count) continue;
                    double time = (t.Samples[frame - 1].TimeSeconds + t.Samples[frame].TimeSeconds) / 2;
                    var pose = destinations[i];
                    if (!DirectorReplayMath.TrySample(t, time, pose)) throw new InvalidDataException();
                    sum += pose.X + pose.Y + pose.Z + pose.Animations.Count;
                    foreach (var layer in pose.AnimationStates) sum += layer.Progress + layer.BlendedWeight;
                }
            checksum = sum;
        }
        Measure("record", Record);
        Measure("play", Play);
        Console.WriteLine($"checksum {checksum:R}");
        return 0;
    }

    private static void Measure(string label, Action run)
    {
        run();
        run();
        long[] ticks = new long[7], bytes = new long[7];
        for (int i = 0; i < ticks.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            run();
            ticks[i] = Stopwatch.GetTimestamp() - start;
            bytes[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(bytes);
        Array.Sort(ticks);
        Console.WriteLine($"{label} median {ticks[3] * 1000d / Stopwatch.Frequency:F3} ms, {bytes[3]} bytes");
    }
}
