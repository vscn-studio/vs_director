using System.Diagnostics;
using System.Security.Cryptography;
using VSDirector.Data;

internal static class V3Comparison
{
    // Deliberately revisit a hot page, jump both ways and include both boundaries.
    private static readonly double[] Fractions =
        [0, .25, .5, .5, .5, .75, 1, .875, .125, .375, .625, .125, 0];

    internal static async Task<int> RunAsync(string sourcePath, string destinationPath)
    {
        string source = Path.GetFullPath(sourcePath);
        string destination = Path.GetFullPath(destinationPath);
        if (!source.EndsWith(DirectorReplayPages.PrimaryExtension, StringComparison.OrdinalIgnoreCase)
            || !destination.EndsWith(DirectorReplayPages.PrimaryExtension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Both paths must end in .vsdreplay.");
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException($"Destination already exists. Refusing to overwrite {destination}.");
        if (!Directory.Exists(Path.GetDirectoryName(destination)))
            throw new DirectoryNotFoundException("Destination directory must already exist.");

        using var original = File.OpenRead(source);
        byte[] hash = SHA256.HashData(original);
        int sourceVersion = VersionOf(source);
        if (sourceVersion is < 1 or >= 3)
            throw new InvalidDataException($"Expected a V1/V2 source replay, found container version {sourceVersion}.");
        string staging = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.vsdreplay");
        Console.WriteLine($"Source v{sourceVersion} bytes={original.Length} SHA256={Convert.ToHexString(hash)}");
        Console.WriteLine("Single conversion and one pass per workload. CPU and managed allocations cover the process.");
        Console.WriteLine("Fresh decoder cache per pass, prefetch disabled. Compressed bytes include OS cache hits.");
        try
        {
            using (var export = new Measurement("Export V3"))
                await DirectorReplayIO.ExportV3Async(source, staging);
            if (VersionOf(staging) != 3)
                throw new InvalidDataException("Converted file does not have a V3 container.");
            long length = new FileInfo(staging).Length;
            Console.WriteLine($"V3 bytes={length} change={length - original.Length:+0;-0;0} " +
                $"({(length / (double)original.Length - 1) * 100:+0.00;-0.00;0.00}%)");
            Compare(source, staging);
            original.Position = 0;
            if (!SHA256.HashData(original).AsSpan().SequenceEqual(hash))
                throw new InvalidDataException("Source replay changed during comparison.");

            // Publish only a verified file, even if someone creates the target during conversion.
            File.Move(staging, destination, overwrite: false);
            Console.WriteLine($"PASS source SHA256 unchanged. Verified V3 replay saved to {destination}");
            return 0;
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private static void Compare(string source, string destination)
    {
        var overview = ReadOverview(source);
        var convertedOverview = ReadOverview(destination);
        if (overview.Actors != convertedOverview.Actors || Bits(overview.Duration) != Bits(convertedOverview.Duration)
            || !double.IsFinite(overview.Duration) || overview.Duration < 0)
            throw new InvalidDataException("Replay duration or actor count differs.");
        ValidateActorMetadata(source, destination, overview.Actors);
        int actors = overview.Actors;
        long states = overview.States;
        double[] times = Fractions.Select(fraction => fraction * overview.Duration).ToArray();
        Console.WriteLine($"Duration={overview.Duration:R}s actors={actors} samples={overview.Samples} states={states}");
        Console.WriteLine("Seek times (s) " + string.Join(", ", times.Select(time => time.ToString("R"))));

        // Exercise JIT and cold page decoders, then release their caches before measurement.
        Warmup(source, times[2]);
        Warmup(destination, times[2]);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var original = SeekPositions(source, "Source", times);
        var converted = SeekPositions(destination, "V3", times);
        VerifyPositions(original, converted, actors, times);
        Console.WriteLine($"PASS {original.Length} position queries agree bit-for-bit.");

        ReadCheckpoints(source, "Source");
        ReadCheckpoints(destination, "V3");
        ValidateCheckpoints(source, destination, actors, states);
        ValidateFullContent(source, destination, actors);
    }

    internal static void CompareReads(string path, int rounds)
    {
        var overview = ReadOverview(path);
        double[] times = Fractions.Select(fraction => fraction * overview.Duration).ToArray();
        Console.WriteLine($"{overview.Actors} actors, {times.Length} seeks per pass, fresh page cache and prefetch off.");
        Warmup(path, times[2]);
        for (int i = 0; i < rounds; i++)
        {
            bool batchFirst = i % 2 == 1;
            CompareReadMode(path, "position only", times, overview.Actors, batchFirst);
            CompareReadMode(path, "full pose", times, overview.Actors, !batchFirst);
        }
        Console.WriteLine($"PASS {rounds} rounds of batched and individual position/full-pose reads agree bit-for-bit.");
    }

    private static void CompareReadMode(string path, string mode, double[] times, int actors, bool batchFirst)
    {
        bool fullPose = mode == "full pose";
        var first = SeekPositions(path, (batchFirst ? "Batched " : "Individual ") + mode,
            times, batchFirst, fullPose);
        var second = SeekPositions(path, (batchFirst ? "Individual " : "Batched ") + mode,
            times, !batchFirst, fullPose);
        VerifyPositions(first, second, actors, times);
    }

    private static void VerifyPositions((bool Found, DirectorReplayActorPosition Position)[] original,
        (bool Found, DirectorReplayActorPosition Position)[] converted, int actors, double[] times)
    {
        for (int i = 0; i < original.Length; i++)
        {
            var x = original[i];
            var y = converted[i];
            if (x.Found != y.Found || Bits(x.Position.X) != Bits(y.Position.X)
                || Bits(x.Position.Y) != Bits(y.Position.Y) || Bits(x.Position.Z) != Bits(y.Position.Z)
                || x.Position.Dimension != y.Position.Dimension)
                throw new InvalidDataException($"Position differs for actor {i % actors} at {times[i / actors]:R}s.");
        }
    }

    private static void ValidateFullContent(string source, string destination, int actors)
    {
        var a = Open(source);
        var b = Open(destination);
        long poses = 0;
        using (var measurement = new Measurement("Streamed full pose equality", a.Pages, b.Pages))
        {
            for (int actor = 0; actor < actors; actor++)
                for (int index = 0; index < a.Actors[actor].Samples.Count; index++)
                {
                    byte[] left = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(a.Actors[actor].Samples[index]);
                    byte[] right = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(b.Actors[actor].Samples[index]);
                    if (!left.AsSpan().SequenceEqual(right))
                        throw new InvalidDataException($"Complete actor pose {index} differs at track {actor}.");
                    poses++;
                }
        }
        Console.WriteLine($"PASS all {poses} complete actor pose samples match.");

        CompareList(a.BlockEvents, b.BlockEvents, "block events");
        CompareList(a.ParticleEvents, b.ParticleEvents, "particle events");
        CompareList(a.SoundEvents, b.SoundEvents, "sound events");
        CompareList(a.VoiceFrames, b.VoiceFrames, "voice frames");
        CompareList(a.ClockSamples, b.ClockSamples, "clock samples");
        CompareWorld(a.WorldSnapshot, b.WorldSnapshot);
    }

    private static void CompareList<T>(IReadOnlyList<T> left, IReadOnlyList<T> right, string name)
    {
        if (left.Count != right.Count) throw new InvalidDataException($"{name} count differs.");
        for (int i = 0; i < left.Count; i++)
        {
            byte[] x = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(left[i]);
            byte[] y = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(right[i]);
            if (!x.AsSpan().SequenceEqual(y)) throw new InvalidDataException($"{name} differ at index {i}.");
        }
        Console.WriteLine($"PASS all {left.Count} {name} match.");
    }

    private static void CompareWorld(DirectorReplayWorldSnapshot left, DirectorReplayWorldSnapshot right)
    {
        if (left.Dimension != right.Dimension || left.FollowCaptureArea != right.FollowCaptureArea
            || left.MapSizeY != right.MapSizeY || left.Chunks.Count != right.Chunks.Count
            || left.BlockEntities.Count != right.BlockEntities.Count)
            throw new InvalidDataException("World baseline metadata or counts differ.");
        for (int i = 0; i < left.Chunks.Count; i++)
        {
            var x = left.Chunks[i];
            var y = right.Chunks[i];
            if (x.ChunkX != y.ChunkX || x.ChunkY != y.ChunkY || x.ChunkZ != y.ChunkZ
                || x.ChunkHash != y.ChunkHash || x.ChunkVersion != y.ChunkVersion
                || Bits(x.CapturedAtSeconds) != Bits(y.CapturedAtSeconds)
                || !x.SolidRuns.Select(run => (run.BlockId, run.Length)).SequenceEqual(y.SolidRuns.Select(run => (run.BlockId, run.Length)))
                || !x.FluidRuns.Select(run => (run.BlockId, run.Length)).SequenceEqual(y.FluidRuns.Select(run => (run.BlockId, run.Length))))
                throw new InvalidDataException($"World terrain differs at chunk {i}.");
        }
        for (int i = 0; i < left.BlockEntities.Count; i++)
        {
            var x = left.BlockEntities[i];
            var y = right.BlockEntities[i];
            if (x.X != y.X || x.Y != y.Y || x.Z != y.Z || x.Dimension != y.Dimension
                || x.ClassName != y.ClassName || !x.Data.AsSpan().SequenceEqual(y.Data))
                throw new InvalidDataException($"World block entity differs at index {i}.");
        }
        Console.WriteLine($"PASS world baseline, {left.Chunks.Count} chunks and {left.BlockEntities.Count} block entities match.");
    }

    private static void ValidateCheckpoints(string source, string destination, int actors, long states)
    {
        var a = Open(source);
        var b = Open(destination);
        // Compare one pair at a time without retaining either complete state history.
        long payloadBytes = 0;
        using (var measurement = new Measurement("Compare all checkpoint payloads", a.Pages, b.Pages))
        {
            for (int i = 0; i < actors; i++)
            {
                var left = a.Actors[i];
                var right = b.Actors[i];
                byte[] initial = left.InitialState;
                if (!initial.AsSpan().SequenceEqual(right.InitialState))
                    throw new InvalidDataException($"Initial checkpoint differs for actor {i}.");
                payloadBytes += initial.Length;
                for (int j = 0; j < left.States.Count; j++)
                {
                    var x = left.States[j];
                    var y = right.States[j];
                    if (Bits(x.TimeSeconds) != Bits(y.TimeSeconds) || !x.Data.AsSpan().SequenceEqual(y.Data))
                        throw new InvalidDataException($"Checkpoint {j} differs for actor {i}.");
                    payloadBytes += x.Data.Length;
                }
            }
        }
        Console.WriteLine($"PASS {actors} initial and {states} timed checkpoints agree byte-for-byte, payload={payloadBytes} bytes.");
    }

    private static (bool Found, DirectorReplayActorPosition Position)[] SeekPositions(
        string path, string version, double[] times, bool batch = true, bool fullPose = false)
    {
        var doc = Open(path);
        var result = new (bool, DirectorReplayActorPosition)[checked(times.Length * doc.Actors.Count)];
        var elapsed = new double[times.Length];
        int index = 0;
        using (var measurement = new Measurement($"{version} position seeks", doc.Pages))
        {
            for (int i = 0; i < times.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                using (new DirectorReplayPages.ReadBatch(batch ? doc.Pages : null))
                {
                    var sampled = new DirectorReplayActorSample();
                    foreach (var actor in doc.Actors)
                    {
                        bool found;
                        DirectorReplayActorPosition position;
                        if (fullPose)
                        {
                            found = DirectorReplayMath.TrySample(actor, times[i], sampled);
                            position = found
                                ? new(sampled.X, sampled.Y, sampled.Z, sampled.Dimension)
                                : default;
                        }
                        else found = DirectorReplayMath.TrySamplePosition(actor, times[i], out position);
                        result[index++] = (found, position);
                    }
                }
                elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        Console.WriteLine($"  All actors per seek, median={Bench.Percentile(elapsed, .5):F2}ms " +
            $"p95={Bench.Percentile(elapsed, .95):F2}ms");
        return result;
    }

    private static void ReadCheckpoints(string path, string version)
    {
        var doc = Open(path);
        long bytes = 0;
        using (var measurement = new Measurement($"{version} all checkpoints", doc.Pages))
        {
            using var reads = new DirectorReplayPages.ReadBatch(doc.Pages);
            foreach (var actor in doc.Actors)
            {
                bytes += actor.InitialState.Length;
                for (int j = 0; j < actor.States.Count; j++)
                    bytes += actor.States[j].Data.Length;
            }
        }
        Console.WriteLine($"  Decoded checkpoint payload={bytes} bytes");
    }

    private static void Warmup(string path, double time)
    {
        var doc = Open(path);
        foreach (var actor in doc.Actors.Take(4))
        {
            DirectorReplayMath.TrySamplePosition(actor, time, out _);
            _ = actor.InitialState;
            _ = DirectorReplayMath.FindActorState(actor, time);
        }
    }

    private static DirectorReplayDocument Open(string path)
    {
        var doc = DirectorReplayPages.TryOpen(path) ?? throw new InvalidDataException("Missing indexed replay.");
        doc.Pages!.PrefetchEnabled = false;
        return doc;
    }

    private static (int Actors, double Duration, long Samples, long States) ReadOverview(string path)
    {
        var doc = Open(path);
        if (doc.Actors.Count == 0) throw new InvalidDataException("Replay has no actors to compare.");
        long samples = 0, states = 0;
        foreach (var actor in doc.Actors)
        {
            samples += actor.Samples.Count;
            states += actor.States.Count;
        }
        return (doc.Actors.Count, doc.DurationSeconds, samples, states);
    }

    private static void ValidateActorMetadata(string source, string destination, int actors)
    {
        var left = Open(source);
        var right = Open(destination);
        for (int i = 0; i < actors; i++)
            if (left.Actors[i].ActorKey != right.Actors[i].ActorKey
                || left.Actors[i].Samples.Count != right.Actors[i].Samples.Count
                || left.Actors[i].States.Count != right.Actors[i].States.Count)
                throw new InvalidDataException($"Actor identity or sample counts differ at index {i}.");
    }

    private static long Bits(double value) => BitConverter.DoubleToInt64Bits(value);

    private static int VersionOf(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (reader.ReadUInt32() != 0x52445356u) throw new InvalidDataException("Unexpected replay signature.");
        reader.ReadInt64();
        return reader.ReadInt32();
    }

    private sealed class Measurement : IDisposable
    {
        private readonly string name;
        private readonly DirectorReplayPages?[] pages;
        private readonly Process process = Process.GetCurrentProcess();
        private readonly long allocated, started;
        private readonly int gc0, gc1, gc2;
        private readonly TimeSpan cpu;

        internal Measurement(string name, params DirectorReplayPages?[] pages)
        {
            this.name = name;
            this.pages = pages;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            cpu = process.TotalProcessorTime;
            gc0 = GC.CollectionCount(0);
            gc1 = GC.CollectionCount(1);
            gc2 = GC.CollectionCount(2);
            allocated = GC.GetTotalAllocatedBytes(true);
            started = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            process.Dispose();
            long pageReads = pages.Sum(static page => page?.PagesRead ?? 0);
            long compressedBytes = pages.Sum(static page => page?.CompressedBytesRead ?? 0);
            long cacheHits = pages.Sum(static page => page?.CacheHits ?? 0);
            long opens = pages.Sum(static page => page?.PayloadFileOpens ?? 0);
            Console.WriteLine($"{name} wall={elapsed:F2}ms cpu={cpuMs:F2}ms allocated={bytes} bytes " +
                $"GC0/1/2={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2}" +
                (pages.Length == 0 ? "" : $" pages={pageReads} compressedBytes={compressedBytes} cacheHits={cacheHits} opens={opens}"));
        }
    }
}
