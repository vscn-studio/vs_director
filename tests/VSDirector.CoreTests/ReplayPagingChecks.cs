using VSDirector.Data;

internal static class ReplayPagingChecks
{
    internal static void Run()
    {
        CheckDefaultPoseEncoding();
        CheckCompactScalarEncoding();
        CheckCollectionPoseEncoding();
        CheckCompactAnimationEncoding();
        string folder = Path.Combine(Path.GetTempPath(), "director-paging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            CheckPrimary(folder);
            CheckV3Export(folder);
            CheckReusableDetailScratch();
            CheckSinglePassEventPages(folder);
            CheckPrimaryV3(folder);
            CheckV3BoundaryDuplicates(folder);
            CheckReadBatch(folder);
            CheckPlaybackCache(folder);
            CheckLegacyPrimaryV1(folder);
            CheckNativeStatePages(folder);
            string path = Path.Combine(folder, "long.vsdreplay.gz");
            var doc = new DirectorReplayDocument { Name = "Long", WorldId = "test", DurationSeconds = 10000 };
            var track = new DirectorReplayActorTrack { ActorKey = "a", EntityCode = "test:actor", InitialState = [1, 2, 3] };
            for (int i = 0; i < 10000; i++)
            {
                track.Samples.Add(new() { TimeSeconds = i, X = i * .000123456789, Y = 5 });
                doc.BlockEvents.Add(new() { TimeSeconds = i, X = 4, Y = 5, Z = 6, SolidBlockId = i % 3 });
                doc.VoiceFrames.Add(new() { TimeSeconds = i, SourceId = "v", Pcm16 = new byte[1024] });
            }
            doc.Actors.Add(track);
            doc.WorldSnapshot.Chunks.Add(new() { SolidRuns = [new() { BlockId = 2, Length = 32768 }], FluidRuns = [new() { Length = 32768 }] });
            doc.WorldSnapshot.BlockEntities.Add(new() { X = 1, Y = 2, Z = 3, ClassName = "test", Data = [9, 8] });
            DirectorReplayIO.Save(path, doc);
            var loaded = DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult();
            loaded.Pages!.PrefetchEnabled = false;
            Require(loaded.Pages is { PagesRead: 0 }, "Opening metadata decoded payload pages.");
            Require(loaded.Actors[0].Samples.Count == 10000 && loaded.BlockEvents.Count == 10000, "Paged counts differ.");
            Require(loaded.Actors[0].Samples[9876].X == track.Samples[9876].X, "Far seek changed sample precision.");
            Require(loaded.Actors[0].Samples[12].X == track.Samples[12].X, "Reverse seek failed.");
            Require(loaded.Pages!.PagesRead == 2, "Random actor seek scanned intermediate pages.");
            long beforeSampling = loaded.Pages.PagesRead;
            long beforeCompressedBytes = loaded.Pages.CompressedBytesRead;
            var sampled = new DirectorReplayActorSample();
            DirectorReplayMath.TrySample(loaded.Actors[0], 6401.5, sampled);
            DirectorReplayMath.TrySamplePosition(loaded.Actors[0], 6401.5, out var position);
            Require(Math.Abs(sampled.X - position.X) < 1e-12, "Indexed pose sampling disagrees with position sampling.");
            Require(loaded.Pages.PagesRead - beforeSampling == 1, "Timestamp search decoded unrelated actor pages.");
            Require(loaded.Pages.CompressedBytesRead > beforeCompressedBytes,
                "Compressed page bytes were not counted when the decoder read a page.");
            beforeSampling = loaded.Pages.PagesRead;
            beforeCompressedBytes = loaded.Pages.CompressedBytesRead;
            for (int frame = 0; frame < 120; frame++) DirectorReplayMath.TrySample(loaded.Actors[0], 6401.5 + frame / 120d, sampled);
            Require(loaded.Pages.PagesRead == beforeSampling, "Repeated playback sampling thrashed the page cache.");
            Require(loaded.Pages.CompressedBytesRead == beforeCompressedBytes,
                "Cache hits counted compressed bytes that were not read again.");
            Require(loaded.Pages.BlockPositions.Single().Indices.Length == 10000, "Block position index lost history.");
            Require(loaded.WorldSnapshot.Chunks[0].SolidRuns[0].BlockId == 2 && loaded.WorldSnapshot.BlockEntities[0].Data.SequenceEqual(new byte[] {9, 8}), "Lazy baseline payload differs.");
            Require(loaded.Actors[0].InitialState.SequenceEqual(new byte[] {1, 2, 3}), "Lazy actor initial state differs.");
            for (int i = 0; i < 10000; i += 256) _ = loaded.VoiceFrames[i];
            Require(loaded.Pages.ResidentBytes <= 16 * 1024 * 1024, "Page cache exceeded its budget.");
            Require(loaded.VoiceFrames[0].Pcm16.Length == 1024, "Evicted page could not be read again.");
            Require(DirectorReplayExportIntegrity.Validate(10, 10, 0, 0, 0).Length == 0, "Complete export rejected.");
            Require(DirectorReplayExportIntegrity.Validate(10, 10, 1, 1, 1).Length > 0, "Dropped frames hidden by padding were accepted.");
            Require(DirectorReplayExportIntegrity.Validate(10, 9, 0, 0, 0).Length > 0, "Truncated export accepted.");
            var cancellation = new CancellationToken(true);
            try { DirectorReplayIO.LoadPagedAsync(path, cancellationToken: cancellation).GetAwaiter().GetResult(); throw new Exception("Cancellation ignored."); }
            catch (OperationCanceledException) { }
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Require(DirectorReplayPages.TryOpen(path) is null, "Stale page cache was accepted.");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void CheckNativeStatePages(string folder)
    {
        string path = Path.Combine(folder, "state-pages.vsdreplay");
        var doc = new DirectorReplayDocument();
        var actor = new DirectorReplayActorTrack { ActorKey = "state-pages" };
        for (int i = 0; i < 70; i++)
        {
            byte[] data = new byte[i == 10 ? 200 * 1024 : 16];
            data[0] = (byte)i;
            actor.States.Add(new() { TimeSeconds = i, Data = data });
        }
        doc.Actors.Add(actor);
        DirectorReplayPages.Write(path, doc);
        var loaded = DirectorReplayPages.TryOpen(path)!;
        loaded.Pages!.PrefetchEnabled = false;
        foreach (int index in new[] { 69, 10, 0, 11, 42, 43, 9, 68 })
        {
            var state = DirectorReplayMath.FindActorState(loaded.Actors[0], index + .5)!;
            Require(state.TimeSeconds == index && state.Data[0] == index, "Variable native-state page seek differs.");
        }
        Require(loaded.Actors[0].States[10].Data.Length == 200 * 1024, "Oversized native state was truncated.");
        Require(loaded.Pages.PagesRead == 6, "Native state segments did not honor count and payload limits.");
    }

    private static void CheckCollectionPoseEncoding()
    {
        var first = new DirectorReplayActorSample
        {
            EquipmentItems = [[1, 2], []], Animations = ["walk"],
            AnimationStates = [new() { Code = "walk", ElementWeights = new() { ["a"] = 0f, ["b"] = 1f },
                ElementBlendModes = new() { ["a"] = 1, ["b"] = 2 } }]
        };
        var same = first.DeepClone();
        var changed = same.DeepClone();
        changed.EquipmentItems[0][1] = 3;
        changed.AnimationStates[0].ElementWeights["a"] = -0f;
        changed.AnimationStates[0].ElementBlendModes = new() { ["b"] = 2, ["a"] = 1 };
        using var stream = new MemoryStream();
        DirectorReplaySampleCodec.Write(stream, [first, same, changed]);
        using var json = System.Text.Json.JsonDocument.Parse(stream.ToArray());
        Require(json.RootElement[1].GetRawText() == "{}", "Identical collections were encoded again.");
        Require(json.RootElement[2].TryGetProperty("EquipmentItems", out _)
            && json.RootElement[2].TryGetProperty("AnimationStates", out _), "Collection changes were omitted.");
        stream.Position = 0;
        var decoded = DirectorReplaySampleCodec.Read(stream, [0, 1, 2]);
        Require(decoded[2].EquipmentItems[0][1] == 3
            && BitConverter.SingleToInt32Bits(decoded[2].AnimationStates[0].ElementWeights["a"]) == BitConverter.SingleToInt32Bits(-0f)
            && decoded[2].AnimationStates[0].ElementBlendModes.Keys.SequenceEqual(new[] { "b", "a" }), "Collection round trip differs.");
    }

    private static void CheckDefaultPoseEncoding()
    {
        var first = new DirectorReplayActorSample { TimeSeconds = 1, X = 12 };
        var second = first.DeepClone();
        second.TimeSeconds = 2;
        second.X = 0;
        using var stream = new MemoryStream();
        DirectorReplaySampleCodec.Write(stream, [first, second]);
        string encoded = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Require(!encoded.Contains("\"HasPlayerState\"", StringComparison.Ordinal), "Default fields should be omitted from the first pose.");
        stream.Position = 0;
        var decoded = DirectorReplaySampleCodec.Read(stream, [1, 2]);
        Require(decoded[0].X == 12 && decoded[1].X == 0 && !decoded[0].HasPlayerState
            && decoded[0].CanStandUp == first.CanStandUp, "Default pose or explicit clear did not round trip.");
    }

    private static void CheckCompactAnimationEncoding()
    {
        const int count = 64;
        var samples = new DirectorReplayActorSample[count];
        for (int i = 0; i < count; i++)
        {
            var state = new DirectorReplayAnimationSample
            {
                Code = i < 48 ? "walk" : "run",
                StateCode = i < 48 ? "move" : "sprint",
                Progress = i / 63f,
                RecordedFrame = i < 8 ? null : i * 1.25f,
                AnimationSpeed = 1.125f,
                EasingFactor = i / 63f,
                BlendedWeight = i / 64f,
                Iterations = i / 12,
                IsActive = i % 7 != 0,
                IsRunning = i % 5 != 0,
                NowPlaying = i % 3 == 0,
                ShouldRewind = i == 9,
                ShouldPlayTillEnd = i >= 56,
                Weight = i % 4 == 0 ? -0f : 0.5f,
                EaseInSpeed = 8.5f,
                EaseOutSpeed = 7.25f,
                BlendMode = i < 48 ? 2 : 3,
                ElementWeights = new(StringComparer.OrdinalIgnoreCase),
                ElementBlendModes = new(StringComparer.OrdinalIgnoreCase)
            };
            for (int joint = 0; joint < 24; joint++)
            {
                string name = "joint-" + joint;
                state.ElementWeights.Add(name, joint == 7 && i == 10 ? -0f : joint / 24f);
                state.ElementBlendModes.Add(name, joint % 4);
            }
            samples[i] = new DirectorReplayActorSample
            {
                TimeSeconds = i / 30d,
                X = i * 0.125,
                AnimationStates = i == 30 ? [] : [state]
            };
        }
        using var expanded = new MemoryStream();
        using var compact = new MemoryStream();
        DirectorReplaySampleCodec.Write(expanded, samples);
        DirectorReplaySampleCodec.WriteCompact(compact, samples);
        Require(compact.Length < expanded.Length * 0.45, "Repeated animation definitions were not substantially compacted.");
        using var expandedCompressed = new MemoryStream();
        using (var compressor = new System.IO.Compression.BrotliStream(expandedCompressed, System.IO.Compression.CompressionLevel.Fastest, true))
            compressor.Write(expanded.GetBuffer(), 0, checked((int)expanded.Length));
        using var compactCompressed = new MemoryStream();
        using (var compressor = new System.IO.Compression.BrotliStream(compactCompressed, System.IO.Compression.CompressionLevel.Fastest, true))
            compressor.Write(compact.GetBuffer(), 0, checked((int)compact.Length));
        Require(compactCompressed.Length < expandedCompressed.Length * 0.85,
            "Compact animation definitions did not reduce the Brotli payload size.");

        compact.Position = 0;
        var decoded = DirectorReplaySampleCodec.ReadCompact(compact, samples.Select(sample => sample.TimeSeconds).ToArray());
        for (int i = 0; i < samples.Length; i++)
            Require(System.Text.Json.JsonSerializer.Serialize(decoded[i]) == System.Text.Json.JsonSerializer.Serialize(samples[i]),
                $"Compact animation state round trip differs at {i}.");
        decoded[1].AnimationStates[0].ElementWeights["joint-1"] = -99;
        Require(decoded[2].AnimationStates[0].ElementWeights["joint-1"] != -99,
            "Compact animation definitions shared mutable dictionaries across samples.");
    }

    private static void CheckLegacyPrimaryV1(string folder)
    {
        string path = Path.Combine(folder, "legacy-v1.vsdreplay");
        Guid generation = Guid.NewGuid();
        var samples = new[]
        {
            new DirectorReplayActorSample { TimeSeconds = 0, X = 2, AnimationStates = [new() { Code = "idle", Progress = .25f }] },
            new DirectorReplayActorSample { TimeSeconds = 1, X = 3, AnimationStates = [new() { Code = "idle", Progress = .75f }] }
        };
        using var raw = new MemoryStream();
        DirectorReplaySampleCodec.Write(raw, samples);
        using var compressed = new MemoryStream();
        using (var compressor = new System.IO.Compression.BrotliStream(compressed, System.IO.Compression.CompressionLevel.Fastest, true))
            compressor.Write(raw.GetBuffer(), 0, checked((int)raw.Length));
        using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var binary = new BinaryWriter(file, System.Text.Encoding.UTF8, true);
        binary.Write(0x52445356u);
        binary.Write(0L);
        binary.Write(1);
        binary.Write(generation.ToByteArray());
        long pageOffset = file.Position;
        binary.Write(compressed.GetBuffer(), 0, checked((int)compressed.Length));
        long headerOffset = file.Position;
        var header = new DirectorReplayPages.Header
        {
            Document = new DirectorReplayDocument
            {
                SchemaVersion = 23,
                NativePayloadVersion = 1,
                Actors = [new DirectorReplayActorTrack { ActorKey = "legacy", Samples = new() }]
            }
        };
        header.Counts["actor/0/samples"] = samples.Length;
        header.Counts["actor/0/states"] = 0;
        header.Counts["actor/0/initial"] = 1;
        header.PageSizes["actor/0/samples"] = 64;
        header.SegmentStarts["actor/0/samples"] = [0];
        header.Entries["actor/0/samples/0"] = new DirectorReplayPages.Page
        {
            Offset = pageOffset, Bytes = checked((int)compressed.Length), DecodedBytes = raw.Length,
            Times = [0, 1]
        };
        using (var compressor = new System.IO.Compression.BrotliStream(file, System.IO.Compression.CompressionLevel.Fastest, true))
            System.Text.Json.JsonSerializer.Serialize(compressor, header);
        file.Position = 4;
        binary.Write(headerOffset);
        binary.Flush();
        binary.Dispose();
        file.Flush(true);
        file.Dispose();

        var loaded = DirectorReplayPages.TryOpen(path) ?? throw new Exception("Legacy v1 primary container was ignored.");
        loaded.Pages!.PrefetchEnabled = false;
        Require(loaded.Actors[0].Samples[1].X == 3 && loaded.Actors[0].Samples[1].AnimationStates[0].Progress == .75f,
            "Legacy v1 animation sample could not be read after the compact codec upgrade.");
    }

    private static void CheckPrimary(string folder)
    {
        string path = Path.Combine(folder, "indexed.vsdreplay");
        var doc = new DirectorReplayDocument { RecordedGameVersion = "v1.22.3 (Stable)", NativePayloadVersion = 1 };
        var actor = new DirectorReplayActorTrack { ActorKey = "moving", InitialState = [1, 2] };
        for (int i = 0; i < 145; i++)
        {
            bool equipped = i < 64 || i >= 90;
            actor.Samples.Add(new()
            {
                TimeSeconds = i / 30d + (i < 80 ? 0 : 8), X = i * .000123456789, Yaw = i * .01f,
                CanStandUp = equipped, RightHandItem = equipped ? [0, 255] : [],
                EquipmentItems = equipped ? [[1, 2], []] : [], BackpackItems = equipped ? [[3]] : [],
                Animations = equipped ? ["walk"] : [],
                AnimationStates = equipped ? [new() { Code = "walk", RecordedFrame = i < 35 ? null : 5.5f,
                    IsRunning = i != 40, ElementWeights = new() { ["Head"] = i == 41 ? .5f : .25f },
                    ElementBlendModes = new() { ["Head"] = i == 42 ? 3 : 2 } }] : []
            });
        }
        actor.States.Add(new() { TimeSeconds = 1, Data = [7] });
        doc.Actors.Add(actor);
        doc.WorldSnapshot.Chunks.Add(new() { CapturedAtSeconds = 1, SolidRuns = [new() { BlockId = 9, Length = 32768 }] });
        doc.WorldSnapshot.BlockEntities.Add(new() { ClassName = "KnappingSurface", Data = [9, 8] });
        doc.BlockEvents.Add(new() { TimeSeconds = 2, BlockEntityCaptured = true, BlockEntityData = [6] });
        var expected = DirectorReplayMath.Normalize(doc);
        DirectorReplayIO.Save(path, doc);
        Require(!File.Exists(path + ".pages"), "New recording duplicated its primary file.");
        var loaded = DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult();
        var pages = loaded.Pages!;
        pages.PrefetchEnabled = false;
        Require(pages.PagesRead == 0 && loaded.RecordedGameVersion == doc.RecordedGameVersion && loaded.NativePayloadVersion == 1, "Index or recording origin differs.");
        var track = loaded.Actors.Single();
        foreach (int i in new[] { 144, 79, 80, 63, 64, 89, 90, 0 }.Concat(Enumerable.Range(0, 145)))
        {
            var sample = track.Samples[i];
            Require(System.Text.Json.JsonSerializer.Serialize(sample) == System.Text.Json.JsonSerializer.Serialize(expected.Actors[0].Samples[i]), $"Delta mismatch at {i}.");
            Require(DirectorReplayTimeSearch.LowerBound(track.Samples, sample.TimeSeconds, s => s.TimeSeconds) == i, "Time seek mismatch.");
        }
        track.Samples[0].RightHandItem[0] = 99;
        Require(track.Samples[1].RightHandItem[0] == 0, "Mutable equipment leaked between samples.");
        Require(track.InitialState.SequenceEqual(new byte[]{1, 2}) && track.States[0].Data.Single() == 7, "Native actor state lost.");
        Require(loaded.WorldSnapshot.Chunks[0].SolidRuns[0].BlockId == 9 && loaded.WorldSnapshot.BlockEntities[0].Data[1] == 8
            && loaded.BlockEvents[pages.BlockPositions.Single().Indices.Single()].BlockEntityData[0] == 6, "Historical terrain lost.");
        var editable = DirectorReplayIO.LoadAsync(path).GetAwaiter().GetResult();
        Require(!editable.Actors[0].Samples.IsReadOnly && editable.Actors[0].Samples[0].RightHandItem[0] == 0, "Eager load must be independently editable.");
        var stale = DirectorReplayPages.TryOpen(path)!;
        try { DirectorReplayPages.Write(path, expected, token: new CancellationToken(true)); throw new Exception("Cancelled save committed."); }
        catch (OperationCanceledException) { }
        Require(stale.Actors[0].Samples[0].X == 0, "Cancelled replacement damaged previous recording.");
        DirectorReplayIO.Save(path, doc);
        try
        {
            using (new DirectorReplayPages.ReadBatch(stale.Pages))
                _ = stale.Actors[0].InitialState;
            throw new Exception("Reader mixed two replay generations.");
        }
        catch (IOException) { }
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using (var file = File.OpenWrite(path)) { file.Position = 12; file.WriteByte(99); }
        try { DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult(); throw new Exception("Future container accepted."); }
        catch (NotSupportedException) { }
    }

    private static void CheckPrimaryV3(string folder)
    {
        string path = Path.Combine(folder, "indexed-v3.vsdreplay");
        var doc = new DirectorReplayDocument
        {
            UseV3Pages = true,
            CaptureSettings = new ReplayCaptureSettings(30, 2, 256, true, 4, true, true, 1234),
            DurationSeconds = 70
        };
        var actor = new DirectorReplayActorTrack { ActorKey = "columnar", EntityCode = "game:player", PlayerUid = "test" };
        for (int i = 0; i < 70; i++)
        {
            actor.Samples.Add(new()
            {
                TimeSeconds = i / 30d,
                X = i * 0.123456789012345d,
                Y = i - .125d,
                Z = -i * Math.PI,
                Dimension = i < 60 ? -2 : 4,
                Yaw = i / 100f,
                RightHandItem = i < 35 ? [1, 2, 3] : [],
                EquipmentItems = i < 35 ? [[7, 8], []] : [],
                AnimationStates = [new() { Code = "walk", StateCode = "locomotion", Progress = i / 70f,
                    ElementWeights = new() { ["head"] = .5f }, RecordedFrame = i }]
            });
        }
        actor.States.Add(new() { TimeSeconds = 1, Data = [0, 1, 2, 3, 255] });
        doc.Actors.Add(actor);
        doc.WorldSnapshot.BlockEntities.Add(new() { X = 1, Y = 2, Z = 3, ClassName = "game:one", Data = [1, 2] });
        doc.WorldSnapshot.BlockEntities.Add(new() { X = 2, Y = 3, Z = 4, ClassName = "mod:orphan", Dimension = -3, Data = [8, 9, 10] });
        doc.BlockEvents.Add(new() { TimeSeconds = 2, X = 1, Y = 2, Z = 3, SolidBlockId = 9, BlockEntityCaptured = true, BlockEntityData = [4] });
        doc.WeatherEvents.Add(new() { TimeSeconds = 2, Dimension = 0, ChunkX = 3, ChunkZ = -4, Rainfall = .75f });
        var expected = DirectorReplayMath.Normalize(doc);
        DirectorReplayIO.Save(path, doc);

        using (var file = File.OpenRead(path))
        using (var reader = new BinaryReader(file))
        {
            Require(reader.ReadUInt32() == 0x52445356u, "V3 indexed container signature differs.");
            _ = reader.ReadInt64();
        Require(reader.ReadInt32() == 3, "New recording did not use primary container v3.");
        }

        var loaded = DirectorReplayPages.TryOpen(path) ?? throw new Exception("V3 indexed recording could not be opened.");
        loaded.Pages!.PrefetchEnabled = false;
        Require(loaded.UseV3Pages && loaded.Pages.PagesRead == 0, "V3 open eagerly decoded page payloads.");
        Require(loaded.CaptureSettings?.StopwatchStartMilliseconds == 1234
            && loaded.Pages.ContainerVersion == 3, "Capture-quality/source-clock metadata was lost.");
        object pageHeader = typeof(DirectorReplayPages).GetField("header",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(loaded.Pages)!;
        var pageEntries = (System.Collections.IDictionary)pageHeader.GetType().GetProperty("Entries")!.GetValue(pageHeader)!;
        object samplePage = pageEntries["actor/0/samples/0"]!;
        object positionPage = pageEntries["actor/0/positions/0"]!;
        var timeTicks = (long[])samplePage.GetType().GetProperty("TimeTicks")!.GetValue(samplePage)!;
        var positionTicks = (long[])positionPage.GetType().GetProperty("TimeTicks")!.GetValue(positionPage)!;
        Require(timeTicks.SequenceEqual(positionTicks)
            && timeTicks[1] == (long)Math.Round(expected.Actors[0].Samples[1].TimeSeconds * TimeSpan.TicksPerSecond),
            "V3 actor and position pages did not share integer relative-time indices.");
        var track = loaded.Actors.Single();
        DirectorReplayMath.TrySamplePosition(track, 1.234, out var actualPosition);
        Require(loaded.Pages.PagesRead == 1, "Position-only seek loaded actor detail or state pages.");
        Require(DirectorReplayMath.TrySamplePosition(expected.Actors[0], 1.234, out var expectedPosition)
            && BitConverter.DoubleToInt64Bits(actualPosition.X) == BitConverter.DoubleToInt64Bits(expectedPosition.X)
            && BitConverter.DoubleToInt64Bits(actualPosition.Y) == BitConverter.DoubleToInt64Bits(expectedPosition.Y)
            && BitConverter.DoubleToInt64Bits(actualPosition.Z) == BitConverter.DoubleToInt64Bits(expectedPosition.Z)
            && actualPosition.Dimension == expectedPosition.Dimension, "V3 position interpolation changed precision.");
        var sample = track.Samples[52];
        Require(loaded.Pages.PagesRead == 2, "Reading an actor detail page decoded unrelated streams.");
        Require(sample.TimeSeconds == expected.Actors[0].Samples[52].TimeSeconds
            && sample.X == expected.Actors[0].Samples[52].X
            && sample.AnimationStates[0].RecordedFrame == 52
            && sample.RightHandItem.SequenceEqual(expected.Actors[0].Samples[52].RightHandItem)
            && sample.EquipmentItems.Count == 0 && track.Samples[34].EquipmentItems[0].SequenceEqual(new byte[] { 7, 8 })
            && track.Samples[35].RightHandItem.Length == 0, "V3 detail page did not restore omitted position/item columns.");
        Require(loaded.Actors[0].States[0].Data.SequenceEqual(new byte[] { 0, 1, 2, 3, 255 }), "V3 opaque checkpoint did not round trip.");
        Require(loaded.WorldSnapshot.BlockEntities.Count == 2
            && loaded.WorldSnapshot.BlockEntities[1].Data.SequenceEqual(new byte[] { 1, 2 })
            && loaded.WorldSnapshot.BlockEntities[0].Dimension == -3
            && loaded.WorldSnapshot.BlockEntities[0].Data.SequenceEqual(new byte[] { 8, 9, 10 }), "V3 chunk-grouped block-entity payload offsets differ.");
        Require(loaded.WeatherEvents.Count == 1 && loaded.WeatherEvents[0].WindSpeed == 0,
            "V3 weather event stream failed to round trip.");

        // Corrupt one actor-detail payload and require the per-page checksum to reject it.
        object header = typeof(DirectorReplayPages).GetField("header", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(loaded.Pages)!;
        var entries = (System.Collections.IDictionary)header.GetType().GetProperty("Entries")!.GetValue(header)!;
        var page = entries["actor/0/samples/0"]!;
        long offset = (long)page.GetType().GetProperty("Offset")!.GetValue(page)!;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            file.Position = offset;
            int value = file.ReadByte();
            file.Position = offset;
            file.WriteByte((byte)(value ^ 0x40));
        }
        var corrupt = DirectorReplayPages.TryOpen(path)!;
        try
        {
            using (new DirectorReplayPages.ReadBatch(corrupt.Pages))
                _ = corrupt.Actors[0].Samples[0];
            throw new Exception("V3 page checksum accepted corrupted compressed bytes.");
        }
        catch (InvalidDataException) { }
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    private static void CheckV3BoundaryDuplicates(string folder)
    {
        string path = Path.Combine(folder, "duplicate-boundary-v3.vsdreplay");
        var document = new DirectorReplayDocument { UseV3Pages = true, DurationSeconds = 10 };
        var actor = new DirectorReplayActorTrack { ActorKey = "duplicate-boundary", EntityCode = "game:player", PlayerUid = "boundary" };
        // A time gap forces a short first segment. The following 64-row
        // segment ends at row 67 and row 68 repeats its timestamp.
        const double boundary = 6d + 63d / 32;
        for (int i = 0; i < 71; i++)
        {
            double time = i < 4 ? Math.Max(1, i) : i == 68 ? boundary : 6d + (i - 4) / 32d;
            actor.Samples.Add(new()
            {
                TimeSeconds = time,
                X = Math.BitIncrement(0.125d * i),
                Y = -Math.PI * i,
                Z = Math.E * i,
                Dimension = i < 70 ? -3 : 6,
                Yaw = i * .013f,
                Pitch = i * .007f,
                Roll = -i * .003f,
                HeadYaw = i * .005f,
                HeadPitch = -i * .002f,
                BodyYaw = i * .004f,
                HasMotion = true,
                MotionX = i * .03125d,
                MotionY = -i * .0625d,
                MotionZ = i * .09375d,
                HasThirdPersonPose = true,
                ThirdPersonBodyYaw = i * .006f,
                ThirdPersonHeadYaw = i * .008f,
                ThirdPersonHeadPitch = -i * .009f
            });
        }
        document.Actors.Add(actor);
        // Normalization coalesces duplicate samples. Exercise the persisted
        // directory directly, as when exporting from a legacy container.
        DirectorReplayPages.Write(path, document);

        var persisted = DirectorReplayPages.TryOpen(path) ?? throw new Exception("V3 duplicate-boundary recording could not be opened.");
        persisted.Pages!.PrefetchEnabled = false;
        var pagedTrack = persisted.Actors.Single();
        Require(DirectorReplayTimeSearch.LowerBound(pagedTrack.Samples, boundary, s => s.TimeSeconds) == 67
            && DirectorReplayTimeSearch.UpperBound(pagedTrack.Samples, boundary, s => s.TimeSeconds) == 69
            && persisted.Pages.PagesRead == 0, "Duplicate time search missed a boundary or decoded a payload.");
        Require(DirectorReplayMath.TrySamplePosition(pagedTrack, Math.BitDecrement(boundary), out _)
            && persisted.Pages.PagesRead == 1
            && DirectorReplayMath.TrySamplePosition(pagedTrack, boundary, out var selected)
            && selected.X == actor.Samples[68].X && persisted.Pages.PagesRead == 2,
            "Duplicate samples did not span two position pages or the later sample was not selected.");
        double[] queries = [double.NaN, 0, 1, Math.BitIncrement(1d), 3, 4.5, 6, Math.BitDecrement(boundary),
            boundary, Math.BitIncrement(boundary), 8, 8.05, 8.0625, 10];
        var residentSample = new DirectorReplayActorSample();
        var pagedSample = new DirectorReplayActorSample();
        foreach (double time in queries)
        foreach (bool interpolate in new[] { true, false })
        {
            Require(DirectorReplayMath.TrySample(actor, time, residentSample, interpolate)
                && DirectorReplayMath.TrySample(pagedTrack, time, pagedSample, interpolate)
                && SameSampleBits(residentSample, pagedSample),
                $"V3 full-pose seek differed from resident data at duplicate boundary time {time:R}.");

            Require(DirectorReplayMath.TrySamplePosition(actor, time, interpolate, out var residentPosition)
                && DirectorReplayMath.TrySamplePosition(pagedTrack, time, interpolate, out var pagedPosition)
                && SamePositionBits(residentPosition, pagedPosition),
                $"V3 position seek differed from resident data at duplicate boundary time {time:R}.");
        }
    }

    private static bool SameSampleBits(DirectorReplayActorSample a, DirectorReplayActorSample b)
    {
        static bool DoubleBits(double left, double right)
            => BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);
        static bool FloatBits(float left, float right)
            => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right);

        return DoubleBits(a.TimeSeconds, b.TimeSeconds)
            && DoubleBits(a.X, b.X) && DoubleBits(a.Y, b.Y) && DoubleBits(a.Z, b.Z)
            && a.Dimension == b.Dimension
            && FloatBits(a.Yaw, b.Yaw) && FloatBits(a.Pitch, b.Pitch) && FloatBits(a.Roll, b.Roll)
            && FloatBits(a.HeadYaw, b.HeadYaw) && FloatBits(a.HeadPitch, b.HeadPitch) && FloatBits(a.BodyYaw, b.BodyYaw)
            && a.HasThirdPersonPose == b.HasThirdPersonPose
            && FloatBits(a.ThirdPersonBodyYaw, b.ThirdPersonBodyYaw)
            && FloatBits(a.ThirdPersonHeadYaw, b.ThirdPersonHeadYaw)
            && FloatBits(a.ThirdPersonHeadPitch, b.ThirdPersonHeadPitch)
            && a.HasMotion == b.HasMotion
            && DoubleBits(a.MotionX, b.MotionX) && DoubleBits(a.MotionY, b.MotionY) && DoubleBits(a.MotionZ, b.MotionZ)
            && System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);
    }

    private static bool SamePositionBits(DirectorReplayActorPosition a, DirectorReplayActorPosition b)
        => a.Dimension == b.Dimension
            && BitConverter.DoubleToInt64Bits(a.X) == BitConverter.DoubleToInt64Bits(b.X)
            && BitConverter.DoubleToInt64Bits(a.Y) == BitConverter.DoubleToInt64Bits(b.Y)
            && BitConverter.DoubleToInt64Bits(a.Z) == BitConverter.DoubleToInt64Bits(b.Z);

    private static void CheckPlaybackCache(string folder)
    {
        string path = Path.Combine(folder, "playback-cache.vsdreplay");
        var document = new DirectorReplayDocument { UseV3Pages = true, DurationSeconds = 10 };
        var item = new byte[4096];
        for (int i = 0; i < 24; i++)
        {
            var actor = new DirectorReplayActorTrack { ActorKey = "cache-" + i, PlayerUid = i == 23 ? "preferred" : "" };
            for (int j = 0; j < 128; j++)
                actor.Samples.Add(new() { TimeSeconds = j / 30d, X = i, RightHandItem = item });
            document.Actors.Add(actor);
        }
        DirectorReplayIO.Save(path, document);
        var loaded = DirectorReplayPages.TryOpen(path)!;
        var pages = loaded.Pages!;
        Require(pages.CacheLimit == 16 * 1024 * 1024, "Non-playback reader reserved a playback budget.");
        pages.ConfigurePlaybackCache();
        Require(pages.PagesRead == 0 && pages.CacheLimit <= 224 * 1024 * 1024, "Playback cache eagerly decoded or exceeded its cap.");
        using var batch = new DirectorReplayPages.ReadBatch(pages);
        Require(DirectorReplayAnchorSelector.TrySelect(loaded, 0.1, "preferred", out var anchor)
            && anchor.X == 23 && pages.PagesRead == 1, "Anchor lookup decoded poses or ignored the preferred actor.");
        void Sweep(int index)
        {
            for (int i = 0; i < loaded.Actors.Count; i++)
                Require(loaded.Actors[i].Samples[index].X == i, "Cached pose belongs to the wrong actor.");
        }
        Sweep(50);
        long reads = pages.PagesRead;
        Require(reads == 48, "Paused playback prefetched adjacent pose pages.");
        Sweep(50);
        if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >= 2L * 1024 * 1024 * 1024)
            Require(pages.PagesRead == reads, "A single frame evicted its own actor working set.");
        pages.SetPlaybackAdvancing(true);
        Sweep(51);
        Sweep(65);
        pages.SetPlaybackAdvancing(false);
        Require(pages.ResidentBytes <= pages.CacheLimit, "Concurrent playback reads exceeded the cache limit.");
    }

    private static void CheckReadBatch(string folder)
    {
        string path = Path.Combine(folder, "batched-reads.vsdreplay");
        var document = new DirectorReplayDocument { UseV3Pages = true, DurationSeconds = 10 };
        for (int actorIndex = 0; actorIndex < 3; actorIndex++)
        {
            var actor = new DirectorReplayActorTrack { ActorKey = "batch-" + actorIndex };
            for (int sample = 0; sample < 96; sample++)
                actor.Samples.Add(new()
                {
                    TimeSeconds = sample * .1,
                    X = actorIndex * 100 + sample,
                    Yaw = sample * .01f,
                    AnimationStates = [new() { Code = "walk", StateCode = "run", IsRunning = true }]
                });
            actor.States.Add(new() { TimeSeconds = 0, Data = [1, 2, 3, (byte)actorIndex] });
            actor.States.Add(new() { TimeSeconds = 4, Data = [4, 5, 6, (byte)actorIndex] });
            document.Actors.Add(actor);
        }
        DirectorReplayIO.Save(path, document);
        var loaded = DirectorReplayPages.TryOpen(path) ?? throw new Exception("V3 batch fixture could not be opened.");
        loaded.Pages!.PrefetchEnabled = false;
        long openedBefore = loaded.Pages.PayloadFileOpens;
        using (new DirectorReplayPages.ReadBatch(loaded.Pages))
        {
            foreach (DirectorReplayActorTrack actor in loaded.Actors)
            {
                Require(DirectorReplayMath.TrySamplePosition(actor, 7.35, out _), "Batched position sample failed.");
                Require(DirectorReplayMath.TrySample(actor, 7.35, new DirectorReplayActorSample()), "Batched pose sample failed.");
                Require(DirectorReplayMath.FindActorState(actor, 7.35) is { TimeSeconds: 4 }, "Batched checkpoint lookup failed.");
            }
            long outerOpen = loaded.Pages.PayloadFileOpens;
            using (new DirectorReplayPages.ReadBatch(loaded.Pages))
                _ = loaded.Actors[0].Samples[20];
            Require(loaded.Pages.PayloadFileOpens == outerOpen, "Nested read batches opened another file handle.");
        }
        Require(loaded.Pages.PayloadFileOpens - openedBefore == 1,
            "A multi-track playback traversal opened one file per page instead of one shared reader.");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        // Parallel consumers own separate per-thread streams and preserve output.
        var parallelLoaded = DirectorReplayPages.TryOpen(path) ?? throw new Exception("V3 parallel batch fixture could not be opened.");
        parallelLoaded.Pages!.PrefetchEnabled = false;
        var positions = new double[8];
        Parallel.For(0, positions.Length, worker =>
        {
            using var reads = new DirectorReplayPages.ReadBatch(parallelLoaded.Pages);
            int actorIndex = worker % parallelLoaded.Actors.Count;
            int sampleIndex = worker % 2 == 0 ? 10 : 70;
            positions[worker] = parallelLoaded.Actors[actorIndex].Samples[sampleIndex].X;
        });
        for (int worker = 0; worker < positions.Length; worker++)
        {
            int actorIndex = worker % parallelLoaded.Actors.Count;
            int sampleIndex = worker % 2 == 0 ? 10 : 70;
            Require(positions[worker] == parallelLoaded.Actors[actorIndex].Samples[sampleIndex].X,
                "Concurrent batched page readers returned inconsistent samples.");
        }
        Require(parallelLoaded.Pages.PayloadFileOpens >= 6,
            "Parallel readers did not use independent handles for distinct actor pages.");
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    private static void CheckV3Export(string folder)
    {
        string source = Path.Combine(folder, "export-source.vsdreplay");
        string target = Path.Combine(folder, "export-copy.vsdreplay");
        var document = new DirectorReplayDocument { RecordedGameVersion = "1.22.7", DurationSeconds = 1 };
        var actor = new DirectorReplayActorTrack { ActorKey = "export", InitialState = [0, 1, 2] };
        actor.Samples.Add(new() { TimeSeconds = 0, X = 1, Y = 2, Z = 3 });
        actor.Samples.Add(new() { TimeSeconds = 1, X = 4, Y = 5, Z = 6 });
        actor.States.Add(new() { TimeSeconds = .5, Data = [9, 8, 7] });
        document.Actors.Add(actor);
        document.WorldSnapshot.BlockEntities.Add(new() { X = -33, Y = 3, Z = 37, Dimension = -4,
            ClassName = "mod:machine", Data = [1, 0, 2, 255] });
        DirectorReplayIO.Save(source, document);
        byte[] original = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source));
        DirectorReplaySource readOnly = DirectorReplaySource.OpenAsync(source).GetAwaiter().GetResult();
        Require(readOnly.IsLegacyContainer && readOnly.ContainerVersion == 2
            && readOnly.ActorCount == 1 && readOnly.ReadActorIdentity(0).ActorKey == "export"
            && readOnly.TrySamplePosition(0, .25, out var sourcePosition)
            && sourcePosition.X == 1.75, "Legacy read-only replay adapter did not preserve indexed seeks.");
        DirectorReplayIO.ExportV3Async(source, target).GetAwaiter().GetResult();
        Require(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)).AsSpan().SequenceEqual(original),
            "Explicit V3 export modified its source.");
        var copied = DirectorReplaySource.OpenAsync(target).GetAwaiter().GetResult();
        bool idMatch = copied.ReplayId == readOnly.ReplayId;
        bool initialMatch = copied.EditingDocument.Actors[0].InitialState.SequenceEqual(actor.InitialState);
        bool stateTimeMatch = copied.EditingDocument.Actors[0].States[0].TimeSeconds == actor.States[0].TimeSeconds;
        bool stateDataMatch = copied.EditingDocument.Actors[0].States[0].Data.SequenceEqual(actor.States[0].Data);
        bool worldMatch = copied.EditingDocument.WorldSnapshot.BlockEntities[0].Data.SequenceEqual(new byte[] { 1, 0, 2, 255 });
        Require(!copied.IsLegacyContainer && copied.ContainerVersion == 3 && copied.ReplayId == readOnly.ReplayId
            && copied.EditingDocument.Actors[0].InitialState.SequenceEqual(actor.InitialState)
            && copied.EditingDocument.Actors[0].States[0].TimeSeconds == actor.States[0].TimeSeconds
            && copied.EditingDocument.Actors[0].States[0].Data.SequenceEqual(actor.States[0].Data)
            && copied.EditingDocument.WorldSnapshot.BlockEntities[0].Data.SequenceEqual(new byte[] { 1, 0, 2, 255 }),
            $"Explicit V3 export dropped opaque data. id={idMatch}, initial={initialMatch}, stateTime={stateTimeMatch}, state={stateDataMatch}, world={worldMatch}.");
        string resavedPath = Path.Combine(folder, "export-resaved.vsdreplay");
        DirectorReplayIO.Save(resavedPath, copied.EditingDocument);
        var resaved = DirectorReplaySource.OpenAsync(resavedPath).GetAwaiter().GetResult();
        Require(resaved.ContainerVersion == 3
            && resaved.TrySamplePosition(0, .75, out var position) && position.X == 3.25
            && resaved.EditingDocument.Actors[0].States[0].Data.SequenceEqual(actor.States[0].Data)
            && resaved.EditingDocument.WorldSnapshot.BlockEntities[0].Data.SequenceEqual(new byte[] { 1, 0, 2, 255 }),
            "V3 read/edit/save/reopen changed replay data.");
        try { DirectorReplayIO.ExportV3Async(source, target).GetAwaiter().GetResult(); throw new Exception("Export overwrote an existing destination."); }
        catch (IOException) { }
        try { DirectorReplayIO.ExportV3Async(source, source).GetAwaiter().GetResult(); throw new Exception("Export overwrote its source."); }
        catch (ArgumentException) { }
        Console.WriteLine("PASS read-only V1/V2 replay source and explicit non-destructive V3 export");
    }

    private static void CheckCompactScalarEncoding()
    {
        var pose = new DirectorReplayActorSample
        {
            X = -0d, Y = Math.BitIncrement(512000d), Z = double.Epsilon,
            HeadYaw = -0f, HeadPitch = MathF.BitDecrement(1f), Dimension = -1,
            HasMotion = true, MotionY = Math.PI, HasItemRenderState = true,
            ItemRenderElapsedMilliseconds = long.MaxValue, Controls = int.MinValue, CanStandUp = false,
            ClimbingOnFace = "南", RightHandItem = [1, 2], EquipmentItems = [[3], []], Animations = ["idle"]
        };
        DirectorReplayActorSample[] poses = [pose, pose.DeepClone(), new(), pose];
        using var reference = new MemoryStream();
        using var compact = new MemoryStream();
        DirectorReplaySampleCodec.Write(reference, poses);
        DirectorReplaySampleCodec.WriteCompact(compact, poses);
        using var rows = System.Text.Json.JsonDocument.Parse(compact.ToArray());
        Require(rows.RootElement.GetProperty("s").GetRawText() == System.Text.Encoding.UTF8.GetString(reference.ToArray()),
            "Compact scalar writes changed field order, precision, default resets or signed zero.");

        DirectorReplayActorSample[] stable = Enumerable.Repeat(new DirectorReplayActorSample(), 64).ToArray();
        long Measure()
        {
            compact.SetLength(0);
            long start = GC.GetAllocatedBytesForCurrentThread();
            DirectorReplaySampleCodec.WriteCompact(compact, stable, omitPosition: true, omitItems: true);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
        Measure();
        long bytes = Math.Min(Measure(), Measure());
        Require(bytes < 16 * 1024, $"Stable compact pose fields allocated {bytes} bytes for 64 rows.");
    }

    private static void CheckSinglePassEventPages(string folder)
    {
        string path = Path.Combine(folder, "single-pass.vsdreplay");
        var actor = new DirectorReplayActorTrack
        {
            ActorKey = "moving",
            Lifetimes = [new() { StartSeconds = 0, EndSeconds = 12.7, EndedByDespawn = true },
                new() { StartSeconds = 12.8, EndSeconds = 14 }]
        };
        // Boundary at row 64 changes animation and clears a hand. A time gap
        // at row 80 must not retrigger the animation or stable equipment.
        for (int i = 0; i < 140; i++)
            actor.Samples.Add(new()
            {
                TimeSeconds = i / 20d + (i < 80 ? 0 : 6.4),
                X = i, RightHandItem = i < 64 ? [1] : [],
                EquipmentItems = [[2]], Animations = [i < 64 ? "walk" : "run"]
            });
        actor.States.Add(new() { TimeSeconds = 0, Data = [1] });
        actor.States.Add(new() { TimeSeconds = 1, Data = new byte[ReplayCheckpointPage.PayloadLimit + 1] });
        actor.States.Add(new() { TimeSeconds = 2, Data = [3] });
        var other = new DirectorReplayActorTrack
        {
            ActorKey = "other",
            Samples = [new() { TimeSeconds = 0, EquipmentItems = [[2]], Animations = ["run"] }]
        };
        var doc = new DirectorReplayDocument
        {
            UseV3Pages = true, DurationSeconds = 14,
            Actors = [actor, new() { ActorKey = "empty" }, other]
        };
        var expected = ReplayRecordingSession.CreateActorEvents(doc, default);
        var samples = actor.Samples;
        var states = actor.States;
        int sampleReads = 0, stateReads = 0;
        actor.Samples = new(samples.Count, i =>
        {
            Require(i == sampleReads++, "The writer fetched a lazy pose twice or out of order.");
            return samples[i];
        });
        actor.States = new(states.Count, i =>
        {
            Require(i == stateReads++, "The writer fetched a lazy checkpoint twice or out of order.");
            return states[i];
        });

        DirectorReplayPages.Write(path, doc);
        var loaded = DirectorReplayPages.TryOpen(path)!;
        Require(sampleReads == samples.Count && stateReads == states.Count && doc.ActorEvents.Count == 0,
            "Writing a replay mutated its event stream or missed source rows.");
        Require(loaded.ActorEvents.SequenceEqual(expected) && loaded.Actors[1].Samples.Count == 0
            && loaded.Actors[0].States[1].Data.Length == ReplayCheckpointPage.PayloadLimit + 1
            && loaded.Actors[0].States[2].Data.Single() == 3, "Single-pass export lost events, tracks or native checkpoints.");
        var events = loaded.ActorEvents.Where(e => e.TrackId == 0).ToArray();
        Require(events.Where(e => e.TimeSeconds == samples[64].TimeSeconds).Select(e => e.Kind)
                .SequenceEqual(new[] { ReplayActorEventKind.AnimationStop, ReplayActorEventKind.AnimationStart, ReplayActorEventKind.RightHand })
            && events.All(e => e.TimeSeconds != samples[80].TimeSeconds)
            && events.Count(e => e.Kind == ReplayActorEventKind.Equipment) == 2
            && loaded.ActorEvents.Count(e => e.TrackId == 2) == 3, "Actor page or lifetime boundaries changed event semantics.");

        using var cancellation = new CancellationTokenSource();
        actor.Samples = new(samples.Count, i =>
        {
            if (i == 64) cancellation.Cancel();
            return samples[i];
        });
        try
        {
            DirectorReplayPages.Write(path, doc, token: cancellation.Token);
            throw new Exception("Mid-track cancellation published a partially written replay.");
        }
        catch (OperationCanceledException) { }
        Require(Directory.GetFiles(folder, "single-pass.vsdreplay.*.tmp").Length == 0
            && DirectorReplayPages.TryOpen(path)!.ActorEvents.SequenceEqual(expected),
            "Cancelled event indexing left a temporary file or replaced the source.");
    }

    private static void CheckReusableDetailScratch()
    {
        var poses = new DirectorReplayActorSample[16];
        for (int i = 0; i < poses.Length; i++)
            poses[i] = new DirectorReplayActorSample
            {
                TimeSeconds = i / 30d,
                X = i * .125d,
                Yaw = i / 90f,
                RightHandItem = [1, 2, (byte)i],
                EquipmentItems = [[3, 4], []],
                AnimationStates = [new() { Code = "walk", StateCode = "move", Progress = i / 16f,
                    ElementWeights = new() { ["head"] = .5f } }]
            };
        using var expected = new MemoryStream();
        ReplayDetailPage.Write(expected, poses);
        byte[] expectedBytes = expected.ToArray();
        using var actual = new MemoryStream();
        using var compact = new MemoryStream();
        using var items = new MemoryStream();
        compact.Write([0xee, 0xee, 0xee, 0xee]);
        items.Write([0xff, 0xff]);
        long expanded = ReplayDetailPage.Write(actual, poses, compact, items);
        int compactCapacity = compact.Capacity;
        int itemCapacity = items.Capacity;
        for (int i = 0; i < 8; i++)
        {
            actual.Position = 0;
            actual.SetLength(0);
            long repeatedExpanded = ReplayDetailPage.Write(actual, poses, compact, items);
            if (repeatedExpanded != expanded || !actual.ToArray().AsSpan().SequenceEqual(expectedBytes))
                throw new InvalidDataException("Reused detail scratch changed its encoded page.");
            if (compact.Capacity != compactCapacity || items.Capacity != itemCapacity)
                throw new InvalidDataException("Detail scratch buffers grew after warmup.");
        }

        actual.Position = 0;
        actual.SetLength(0);
        ReplayDetailPage.Write(actual, [poses[0]], compact, items);
        using var shortExpected = new MemoryStream();
        ReplayDetailPage.Write(shortExpected, [poses[0]]);
        if (!actual.ToArray().AsSpan().SequenceEqual(shortExpected.ToArray()))
            throw new InvalidDataException("A short detail page retained bytes from its previous page.");
    }
    private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
}
