using System.Buffers;
using System.IO.Compression;
using System.Text.Json;

namespace VSDirector.Data;

/// <summary>Indexed compressed payload pages with a shared bounded cache.
/// Only metadata is loaded eagerly; reads hold no persistent file handles.</summary>
public sealed partial class DirectorReplayPages
{
    public const string Suffix = ".pages";
    public const string PrimaryExtension = ".vsdreplay";
    private const uint PrimaryMagic = 0x52445356;
    private const int PrimaryVersion = 3;
    private const int PrimaryPrefixBytes = 32;
    internal static bool IsPrimary(string path) => path.EndsWith(PrimaryExtension, StringComparison.OrdinalIgnoreCase);
    private const int PageSize = 256;
    private const int StatePageSize = ReplayCheckpointPage.MaxCount;
    // Native entity snapshots can contain large mod-defined watched attributes.
    // Bound the ordinary page working set without splitting an individual state.
    private const int StatePagePayloadLimit = ReplayCheckpointPage.PayloadLimit;
    private const uint Magic = 0x50445356;
    private const long DefaultCacheBytes = 16 * 1024 * 1024;
    internal long CacheLimit { get; private set; } = DefaultCacheBytes;

    // A playback frame visits many tracks in sequence. If even one sweep exceeds
    // the LRU budget, every frame can evict the next track before sampling it.
    // Allow room for the current and adjacent pages, plus shared world/event data.
    // This changes the eviction threshold only. Opening a replay reads no payloads.
    internal void ConfigurePlaybackCache()
    {
        const long maximum = 224L * 1024 * 1024;
        long ceiling = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 32, DefaultCacheBytes, maximum);
        var sizes = new Dictionary<(int Track, string Stream), (long First, long Second, long Third)>();
        long budget = DefaultCacheBytes;
        foreach (Page entry in header.Entries.Values)
        {
            if (entry.StreamType is not ("actor-details" or "actor-position" or "actor-checkpoints")) continue;
            long bytes = CacheCost(entry);
            if (bytes > ceiling) continue;
            var key = (entry.TrackId, entry.StreamType);
            var pair = sizes.GetValueOrDefault(key);
            // Keep the preceding pose page too, so short backwards seeks can reuse it.
            bool poses = entry.StreamType is "actor-details" or "actor-position";
            long displaced = poses ? pair.Third : pair.Second;
            if (bytes <= displaced) continue;
            budget += bytes - displaced;
            if (budget >= ceiling) break;
            sizes[key] = bytes >= pair.First ? (bytes, pair.First, pair.Second)
                : bytes >= pair.Second ? (pair.First, bytes, pair.Second)
                : (pair.First, pair.Second, bytes);
        }
        lock (gate)
        {
            CacheLimit = Math.Min(budget, ceiling);
            playbackCache = true;
        }
    }

    private static long CacheCost(Page entry)
        => entry.DecodedBytes > long.MaxValue / 3 ? long.MaxValue : Math.Max(1, entry.DecodedBytes * 3);
    private readonly string path;
    private readonly Header header;
    private readonly Dictionary<string, (object Value, long Bytes, LinkedListNode<string> Node)> cache = new();
    private readonly LinkedList<string> lru = new();
    private readonly object gate = new();
    public long ResidentBytes { get; private set; }
    public long PagesRead { get; private set; }
    /// <summary>Compressed replay payload bytes read by page decoders. OS cache hits are included.</summary>
    public long CompressedBytesRead { get; private set; }
    private long payloadFileOpens;
    public long PayloadFileOpens => Interlocked.Read(ref payloadFileOpens);
    public long CacheHits { get; private set; }
    public bool PrefetchEnabled { get; set; } = true;
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
    internal int ContainerVersion => header.ContainerVersion;
    private const int MaxPageBytes = 256 * 1024 * 1024;
    private const int RetainedPageBufferLimit = 2 * 1024 * 1024;
    private const int MaxPreambleBytes = 64 * 1024;

    [Flags]
    private enum Feature : ulong
    {
        PositionColumns = 1, BinaryCheckpoints = 2, ChunkEntities = 4,
        ActorEvents = 8, Weather = 16, PageChecksums = 32
    }

    private sealed record Preamble(int EncodingVersion, string GameVersion, int NativeVersion, double SampleRate,
        ReplayCaptureSettings? Quality, string SourceClock, ulong Capabilities);

    // The header embeds the replay document, and a reader trusts it without normalizing.
    // 4: written with replay schema 23. Readers expecting 3 ignore the cache and load the
    // native replay, which they reject, instead of opening tracks they would drop on save.
    internal const int CurrentVersion = 4;

    public sealed class Header
    {
        public int Version { get; set; } = CurrentVersion;
        public long SourceBytes { get; set; }
        public long SourceTicks { get; set; }
        public string CompanionStamp { get; set; } = "";
        public DirectorReplayDocument Document { get; set; } = new();
        public Dictionary<string, int> Counts { get; set; } = new();
        public Dictionary<string, int> PageSizes { get; set; } = new();
        public Dictionary<string, List<int>> SegmentStarts { get; set; } = new();
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid Generation { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        internal int ContainerVersion { get; set; } = 1;
        public Dictionary<string, Page> Entries { get; set; } = new();
        public List<BlockIndex> Blocks { get; set; } = new();
        public List<int[]> BlockEntityGroups { get; set; } = new();
        public int FooterVersion { get; set; } = 1;
        public ulong Capabilities { get; set; }
        public Dictionary<string, int> StreamVersions { get; set; } = new();
        public Dictionary<string, int> ActorIndex { get; set; } = new();
        public List<ChunkIndex> Chunks { get; set; } = new();
    }
    public sealed record ChunkIndex(int X, int Y, int Z, int Dimension, int Terrain, int[] EntityPages);
    public sealed class Page
    {
        public double[]? Times { get; set; }
        // Integer in-world-relative 100 ns ticks. Times preserves the exact
        // legacy double used by interpolation and editable documents.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long[]? TimeTicks { get; set; }
        public long Offset { get; set; }
        public int Bytes { get; set; }
        public long DecodedBytes { get; set; }
        public string StreamType { get; set; } = string.Empty;
        public int TrackId { get; set; } = -1;
        public double StartSeconds { get; set; }
        public double EndSeconds { get; set; }
        public string Codec { get; set; } = string.Empty;
        public long UncompressedBytes { get; set; }
        public uint Checksum { get; set; }
        public bool HasChecksum { get; set; }
    }
    public sealed class BlockIndex
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public int Dimension { get; set; }
        public int[] Indices { get; set; } = [];
    }
    private DirectorReplayPages(string path, Header header) { this.path = path; this.header = header; }
    public IReadOnlyList<BlockIndex> BlockPositions => header.Blocks;
    // Export uses its own cache so sequential PCM reads cannot evict the
    // current playback's actor working set.
    public DirectorReplayList<DirectorReplayVoiceFrame> OpenVoiceView()
        => new DirectorReplayPages(path, header).List<DirectorReplayVoiceFrame>("voice");

    public static DirectorReplayDocument? TryOpen(string sourcePath)
    {
        bool primary = IsPrimary(sourcePath);
        string path = primary ? sourcePath : sourcePath + Suffix;
        if (!primary && !File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        using var binary = new BinaryReader(file);
        uint magic = binary.ReadUInt32();
        if (primary && magic != PrimaryMagic) throw new InvalidDataException("Invalid indexed replay signature.");
        if (!primary && magic != Magic) return null;
        long offset = binary.ReadInt64();
        Guid generation = Guid.Empty;
        int containerVersion = 1;
        if (primary)
        {
            containerVersion = binary.ReadInt32();
            if (containerVersion is < 1 or > PrimaryVersion) throw new NotSupportedException($"Unsupported replay container version {containerVersion}.");
            generation = new Guid(binary.ReadBytes(16));
            if (generation == Guid.Empty) throw new InvalidDataException("Missing replay generation.");
        }
        int prefix = primary ? PrimaryPrefixBytes : 12;
        Preamble? preamble = null;
        if (containerVersion >= 3)
        {
            int length = binary.ReadInt32();
            if (length is < 1 or > MaxPreambleBytes || length > offset - file.Position)
                throw new InvalidDataException("Invalid replay metadata length.");
            preamble = JsonSerializer.Deserialize<Preamble>(binary.ReadBytes(length), Options)
                ?? throw new InvalidDataException("Missing replay encoding metadata.");
            if (preamble.EncodingVersion != 1) throw new NotSupportedException("Unsupported replay encoding.");
            prefix += sizeof(int) + length;
        }
        if (offset < prefix || offset >= file.Length) throw new InvalidDataException("Invalid replay page header offset.");
        file.Position = offset;
        using Stream stream = primary ? new BrotliStream(file, CompressionMode.Decompress, true)
            : new GZipStream(file, CompressionMode.Decompress, true);
        Header h = JsonSerializer.Deserialize<Header>(stream, Options) ?? throw new InvalidDataException("Empty replay page header.");
        h.ContainerVersion = containerVersion;
        var source = new FileInfo(sourcePath);
        if (primary)
        {
            if (h.Document.SchemaVersion is < 23 or > DirectorReplayDocument.CurrentSchemaVersion
                || h.Document.NativePayloadVersion is < 0 or > DirectorReplayDocument.CurrentNativePayloadVersion)
                throw new NotSupportedException($"Unsupported indexed replay schema {h.Document.SchemaVersion} or native payload version {h.Document.NativePayloadVersion}.");
            h.Generation = generation;
            if (preamble is not null)
            {
                if (h.FooterVersion != 3 || h.Capabilities != preamble.Capabilities
                    || h.Document.RecordedGameVersion != preamble.GameVersion
                    || h.Document.SampleRate != preamble.SampleRate || h.Document.NativePayloadVersion != preamble.NativeVersion)
                    throw new InvalidDataException("Replay directory differs from its header.");
                h.Document.CaptureSettings = preamble.Quality;
                ValidateDirectory(h);
            }
            foreach (Page entry in h.Entries.Values)
                if (entry.Offset < prefix || entry.Bytes <= 0 || entry.Offset > offset - entry.Bytes || entry.DecodedBytes < 0)
                    throw new InvalidDataException("Invalid indexed replay payload bounds.");
        }
        else if (h.Version != CurrentVersion
            || h.Document.SchemaVersion > DirectorReplayDocument.CurrentSchemaVersion
            || h.SourceBytes != source.Length || h.SourceTicks != source.LastWriteTimeUtc.Ticks) return null;
        if (!primary && h.CompanionStamp.Length > 0 && h.Document.ServerReplay is { } link)
        {
            string? manifest = DirectorServerReplayCompanion.FindManifest(Path.GetDirectoryName(Path.GetFullPath(sourcePath))!, link);
            if (manifest is not null && Stamp(manifest) != h.CompanionStamp) return null;
        }
        var pages = new DirectorReplayPages(path, h);
        var document = h.Document;
        document.Pages = pages;
        document.UseV3Pages = primary && containerVersion >= 3;
        document.BlockEvents = pages.List<DirectorReplayBlockEvent>("blocks");
        document.ParticleEvents = pages.List<DirectorReplayParticleEvent>("particles");
        document.SoundEvents = pages.List<DirectorReplaySoundEvent>("sounds");
        document.VoiceFrames = pages.List<DirectorReplayVoiceFrame>("voice");
        document.ClockSamples = pages.List<DirectorReplayClockSample>("clock");
        if (containerVersion >= 3)
        {
            document.ActorEvents = pages.List<ReplayActorEvent>("actor-events");
            document.WeatherEvents = pages.List<ReplayWeatherEvent>("weather-events");
        }
        for (int i = 0; i < document.Actors.Count; i++)
        {
            int actorIndex = i;
            document.Actors[i].InitialStateReader = () => pages.Read<byte[]>($"actor/{actorIndex}/initial", 0);
            document.Actors[i].Samples = pages.List<DirectorReplayActorSample>($"actor/{i}/samples");
            document.Actors[i].States = pages.List<DirectorReplayActorState>($"actor/{i}/states");
            if (containerVersion >= 3)
            {
                document.Actors[i].Positions = pages.List<DirectorReplayActorPosition>($"actor/{i}/positions");
                document.Actors[i].PositionTimeAt = document.Actors[i].Samples.IndexedTime;
            }
        }
        if (containerVersion >= 3 && h.BlockEntityGroups.Count > 0)
        {
            var pageByEntity = new int[document.WorldSnapshot.BlockEntities.Count];
            var localByEntity = new int[document.WorldSnapshot.BlockEntities.Count];
            Array.Fill(pageByEntity, -1);
            for (int page = 0; page < h.BlockEntityGroups.Count; page++)
            {
                int[] indices = h.BlockEntityGroups[page];
                for (int local = 0; local < indices.Length; local++)
                {
                    int entity = indices[local];
                    if ((uint)entity >= (uint)pageByEntity.Length || pageByEntity[entity] >= 0)
                        throw new InvalidDataException("Invalid block-entity page index.");
                    pageByEntity[entity] = page;
                    localByEntity[entity] = local;
                }
            }
            for (int page = 0; page < h.BlockEntityGroups.Count; page++)
                if (!h.Entries.ContainsKey($"worldbe/{page}")) throw new InvalidDataException("Missing block entity page.");
            for (int i = 0; i < document.WorldSnapshot.BlockEntities.Count; i++)
            {
                if (pageByEntity[i] < 0) throw new InvalidDataException("Incomplete block-entity page index.");
                int page = pageByEntity[i], local = localByEntity[i];
                document.WorldSnapshot.BlockEntities[i].DataReader = () => pages.ReadBlockEntity(page, local);
            }
        }
        else for (int i = 0; i < document.WorldSnapshot.BlockEntities.Count; i++)
        {
            int entityIndex = i;
            document.WorldSnapshot.BlockEntities[i].DataReader = () => pages.Read<byte[]>($"blockentity/{entityIndex}", 0);
        }
        for (int i = 0; i < document.WorldSnapshot.Chunks.Count; i++)
        {
            document.WorldSnapshot.Chunks[i].SolidRuns = pages.List<DirectorReplayBlockRun>($"chunk/{i}/solid");
            document.WorldSnapshot.Chunks[i].FluidRuns = pages.List<DirectorReplayBlockRun>($"chunk/{i}/fluid");
        }
        return document;
    }

    private DirectorReplayList<T> List<T>(string key)
    {
        int size = header.PageSizes.GetValueOrDefault(key, PageSize);
        int count = header.Counts.GetValueOrDefault(key);
        if (count < 0 || size <= 0) throw new InvalidDataException("Invalid replay list size.");
        if (count == 0) return new(count, _ => throw new ArgumentOutOfRangeException());
        if (!header.Entries.TryGetValue(key + "/0", out Page? first))
            throw new InvalidDataException("Replay page is missing: " + key);
        if (first.Times is null) return new(count, index => Read<T>(key, index));
        header.SegmentStarts.TryGetValue(key, out var starts);
        int PageOf(int index)
        {
            if (starts is null) return index / size;
            int low = 0, high = starts.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (starts[middle] <= index) low = middle + 1;
                else high = middle;
            }
            return low - 1;
        }
        // Timestamp arrays are small compared with poses/PCM/state payloads.
        // Searching and visibility queries must never decompress distant pages.
        var names = new string[starts?.Count ?? (count - 1) / size + 1];
        double[][] times = new double[names.Length][];
        int length = 0;
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = key + "/" + i;
            if (!header.Entries.TryGetValue(names[i], out var page) || page.Times is not { Length: > 0 } stamps
                || (starts is null ? i * size : starts[i]) != length || stamps.Length > size)
                throw new InvalidDataException("Invalid replay segment index.");
            times[i] = stamps;
            length = checked(length + stamps.Length);
        }
        if (length != count) throw new InvalidDataException("Incomplete replay segment index.");
        int Local(int index, int page) => index - (starts is null ? page * size : starts[page]);
        double TimeAt(int index)
        {
            if (index == 0) return times[0][0];
            int page = PageOf(index);
            return times[page][Local(index, page)];
        }
        int Search(double time, bool inclusive)
        {
            // Locate the first page whose final timestamp can contain the
            // requested bound. This avoids a global search that repeatedly
            // maps midpoint indices back to page numbers.
            int pageLow = 0, pageHigh = times.Length;
            while (pageLow < pageHigh)
            {
                int page = pageLow + (pageHigh - pageLow) / 2;
                double pageLast = times[page][^1];
                if (inclusive ? pageLast <= time : pageLast < time) pageLow = page + 1;
                else pageHigh = page;
            }
            if (pageLow == times.Length) return count;

            int candidatePage = pageLow;
            double[] pageTimes = times[candidatePage];
            int low = 0, high = pageTimes.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                double at = pageTimes[middle];
                if (inclusive ? at <= time : at < time) low = middle + 1;
                else high = middle;
            }
            return (starts is null ? candidatePage * size : starts[candidatePage]) + low;
        }
        return new(count, index =>
        {
            int page = PageOf(index);
            int local = Local(index, page);
            T[] values = GetPage<T>(names[page]);
            if (PrefetchEnabled && local >= times[page].Length / 2 && page + 1 < names.Length)
            {
                if (playbackCache && typeof(T) == typeof(DirectorReplayActorSample))
                    PrefetchPose(names[page + 1]);
                else if (!playbackCache || advancing || typeof(T) != typeof(DirectorReplayActorPosition))
                    Prefetch<T>(names[page + 1]);
            }
            return values[local];
        }, Search, TimeAt);
    }

    private byte[] ReadBlockEntity(int page, int local)
    {
        byte[][] values = GetPage<byte[]>($"worldbe/{page}");
        if ((uint)local >= (uint)values.Length) throw new InvalidDataException("Invalid block-entity payload offset.");
        return values[local];
    }

    private static string Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Length + ":" + file.LastWriteTimeUtc.Ticks;
    }

    private readonly HashSet<string> prefetching = new();
    private readonly Queue<string> poseQueue = new();
    private readonly HashSet<string> pendingPoses = new();
    private int poseWorkers;
    private bool playbackCache;
    private bool advancing;

    internal void SetPlaybackAdvancing(bool value)
    {
        if (advancing == value) return;
        lock (gate)
        {
            advancing = value;
            if (!value)
                while (poseQueue.TryDequeue(out var name)) pendingPoses.Remove(name);
        }
    }

    // Hundreds of tracks can cross a segment boundary on the same frame.
    // Drain their look-ahead on two workers, sharing a handle within each batch.
    private void PrefetchPose(string name)
    {
        lock (gate)
        {
            if (!advancing || pendingPoses.Count >= 512 || cache.ContainsKey(name)
                || CacheCost(header.Entries[name]) > CacheLimit || !pendingPoses.Add(name)) return;
            poseQueue.Enqueue(name);
            if (poseWorkers >= 2) return;
            poseWorkers++;
        }
        _ = Task.Run(DrainPoseQueue);
    }

    private void DrainPoseQueue()
    {
        using var batch = new ReadBatch(this);
        while (true)
        {
            string? name;
            lock (gate)
            {
                if (!poseQueue.TryDequeue(out name))
                {
                    poseWorkers--;
                    return;
                }
            }
            try { _ = GetPage<DirectorReplayActorSample>(name); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException or NotSupportedException)
            {
                // A foreground read will surface the error if this page is needed.
            }
            finally { lock (gate) pendingPoses.Remove(name); }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<object>> loading = new();

    // The lazy lists can be traversed by a frame, an export and background
    // prefetch at the same time. Never share a stream cursor across threads.
    [ThreadStatic] private static (DirectorReplayPages? Owner, FileStream? File) currentReader;

    /// <summary>One synchronous traversal. Open lazily on the first cache miss
    /// and release the generation-checked handle before leaving the frame.</summary>
    public readonly ref struct ReadBatch
    {
        private readonly (DirectorReplayPages? Owner, FileStream? File) previous;
        private readonly bool ownsReader;

        public ReadBatch(DirectorReplayPages? pages)
        {
            if (pages is null || ReferenceEquals(currentReader.Owner, pages)) return;
            previous = currentReader;
            currentReader = (pages, null);
            ownsReader = true;
        }

        public void Dispose()
        {
            if (!ownsReader) return;
            FileStream? file = currentReader.File;
            currentReader = previous;
            file?.Dispose();
        }
    }

    private FileStream OpenPageFile()
    {
        // Each compressed page is read in one operation. Avoid allocating a
        // second 4 KiB read-ahead buffer for small, non-contiguous payloads.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.RandomAccess);
        Interlocked.Increment(ref payloadFileOpens);
        try
        {
            if (header.Generation != Guid.Empty)
            {
                file.Position = 16;
                Span<byte> generation = stackalloc byte[16];
                file.ReadExactly(generation);
                if (new Guid(generation) != header.Generation) throw new IOException("Replay was replaced during playback.");
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private T Read<T>(string key, int index)
    {
        int size = header.PageSizes.GetValueOrDefault(key, PageSize);
        return ReadPageItem<T>(key, index / size, index % size, size);
    }

    private T ReadPageItem<T>(string key, int page, int local, int size)
    {
        T[] values = GetPage<T>(key + "/" + page);
        if (PrefetchEnabled && local >= size / 2) Prefetch<T>(key + "/" + (page + 1));
        return values[local];
    }

    private void Prefetch<T>(string entryName)
    {
        lock (gate)
        {
            if (prefetching.Count >= 4 || cache.ContainsKey(entryName) || prefetching.Contains(entryName)
                || !header.Entries.TryGetValue(entryName, out var entry) || CacheCost(entry) > CacheLimit) return;
            prefetching.Add(entryName);
        }
        QueuePrefetch<T>(entryName);
    }

    // Keep the task closure off the cache-hit path.
    private void QueuePrefetch<T>(string entryName)
    {
        _ = Task.Run(() =>
        {
            try { _ = GetPage<T>(entryName); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { /* A foreground read reports the failure if this page is needed. */ }
            finally { lock (gate) prefetching.Remove(entryName); }
        });
    }

    private T[] GetPage<T>(string entryName)
    {
        lock (gate)
        {
            if (cache.TryGetValue(entryName, out var found))
            {
                CacheHits++; lru.Remove(found.Node); lru.AddFirst(found.Node);
                return (T[])found.Value;
            }
        }
        // Never hold the shared LRU lock during I/O/decompression. Background
        // PCM export and prefetch cannot block cached actor reads.
        var pending = loading.GetOrAdd(entryName, static (name, owner) =>
            new Lazy<object>(() => owner.DecodePage<T>(name), LazyThreadSafetyMode.ExecutionAndPublication), this);
        try { return (T[])pending.Value; }
        finally { loading.TryRemove(new KeyValuePair<string, Lazy<object>>(entryName, pending)); }
    }

    private object DecodePage<T>(string entryName)
    {
        // A worker may have finished between the lookup and Lazy registration.
        lock (gate)
            if (cache.TryGetValue(entryName, out var found)) return found.Value;
        if (!header.Entries.TryGetValue(entryName, out var entry)) throw new InvalidDataException("Replay page missing: " + entryName);
        using var standalone = ReferenceEquals(currentReader.Owner, this) ? null : OpenPageFile();
        FileStream file = standalone ?? (currentReader.File ??= OpenPageFile());
        if (entry.Offset < 12 || entry.Bytes < 0 || entry.Offset > file.Length - entry.Bytes) throw new InvalidDataException("Invalid replay page offset.");
        file.Position = entry.Offset;
        byte[] compressed = entry.Bytes <= RetainedPageBufferLimit
            ? ArrayPool<byte>.Shared.Rent(entry.Bytes) : GC.AllocateUninitializedArray<byte>(entry.Bytes);
        byte[]? rentedRaw = null;
        T[] values;
        try
        {
            file.ReadExactly(compressed.AsSpan(0, entry.Bytes));
            if (header.ContainerVersion >= 3)
            {
                if (entry.Codec != entry.StreamType + "-brotli-v1" || header.StreamVersions.GetValueOrDefault(entry.StreamType) != 1)
                    throw new NotSupportedException("Unsupported replay page codec: " + entry.Codec);
                if (entry.UncompressedBytes is < 0 or > MaxPageBytes)
                    throw new InvalidDataException("Invalid replay page uncompressed length.");
                int length = (int)entry.UncompressedBytes;
                byte[] payload = length <= RetainedPageBufferLimit
                    ? rentedRaw = ArrayPool<byte>.Shared.Rent(length)
                    : GC.AllocateUninitializedArray<byte>(length);
                Span<byte> decoded = payload.AsSpan(0, length);
                BrotliDecoder decoder = default;
                try
                {
                    var status = decoder.Decompress(compressed.AsSpan(0, entry.Bytes), decoded,
                        out int consumed, out int written);
                    if (status != OperationStatus.Done || consumed != entry.Bytes || written != length)
                        throw new InvalidDataException("Replay page compression or length differs.");
                }
                finally { decoder.Dispose(); }
                if (!entry.HasChecksum || Crc32(decoded) != entry.Checksum)
                    throw new InvalidDataException("Replay page checksum differs.");
                values = ReadV3Payload<T>(entryName, entry, payload, length);
                if (entry.Times is { } times && values.Length != times.Length)
                    throw new InvalidDataException("Page item count differs from its time index.");
            }
            else
            {
                using var memory = new MemoryStream(compressed, 0, entry.Bytes, writable: false);
                using Stream stream = header.Generation != Guid.Empty ? new BrotliStream(memory, CompressionMode.Decompress)
                    : new GZipStream(memory, CompressionMode.Decompress);
                values = header.Generation != Guid.Empty && typeof(T) == typeof(DirectorReplayActorSample)
                    ? (T[])(object)(header.ContainerVersion >= 2
                        ? DirectorReplaySampleCodec.ReadCompact(stream, entry.Times!)
                        : DirectorReplaySampleCodec.Read(stream, entry.Times!))
                    : JsonSerializer.Deserialize<T[]>(stream, Options) ?? throw new InvalidDataException("Empty replay page.");
            }
        }
        finally
        {
            if (rentedRaw is not null) ArrayPool<byte>.Shared.Return(rentedRaw);
            if (entry.Bytes <= RetainedPageBufferLimit) ArrayPool<byte>.Shared.Return(compressed);
        }
        lock (gate)
        {
            PagesRead++;
            CompressedBytesRead += entry.Bytes;
            if (cache.TryGetValue(entryName, out var existing)) return existing.Value;
            long bytes = CacheCost(entry);
            if (bytes > CacheLimit) return values;
            while (ResidentBytes + bytes > CacheLimit && lru.Last is { } last)
            {
                ResidentBytes -= cache[last.Value].Bytes;
                cache.Remove(last.Value); lru.RemoveLast();
            }
            var node = lru.AddFirst(entryName);
            cache.Add(entryName, (values, bytes, node));
            ResidentBytes += bytes;
        }
        return values;
    }

    // Decoders own their results. Never expose unused pool capacity or retain
    // the compressed/decompressed input in the page cache.
    private T[] ReadV3Payload<T>(string entryName, Page entry, byte[] payload, int length)
    {
        if (typeof(T) == typeof(DirectorReplayActorPosition))
            return (T[])(object)ReplayPositionColumns.Read(payload.AsSpan(0, length), entry.Times!.Length);
        if (entry.StreamType.EndsWith("-json", StringComparison.Ordinal))
            return JsonSerializer.Deserialize<T[]>(payload.AsSpan(0, length), Options)
                ?? throw new InvalidDataException("Empty replay page.");

        using var raw = new MemoryStream(payload, 0, length, writable: false);
        if (typeof(T) == typeof(DirectorReplayActorState) && entry.StreamType == "actor-checkpoints")
            return (T[])(object)ReplayCheckpointPage.ReadStates(raw, entry.Times!);
        if (typeof(T) == typeof(byte[]) && entry.StreamType == "actor-initial-state")
            return (T[])(object)ReplayCheckpointPage.ReadInitial(raw, 1);
        if (typeof(T) == typeof(byte[]) && entry.StreamType == "world-block-entities")
        {
            if (!entryName.StartsWith("worldbe/", StringComparison.Ordinal)
                || !int.TryParse(entryName.AsSpan(8), out int group)
                || (uint)group >= (uint)header.BlockEntityGroups.Count)
                throw new InvalidDataException("Unknown block entity page.");
            return (T[])(object)ReplayWorldPages.Read(raw, header.BlockEntityGroups[group].Length);
        }
        if (typeof(T) == typeof(DirectorReplayActorSample) && entry.StreamType == "actor-details")
        {
            var details = ReplayDetailPage.Read(raw, entry.Times!);
            string positionKey = entryName.Replace("/samples/", "/positions/", StringComparison.Ordinal);
            DirectorReplayActorPosition[] positions = GetPage<DirectorReplayActorPosition>(positionKey);
            if (positions.Length != details.Length) throw new InvalidDataException("Replay position page count differs.");
            for (int i = 0; i < details.Length; i++)
            {
                details[i].X = positions[i].X; details[i].Y = positions[i].Y;
                details[i].Z = positions[i].Z; details[i].Dimension = positions[i].Dimension;
            }
            return (T[])(object)details;
        }
        return JsonSerializer.Deserialize<T[]>(raw, Options) ?? throw new InvalidDataException("Empty replay page.");
    }

    public static void Write(string sourcePath, DirectorReplayDocument document, string companionStamp = "", CancellationToken token = default,
        CompressionLevel compression = CompressionLevel.Fastest, bool overwrite = true)
    {
        bool primary = IsPrimary(sourcePath);
        string path = primary ? sourcePath : sourcePath + Suffix, temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var source = new FileInfo(sourcePath);
        int primaryVersion = primary ? document.UseV3Pages ? 3 : 2 : 1;
        Header h = primary ? new() : new() { SourceBytes = source.Length, SourceTicks = source.LastWriteTimeUtc.Ticks, CompanionStamp = companionStamp };
        h.ContainerVersion = primaryVersion;
        h.FooterVersion = primaryVersion >= 3 ? 3 : 1;
        bool v3 = primaryVersion >= 3;
        if (v3)
        {
            h.Capabilities = (ulong)(Feature.PositionColumns | Feature.BinaryCheckpoints | Feature.ChunkEntities
                | Feature.ActorEvents | Feature.PageChecksums);
            if (document.WeatherEvents.Count > 0) h.Capabilities |= (ulong)Feature.Weather;
        }
        if (document.ServerReplay is { Materialized: true } link)
        {
            string? manifest = DirectorServerReplayCompanion.FindManifest(Path.GetDirectoryName(Path.GetFullPath(sourcePath))!, link);
            if (manifest is not null) h.CompanionStamp = Stamp(manifest);
        }
        // Build metadata without cloning any payload lists.
        h.Document = new DirectorReplayDocument
        {
            SchemaVersion = document.SchemaVersion, Id = document.Id, Name = document.Name, WorldId = document.WorldId,
            RecordedGameVersion = document.RecordedGameVersion, NativePayloadVersion = document.NativePayloadVersion,
            CreatedUtc = document.CreatedUtc, SampleRate = document.SampleRate, DurationSeconds = document.DurationSeconds,
            CaptureScope = document.CaptureScope, ServerRecording = document.ServerRecording, ServerReplay = document.ServerReplay,
            SessionMerge = document.SessionMerge, IncludesWorldSnapshot = document.IncludesWorldSnapshot,
            ParticleCaptureVersion = document.ParticleCaptureVersion, Markers = document.Markers, SpeedKeyframes = document.SpeedKeyframes,
            ViewportTimeline = document.ViewportTimeline, IncludedPreloadColumns = document.IncludedPreloadColumns, ExcludedPreloadColumns = document.ExcludedPreloadColumns,
            WorldSnapshot = new() { FollowCaptureArea = document.WorldSnapshot.FollowCaptureArea,
                Dimension = document.WorldSnapshot.Dimension, MapSizeY = document.WorldSnapshot.MapSizeY,
                CenterChunkX = document.WorldSnapshot.CenterChunkX, CenterChunkZ = document.WorldSnapshot.CenterChunkZ,
                RadiusChunks = document.WorldSnapshot.RadiusChunks }
        };
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using var sourceReads = new ReadBatch(document.Pages);
                using var binary = new BinaryWriter(file, System.Text.Encoding.UTF8, true);
                using var pageBuffer = new MemoryStream();
                using var compactBuffer = new MemoryStream();
                using var itemBuffer = new MemoryStream();
                binary.Write(primary ? PrimaryMagic : Magic); binary.Write(0L);
                if (primary) { binary.Write(primaryVersion); binary.Write(Guid.NewGuid().ToByteArray()); }
                if (v3)
                {
                    byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new Preamble(1, document.RecordedGameVersion,
                        document.NativePayloadVersion, document.SampleRate, document.CaptureSettings,
                        document.CaptureSettings?.SourceClock ?? "legacy-relative-seconds", h.Capabilities), Options);
                    if (metadata.Length > MaxPreambleBytes) throw new InvalidDataException("Replay metadata is too large.");
                    binary.Write(metadata.Length);
                    binary.Write(metadata);
                }
                int equipmentSlots = 0, backpackSlots = 0;
                var actorEvents = v3 ? new ReplayRecordingSession.ActorEventBuilder(token) : null;
                void WriteV3Page(string key, string streamType, int trackId, double[]? times, long decodedBytes, MemoryStream raw)
                {
                    token.ThrowIfCancellationRequested();
                    if (raw.Length > MaxPageBytes) throw new InvalidDataException("Replay page exceeds the size limit.");
                    h.StreamVersions.TryAdd(streamType, 1);
                    long offset = file.Position;
                    uint checksum = Crc32(raw.GetBuffer().AsSpan(0, checked((int)raw.Length)));
                    using (var output = new BrotliStream(file, compression, leaveOpen: true))
                        output.Write(raw.GetBuffer().AsSpan(0, checked((int)raw.Length)));
                    h.Entries[key] = new Page
                    {
                        Offset = offset,
                        Bytes = checked((int)(file.Position - offset)),
                        DecodedBytes = Math.Max(1, decodedBytes),
                        Times = streamType == "actor-position" ? null : times,
                        TimeTicks = times?.Select(ToTimeTicks).ToArray(),
                        StreamType = streamType,
                        TrackId = trackId,
                        StartSeconds = times is { Length: > 0 } ? times[0] : 0,
                        EndSeconds = times is { Length: > 0 } ? times[^1] : 0,
                        Codec = streamType + "-brotli-v1",
                        UncompressedBytes = raw.Length,
                        Checksum = checksum,
                        HasChecksum = true
                    };
                    ResetPageBuffer(raw);
                }
                void WriteList<T>(string key, IReadOnlyList<T> items)
                {
                    h.Counts[key] = items.Count;
                    bool delta = primary && typeof(T) == typeof(DirectorReplayActorSample);
                    bool splitPositions = v3 && typeof(T) == typeof(DirectorReplayActorSample);
                    bool stateSegments = primary && typeof(T) == typeof(DirectorReplayActorState);
                    int size = delta ? 64 : typeof(T) == typeof(DirectorReplayActorSample) ? 16
                        : stateSegments ? StatePageSize : typeof(T) == typeof(DirectorReplayActorState) ? 8
                        : typeof(T) == typeof(DirectorReplayVoiceFrame) ? 16 : PageSize;
                    h.PageSizes[key] = size;
                    if (delta || stateSegments) h.SegmentStarts[key] = new();
                    if (splitPositions)
                    {
                        string positionKey = key.Replace("/samples", "/positions", StringComparison.Ordinal);
                        h.Counts[positionKey] = items.Count;
                        h.PageSizes[positionKey] = size;
                        h.SegmentStarts[positionKey] = new();
                    }
                    // A timed or size-limited segment can end one row before
                    // the item just read. Carry it into the next page instead
                    // of fetching the same payload again from a lazy source.
                    T pending = default!;
                    bool hasPending = false;
                    for (int i = 0, segment = 0; i < items.Count; segment++)
                    {
                        token.ThrowIfCancellationRequested();
                        int length = Math.Min(size, items.Count - i);
                        var page = new T[length];
                        if (delta || stateSegments)
                        {
                            h.SegmentStarts[key].Add(i);
                            double end = 0d;
                            long bytes = 0;
                            for (int j = 0; j < length; j++)
                            {
                                T item = hasPending ? pending : items[i + j];
                                hasPending = false;
                                bool full;
                                if (delta)
                                {
                                    double time = ((DirectorReplayActorSample)(object)item!).TimeSeconds;
                                    if (j == 0) end = time + 4d;
                                    full = j > 0 && time >= end;
                                }
                                else
                                {
                                    bytes += ((DirectorReplayActorState)(object)item!).Data?.Length ?? 0;
                                    full = j > 0 && bytes > StatePagePayloadLimit;
                                }
                                if (full)
                                {
                                    pending = item;
                                    hasPending = true;
                                    length = j;
                                    Array.Resize(ref page, length);
                                    break;
                                }
                                page[j] = item;
                            }
                        }
                        else for (int j = 0; j < page.Length; j++) page[j] = items[i + j];
                        if (page is DirectorReplayActorSample[] poses)
                            foreach (var pose in poses)
                            {
                                actorEvents?.Observe(pose);
                                equipmentSlots = Math.Max(equipmentSlots, pose.EquipmentItems.Count);
                                backpackSlots = Math.Max(backpackSlots, pose.BackpackItems.Count);
                            }
                        if (splitPositions && page is DirectorReplayActorSample[] splitPoses)
                        {
                            double[] times = splitPoses.Select(static pose => pose.TimeSeconds).ToArray();
                            long detailBytes = ReplayDetailPage.Write(pageBuffer, splitPoses, compactBuffer, itemBuffer);
                            WriteV3Page(key + "/" + segment, "actor-details", ActorIndex(key), times, detailBytes, pageBuffer);
                            // ReplayDetailPage resets scratch on entry. Only
                            // release outliers between pages.
                            if (compactBuffer.Capacity > RetainedPageBufferLimit) ResetPageBuffer(compactBuffer);
                            if (itemBuffer.Capacity > RetainedPageBufferLimit) ResetPageBuffer(itemBuffer);
                            ReplayPositionColumns.Write(pageBuffer, splitPoses);
                            string positionKey = key.Replace("/samples", "/positions", StringComparison.Ordinal);
                            h.SegmentStarts[positionKey].Add(i);
                            WriteV3Page(positionKey + "/" + segment, "actor-position", ActorIndex(key),
                                times, checked((long)splitPoses.Length * 32), pageBuffer);
                            i += length;
                            continue;
                        }
                        if (v3)
                        {
                            MemoryStream raw = pageBuffer;
                            long expanded;
                            if (page is DirectorReplayActorState[] states)
                                expanded = ReplayCheckpointPage.Write(raw, states);
                            else if (page is byte[][] initial)
                                expanded = ReplayCheckpointPage.Write(raw, initial);
                            else
                            {
                                JsonSerializer.Serialize(raw, page, Options);
                                expanded = raw.Length;
                            }
                            double[]? times = Timestamp(page[0]) is null
                                ? null
                                : page.Select(item => Timestamp(item)!.Value).ToArray();
                            WriteV3Page(key + "/" + segment, StreamType(key), ActorIndex(key), times,
                                expanded, raw);
                            i += length;
                            continue;
                        }
                        long offset = file.Position;
                        long decodedBytes;
                        using (Stream output = primary ? new BrotliStream(file, compression, true) : new GZipStream(file, compression, true))
                        {
                            if (delta)
                            {
                                using var buffer = new MemoryStream();
                                decodedBytes = DirectorReplaySampleCodec.WriteCompact(buffer, (DirectorReplayActorSample[])(object)page);
                                output.Write(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
                            }
                            else
                            {
                                byte[] data = JsonSerializer.SerializeToUtf8Bytes(page, Options);
                                output.Write(data);
                                decodedBytes = data.Length;
                            }
                        }
                        h.Entries[key + "/" + segment] = new Page { Offset = offset, Bytes = checked((int)(file.Position - offset)), DecodedBytes = decodedBytes,
                            Times = Timestamp(page[0]) is null ? null : page.Select(item => Timestamp(item)!.Value).ToArray() };
                        i += length;
                    }
                }
                WriteList("blocks", document.BlockEvents); WriteList("particles", document.ParticleEvents);
                WriteList("sounds", document.SoundEvents); WriteList("voice", document.VoiceFrames); WriteList("clock", document.ClockSamples);
                if (v3) WriteList("weather-events", document.WeatherEvents);
                h.Blocks = document.BlockEvents.Select((b, i) => (b, i)).GroupBy(x => (x.b.X, x.b.Y, x.b.Z, x.b.Dimension))
                    .Select(g => new BlockIndex { X = g.Key.X, Y = g.Key.Y, Z = g.Key.Z, Dimension = g.Key.Dimension, Indices = g.Select(x => x.i).ToArray() }).ToList();
                for (int i = 0; i < document.Actors.Count; i++)
                {
                    var actor = document.Actors[i];
                    actorEvents?.BeginTrack(i, actor);
                    if (v3) h.ActorIndex.Add(actor.ActorKey, i);
                    equipmentSlots = backpackSlots = 0;
                    WriteList<byte[]>($"actor/{i}/initial", new[] { actor.InitialState });
                    WriteList($"actor/{i}/samples", actor.Samples); WriteList($"actor/{i}/states", actor.States);
                    h.Document.Actors.Add(new() { ActorKey = actor.ActorKey, EntityId = actor.EntityId, PlayerUid = actor.PlayerUid,
                        ForceGhost = actor.ForceGhost, EntityCode = actor.EntityCode, DisplayName = actor.DisplayName,
                        EquipmentSlotCapacity = Math.Max(equipmentSlots, actor.EquipmentSlotCapacity),
                        BackpackSlotCapacity = Math.Max(backpackSlots, actor.BackpackSlotCapacity),
                        ReplayEntityId = actor.ReplayEntityId, SimulationRange = actor.SimulationRange, Lifetimes = actor.Lifetimes });
                }
                if (v3)
                {
                    WriteList("actor-events", actorEvents!.Finish());
                    for (int i = 0; i < document.WorldSnapshot.BlockEntities.Count; i++)
                    {
                        var entity = document.WorldSnapshot.BlockEntities[i];
                        h.Document.WorldSnapshot.BlockEntities.Add(new()
                        {
                            X = entity.X, Y = entity.Y, Z = entity.Z,
                            Dimension = entity.Dimension, ClassName = entity.ClassName
                        });
                    }
                    int page = 0;
                    foreach (ReplayWorldGroup group in ReplayWorldPages.Group(document.WorldSnapshot))
                    {
                        MemoryStream raw = pageBuffer;
                        ReplayWorldPages.Write(raw, document.WorldSnapshot, group.Indices);
                        WriteV3Page($"worldbe/{page}", "world-block-entities", -1, null,
                            raw.Length + (long)group.Indices.Length * IntPtr.Size, raw);
                        h.BlockEntityGroups.Add(group.Indices);
                        page++;
                    }
                }
                else for (int i = 0; i < document.WorldSnapshot.BlockEntities.Count; i++)
                {
                    var entity = document.WorldSnapshot.BlockEntities[i];
                    WriteList<byte[]>($"blockentity/{i}", new[] { entity.Data });
                    h.Document.WorldSnapshot.BlockEntities.Add(new() { X = entity.X, Y = entity.Y, Z = entity.Z, Dimension = entity.Dimension, ClassName = entity.ClassName });
                }
                for (int i = 0; i < document.WorldSnapshot.Chunks.Count; i++)
                {
                    var chunk = document.WorldSnapshot.Chunks[i];
                    WriteList($"chunk/{i}/solid", chunk.SolidRuns); WriteList($"chunk/{i}/fluid", chunk.FluidRuns);
                    h.Document.WorldSnapshot.Chunks.Add(new() { ChunkX = chunk.ChunkX, ChunkY = chunk.ChunkY, ChunkZ = chunk.ChunkZ,
                        ChunkHash = chunk.ChunkHash, ChunkVersion = chunk.ChunkVersion, CapturedAtSeconds = chunk.CapturedAtSeconds });
                }
                if (v3) h.Chunks = BuildChunkIndex(h);
                long headerOffset = file.Position;
                using (Stream output = primary ? new BrotliStream(file, compression, true) : new GZipStream(file, compression, true))
                    JsonSerializer.Serialize(output, h, Options);
                file.Position = 4; binary.Write(headerOffset); binary.Flush(); file.Flush(true);
            }
            token.ThrowIfCancellationRequested(); File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }

    private static int ActorIndex(string key)
    {
        if (!key.StartsWith("actor/", StringComparison.Ordinal)) return -1;
        int end = key.IndexOf('/', 6);
        return end > 6 && int.TryParse(key.AsSpan(6, end - 6), out int index) ? index : -1;
    }

    private static long ToTimeTicks(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0d)
            throw new InvalidDataException("Invalid replay page timestamp.");
        return checked((long)Math.Round(seconds * TimeSpan.TicksPerSecond));
    }

    private static void ResetPageBuffer(MemoryStream buffer)
    {
        buffer.SetLength(0);
        if (buffer.Capacity > RetainedPageBufferLimit) buffer.Capacity = 0;
    }

    private static string StreamType(string key)
    {
        if (key.StartsWith("actor/", StringComparison.Ordinal))
        {
            if (key.Contains("/samples", StringComparison.Ordinal)) return "actor-samples-json";
            if (key.Contains("/states", StringComparison.Ordinal)) return "actor-checkpoints";
            if (key.Contains("/initial", StringComparison.Ordinal)) return "actor-initial-state";
        }
        if (key.StartsWith("chunk/", StringComparison.Ordinal)) return "world-solid-fluid-rle";
        return key.Split('/')[0] + "-json";
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        uint[] table = new uint[256];
        for (uint value = 0; value < table.Length; value++)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
            table[value] = crc;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes) crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ value)];
        return ~crc;
    }

    private static double? Timestamp<T>(T item) => item switch
    {
        DirectorReplayActorSample sample => sample.TimeSeconds, DirectorReplayActorState state => state.TimeSeconds,
        DirectorReplayClockSample clock => clock.TimeSeconds, DirectorReplayBlockEvent block => block.TimeSeconds,
        DirectorReplayParticleEvent particle => particle.TimeSeconds, DirectorReplaySoundEvent sound => sound.TimeSeconds,
        DirectorReplayVoiceFrame voice => voice.TimeSeconds,
        ReplayActorEvent actorEvent => actorEvent.TimeSeconds,
        ReplayWeatherEvent weatherEvent => weatherEvent.TimeSeconds,
        _ => null
    };
}
