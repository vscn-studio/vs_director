using System.Diagnostics;
using VSDirector.Data;

internal static class ReplayPageBenchmark
{
    internal static int Run(string path)
    {
        double? reference = null;
        foreach (string mode in new[] { "default", "playback", "prefetch" })
        {
            var doc = DirectorReplayPages.TryOpen(path) ?? throw new InvalidDataException();
            var pages = doc.Pages!;
            pages.PrefetchEnabled = mode != "playback";
            if (mode != "default") pages.ConfigurePlaybackCache();
            Console.WriteLine($"{doc.Actors.Count} actors, {doc.DurationSeconds:F3} seconds, cache limit={pages.CacheLimit / 1048576d:F1}MiB");
            var poses = doc.Actors.Select(_ => new DirectorReplayActorSample()).ToArray();
            double sum = 0;
            void Frame(double t)
            {
                using var batch = new DirectorReplayPages.ReadBatch(pages);
                for (int i = 0; i < doc.Actors.Count; i++)
                {
                    var track = doc.Actors[i];
                    if (!DirectorReplayMath.IsActorVisible(track, t)) continue;
                    if (!DirectorReplayMath.TrySamplePosition(track, t, out var pos)
                        || !DirectorReplayMath.TrySample(track, t, poses[i])) throw new InvalidDataException();
                    var pose = poses[i];
                    sum += pos.X + pose.Y + pose.Z + pose.Animations.Count;
                    foreach (var layer in pose.AnimationStates) sum += layer.Progress + layer.BlendedWeight;
                }
            }
            void Measure(string name, int frames, Func<int, double> time)
            {
                var elapsed = new double[frames];
                long reads = pages.PagesRead, opens = pages.PayloadFileOpens;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                pages.SetPlaybackAdvancing(name == "advance");
                for (int i = 0; i < frames; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    Frame(time(i));
                    elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    // Let the background workers run between ticks. Exclude waits from sampling time.
                    if (name == "advance") Thread.Sleep(16);
                }
                bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Console.WriteLine($"{mode} {name} frames={frames} mean={elapsed.Average():F3}ms peak={elapsed.Max():F3}ms pages={pages.PagesRead - reads} opens={pages.PayloadFileOpens - opens} KiB/frame={bytes / 1024d / frames:F1} cache={pages.ResidentBytes / 1048576d:F1}MiB");
            }
            Frame(doc.DurationSeconds / 2);
            Measure("repeat", 30, _ => doc.DurationSeconds / 2);
            Measure("advance", 120, i => doc.DurationSeconds / 2 + i / 30d);
            Measure("seek", 12, i => doc.DurationSeconds * (i % 3 + 1) / 4);
            Console.WriteLine($"checksum {sum:R}");
            if (reference.HasValue && reference.Value != sum) throw new InvalidDataException("Playback samples changed.");
            reference = sum;
        }
        MeasurePlayback(path);
        return 0;
    }

    // Follow a full timeline including native checkpoints and event streams.
    // Exclude opening/first-frame work, and leave time for the prefetch workers.
    private static void MeasurePlayback(string path)
    {
        var doc = DirectorReplayPages.TryOpen(path) ?? throw new InvalidDataException();
        var pages = doc.Pages!;
        pages.ConfigurePlaybackCache();
        var poses = doc.Actors.Select(_ => new DirectorReplayActorSample()).ToArray();
        var frames = new List<double>();
        int particle = 0, sound = 0, block = 0;
        for (int i = 0; i <= Math.Ceiling(doc.DurationSeconds * 30); i++)
        {
            double time = Math.Min(doc.DurationSeconds, i / 30d);
            long started = Stopwatch.GetTimestamp();
            pages.SetPlaybackAdvancing(i > 0);
            using (new DirectorReplayPages.ReadBatch(pages))
            {
                for (int j = 0; j < doc.Actors.Count; j++)
                {
                    var track = doc.Actors[j];
                    if (!DirectorReplayMath.IsActorVisible(track, time)) continue;
                    if (!DirectorReplayMath.TrySamplePosition(track, time, out _)
                        || !DirectorReplayMath.TrySample(track, time, poses[j])) throw new InvalidDataException();
                    _ = DirectorReplayMath.FindActorState(track, time);
                }
                while (particle < doc.ParticleEvents.Count && doc.ParticleEvents[particle].TimeSeconds <= time) particle++;
                while (sound < doc.SoundEvents.Count && doc.SoundEvents[sound].TimeSeconds <= time) sound++;
                while (block < doc.BlockEvents.Count && doc.BlockEvents[block].TimeSeconds <= time) block++;
            }
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (i == 0) Console.WriteLine($"initial load {elapsed:F3}ms");
            else frames.Add(elapsed);
            Thread.Sleep(16);
        }
        pages.SetPlaybackAdvancing(false);
        frames.Sort();
        Console.WriteLine($"full frames={frames.Count} mean={frames.Average():F3}ms p99={frames[(int)(frames.Count * .99)]:F3}ms peak={frames[^1]:F3}ms over16ms={frames.Count(t => t > 16)} pages={pages.PagesRead} opens={pages.PayloadFileOpens} events={particle + sound + block}");
    }
}
