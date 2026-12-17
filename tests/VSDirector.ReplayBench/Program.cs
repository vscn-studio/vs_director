using System.Diagnostics;
using System.Reflection;
using VSDirector.Data;

if (args is ["--compare-v3", var source, var destination])
{
    try { return await V3Comparison.RunAsync(source, destination); }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"V3 comparison failed. {exception.Message}");
        return 1;
    }
}

if (args.Length is 2 or 3 && args[0] == "--compare-reads")
{
    int passes = args.Length == 3 && int.TryParse(args[2], out int requested) ? Math.Clamp(requested, 1, 10) : 5;
    V3Comparison.CompareReads(Path.GetFullPath(args[1]), passes);
    return 0;
}

if (args.Length == 2 && args[0] == "--cache-probe")
{
    DirectorReplayDocument cacheProbe = Open(Path.GetFullPath(args[1]));
    SimulatePositionPageLru(cacheProbe, 31.234, passes: 3);
    ProbeHotWorkingSet(args[1], Open(Path.GetFullPath(args[1])));
    return 0;
}

if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: dotnet run --project tests/VSDirector.ReplayBench -- <replay.vsdreplay> [rounds] | --cache-probe <replay.vsdreplay> | --compare-v3 <source.vsdreplay> <new.vsdreplay> | --compare-reads <replay.vsdreplay> [rounds]");
    return 2;
}

string path = Path.GetFullPath(args[0]);
int rounds = args.Length > 1 && int.TryParse(args[1], out int parsed) ? Math.Clamp(parsed, 1, 10) : 3;
var initial = Open(path);
PrintOverview(path, initial);
PrintPageIndex(path, initial);
SimulatePositionPageLru(initial, 31.234, passes: 3);
ProbeHotWorkingSet(path, Open(path));

DirectorReplayDocument resident = MaterializePositionColumns(Open(path), out long sourcePages, out long sourceBytes, out long sourceChecksum);
var positionIndex = new PositionIndex(resident);
positionIndex.Validate(resident);
Console.WriteLine($"\nPosition index validated against every sample time, adjacent midpoint, boundary and non-finite input. " +
    $"Samples={resident.Actors.Sum(actor => actor.Samples.Count)}, payload={positionIndex.PayloadBytes} bytes " +
    "(arrays only, excludes CLR headers/alignment), source page reads=" + sourcePages + ", source compressed bytes=" + sourceBytes);

Bench.Compare("Playback position queries, 3 full sweeps over all actors", rounds,
    ("Paged full replay / shared 16 MiB LRU", () => QueryPaged(path, 31.234, passes: 3)),
    ("Resident position-only index", () => QueryIndex(positionIndex, resident, 31.234, passes: 3)));
Bench.Compare("Build position-only playback index from replay pages", rounds,
    ("Materialize positions + packed index arrays", () => BuildPositionIndex(path)));
Bench.Compare("Build position-only index from resident sample columns", rounds,
    ("Copy timestamp, XYZ and dimension columns", () => BuildResidentPositionIndex(resident, sourceChecksum)));

AnimationCapture.Run(Open(path), rounds);
NativeStateStorage.Run(Open(path), rounds);
return 0;

static DirectorReplayDocument Open(string path)
{
    DirectorReplayDocument document = DirectorReplayPages.TryOpen(path)
        ?? throw new InvalidDataException("The replay does not contain a supported indexed page container.");
    document.Pages!.PrefetchEnabled = false;
    return document;
}

static void PrintOverview(string path, DirectorReplayDocument doc)
{
    long samples = 0, states = 0, animations = 0, animationBytes = 0, stateBytes = 0, itemBytes = 0;
    foreach (DirectorReplayActorTrack actor in doc.Actors)
    {
        samples += actor.Samples.Count;
        states += actor.States.Count;
        foreach (DirectorReplayActorState state in actor.States) stateBytes += state.Data.Length;
        foreach (DirectorReplayActorSample sample in actor.Samples)
        {
            itemBytes += (sample.RightHandItem?.Length ?? 0) + (sample.LeftHandItem?.Length ?? 0);
            foreach (byte[] item in sample.EquipmentItems) itemBytes += item.Length;
            foreach (byte[] item in sample.BackpackItems) itemBytes += item.Length;
            animations += sample.AnimationStates.Count;
            foreach (DirectorReplayAnimationSample animation in sample.AnimationStates)
            {
                animationBytes += System.Text.Encoding.UTF8.GetByteCount(animation.Code ?? string.Empty)
                    + System.Text.Encoding.UTF8.GetByteCount(animation.StateCode ?? string.Empty);
                foreach (var entry in animation.ElementWeights)
                    animationBytes += System.Text.Encoding.UTF8.GetByteCount(entry.Key) + sizeof(float);
                foreach (var entry in animation.ElementBlendModes)
                    animationBytes += System.Text.Encoding.UTF8.GetByteCount(entry.Key) + sizeof(int);
            }
        }
    }
    Console.WriteLine($"Replay: {Path.GetFileName(path)}");
    Console.WriteLine($"File bytes={new FileInfo(path).Length}, duration={doc.DurationSeconds:F3}s, sample rate={doc.SampleRate:F2}, " +
        $"schema={doc.SchemaVersion}, actors={doc.Actors.Count}, samples={samples}, native states={states}, " +
        $"native state payload={stateBytes}, animation layers={animations}, approximate animation text/key bytes={animationBytes}, " +
        $"sample item payload(repeated logical)={itemBytes}, world chunks={doc.WorldSnapshot.Chunks.Count}, " +
        $"block entities={doc.WorldSnapshot.BlockEntities.Count}, block events={doc.BlockEvents.Count}, " +
        $"sounds={doc.SoundEvents.Count}, particles={doc.ParticleEvents.Count}");
}

static void PrintPageIndex(string path, DirectorReplayDocument doc)
{
    FieldInfo field = typeof(DirectorReplayPages).GetField("header", BindingFlags.Instance | BindingFlags.NonPublic)!;
    object header = field.GetValue(doc.Pages)!;
    var entries = (System.Collections.IDictionary)header.GetType().GetProperty("Entries")!.GetValue(header)!;
    var groups = new SortedDictionary<string, (int Pages, long Compressed, long ExpandedEstimate)>();
    foreach (System.Collections.DictionaryEntry item in entries)
    {
        string key = (string)item.Key;
        object page = item.Value!;
        string category = key.StartsWith("actor/", StringComparison.Ordinal)
            ? key.Contains("/samples/", StringComparison.Ordinal) ? "actor sample" :
              key.Contains("/states/", StringComparison.Ordinal) ? "actor state" : "actor snapshot"
            : key.StartsWith("chunk/", StringComparison.Ordinal) ? "world chunk" : key.Split('/')[0];
        groups.TryGetValue(category, out var group);
        groups[category] = (group.Pages + 1,
            group.Compressed + (int)page.GetType().GetProperty("Bytes")!.GetValue(page)!,
            group.ExpandedEstimate + (long)page.GetType().GetProperty("DecodedBytes")!.GetValue(page)!);
    }
    long totalCompressed = groups.Values.Sum(value => value.Compressed);
    long totalExpanded = groups.Values.Sum(value => value.ExpandedEstimate);
    Console.WriteLine("\nOn-disk page index breakdown (decoded bytes are the writer's cache-sizing estimate):");
    foreach (var group in groups)
        Console.WriteLine($"{group.Key}: pages={group.Value.Pages}, compressed={group.Value.Compressed}, " +
            $"expanded estimate={group.Value.ExpandedEstimate}, compressed share={(double)group.Value.Compressed / totalCompressed:P1}");
    Console.WriteLine($"Indexed payload total compressed={totalCompressed}, expanded estimate={totalExpanded}; file also contains the header/index.");
}

static void ProbeHotWorkingSet(string path, DirectorReplayDocument source)
{
    var pages = source.Pages!;
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long heapBase = GC.GetTotalMemory(true);
    Console.WriteLine("\nDemand-only position sampling by two-second seek step (OS page cache is not physical disk measurement):");
    for (double time = 0; time <= source.DurationSeconds; time += 2)
    {
        long readsBefore = pages.PagesRead, bytesBefore = pages.CompressedBytesRead;
        var timer = Stopwatch.StartNew();
        long checksum = 0; int actors = 0;
        foreach (DirectorReplayActorTrack actor in source.Actors)
            if (DirectorReplayMath.TrySamplePosition(actor, time, out DirectorReplayActorPosition p))
            {
                actors++;
                checksum = unchecked(checksum * 31 + BitConverter.DoubleToInt64Bits(p.X) + BitConverter.DoubleToInt64Bits(p.Y)
                    + BitConverter.DoubleToInt64Bits(p.Z) + p.Dimension);
            }
        timer.Stop();
        GC.Collect();
        long retainedHeap = Math.Max(0, GC.GetTotalMemory(true) - heapBase);
        Console.WriteLine($"t={time,5:F1}s actors={actors,3} newPages={pages.PagesRead - readsBefore,4} " +
            $"compressedBytes={pages.CompressedBytesRead - bytesBefore,9} cacheEstimate={pages.ResidentBytes,10} " +
            $"retainedHeapDelta={retainedHeap,10} elapsed={timer.Elapsed.TotalMilliseconds,8:F2}ms checksum={checksum}");
    }
}

static void SimulatePositionPageLru(DirectorReplayDocument doc, double time, int passes)
{
    object header = typeof(DirectorReplayPages).GetField("header", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(doc.Pages)!;
    var entries = (System.Collections.IDictionary)header.GetType().GetProperty("Entries")!.GetValue(header)!;
    var counts = (System.Collections.IDictionary)header.GetType().GetProperty("Counts")!.GetValue(header)!;
    var starts = (System.Collections.IDictionary)header.GetType().GetProperty("SegmentStarts")!.GetValue(header)!;
    var accessSequence = new List<string>(doc.Actors.Count * 2);
    foreach (int actor in Enumerable.Range(0, doc.Actors.Count))
    {
        string baseKey = $"actor/{actor}/samples";
        int count = (int)counts[baseKey]!;
        if (count == 0) continue;
        var sampleTimes = new double[count];
        var samplePages = new string[count];
        int[] pageStarts = ((IEnumerable<int>)starts[baseKey]!).ToArray();
        for (int pageIndex = 0; pageIndex < pageStarts.Length; pageIndex++)
        {
            string key = baseKey + "/" + pageIndex;
            double[] pageTimes = (double[])entries[key]!.GetType().GetProperty("Times")!.GetValue(entries[key])!;
            Array.Copy(pageTimes, 0, sampleTimes, pageStarts[pageIndex], pageTimes.Length);
            Array.Fill(samplePages, key, pageStarts[pageIndex], pageTimes.Length);
        }
        int lower = LowerBound(sampleTimes, time);
        if (lower == 0) accessSequence.Add(samplePages[0]);
        else
        {
            int upper = UpperBound(sampleTimes, time);
            if (upper == count) accessSequence.Add(samplePages[count - 1]);
            else
            {
                accessSequence.Add(samplePages[upper - 1]);
                accessSequence.Add(samplePages[upper]);
            }
        }
    }

    Console.WriteLine($"\nPosition-page LRU simulation for {doc.Actors.Count} actors, {passes} seeks at {time:F3}s " +
        "(position reads only; page cost uses the current estimated decoded size):");
    foreach (int limitMiB in new[] { 16, 24, 32, 64 })
    {
        long limit = limitMiB * 1024L * 1024L, resident = 0, reads = 0, hits = 0, compressedBytes = 0;
        var cache = new Dictionary<string, (long Bytes, LinkedListNode<string> Node)>();
        var lru = new LinkedList<string>();
        for (int pass = 0; pass < passes; pass++)
            foreach (string key in accessSequence)
            {
                if (cache.TryGetValue(key, out var item))
                {
                    hits++;
                    lru.Remove(item.Node); lru.AddFirst(item.Node);
                    continue;
                }
                reads++;
                object page = entries[key]!;
                compressedBytes += (int)page.GetType().GetProperty("Bytes")!.GetValue(page)!;
                long bytes = Math.Max(1, (long)page.GetType().GetProperty("DecodedBytes")!.GetValue(page)! * 3);
                if (bytes > limit) continue;
                while (resident + bytes > limit && lru.Last is { } tail)
                {
                    var evicted = cache[tail.Value]; resident -= evicted.Bytes;
                    cache.Remove(tail.Value); lru.RemoveLast();
                }
                var node = lru.AddFirst(key); cache.Add(key, (bytes, node)); resident += bytes;
            }
        Console.WriteLine($"LRU {limitMiB,2} MiB: position-page reads={reads}, cache hits={hits}, " +
            $"logical compressed bytes={compressedBytes}, ending estimate={resident}");
    }
}

static int LowerBound(double[] values, double target)
{
    int low = 0, high = values.Length;
    while (low < high)
    {
        int middle = low + (high - low) / 2;
        if (values[middle] < target) low = middle + 1; else high = middle;
    }
    return low;
}

static int UpperBound(double[] values, double target)
{
    int low = 0, high = values.Length;
    while (low < high)
    {
        int middle = low + (high - low) / 2;
        if (values[middle] <= target) low = middle + 1; else high = middle;
    }
    return low;
}

static DirectorReplayDocument MaterializePositionColumns(DirectorReplayDocument source, out long pages, out long bytes, out long checksum)
{
    long beforePages = source.Pages!.PagesRead, beforeBytes = source.Pages.CompressedBytesRead;
    checksum = 0;
    var result = new DirectorReplayDocument { Actors = new List<DirectorReplayActorTrack>(source.Actors.Count) };
    foreach (DirectorReplayActorTrack actor in source.Actors)
    {
        var copy = new DirectorReplayActorTrack { ActorKey = actor.ActorKey, Samples = new DirectorReplayList<DirectorReplayActorSample>() };
        for (int i = 0; i < actor.Samples.Count; i++)
        {
            DirectorReplayActorSample input = actor.Samples[i];
            checksum = unchecked(checksum * 31 + BitConverter.DoubleToInt64Bits(input.X) + BitConverter.DoubleToInt64Bits(input.Y)
                + BitConverter.DoubleToInt64Bits(input.Z) + BitConverter.DoubleToInt64Bits(input.TimeSeconds) + input.Dimension);
            copy.Samples.Add(new DirectorReplayActorSample
            {
                TimeSeconds = input.TimeSeconds, X = input.X, Y = input.Y, Z = input.Z, Dimension = input.Dimension
            });
        }
        result.Actors.Add(copy);
    }
    pages = source.Pages.PagesRead - beforePages;
    bytes = source.Pages.CompressedBytesRead - beforeBytes;
    return result;
}

static Metric QueryPaged(string path, double time, int passes)
{
    DirectorReplayDocument document = Open(path);
    long checksum = 0; int sampled = 0;
    for (int pass = 0; pass < passes; pass++)
        foreach (DirectorReplayActorTrack actor in document.Actors)
            if (DirectorReplayMath.TrySamplePosition(actor, time, out DirectorReplayActorPosition position))
            {
                sampled++;
                checksum = unchecked(checksum * 31 + BitConverter.DoubleToInt64Bits(position.X)
                    + BitConverter.DoubleToInt64Bits(position.Y) + BitConverter.DoubleToInt64Bits(position.Z) + position.Dimension);
            }
    return new Metric(sampled, Bytes: document.Pages!.CompressedBytesRead, Pages: document.Pages.PagesRead,
        Checksum: checksum, CacheHits: document.Pages.CacheHits);
}

static Metric QueryIndex(PositionIndex index, DirectorReplayDocument document, double time, int passes)
{
    long checksum = 0; int sampled = 0;
    for (int pass = 0; pass < passes; pass++)
        for (int actor = 0; actor < document.Actors.Count; actor++)
            if (index.TrySample(actor, time, out DirectorReplayActorPosition position))
            {
                sampled++;
                checksum = unchecked(checksum * 31 + BitConverter.DoubleToInt64Bits(position.X)
                    + BitConverter.DoubleToInt64Bits(position.Y) + BitConverter.DoubleToInt64Bits(position.Z) + position.Dimension);
            }
    return new Metric(sampled, Checksum: checksum);
}

static Metric BuildPositionIndex(string path)
{
    DirectorReplayDocument doc = Open(path);
    DirectorReplayDocument resident = MaterializePositionColumns(doc, out long pages, out long bytes, out long checksum);
    var index = new PositionIndex(resident);
    return new Metric(index.PayloadBytes, Bytes: bytes, Pages: pages, Checksum: checksum);
}

static Metric BuildResidentPositionIndex(DirectorReplayDocument doc, long checksum)
{
    var index = new PositionIndex(doc);
    return new Metric(index.PayloadBytes, Checksum: checksum);
}
