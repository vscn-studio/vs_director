using VSDirector.Data;

internal static class ReplayPagingChecks
{
    internal static void Run()
    {
        CheckDefaultPoseEncoding();
        CheckCollectionPoseEncoding();
        CheckCompactAnimationEncoding();
        string folder = Path.Combine(Path.GetTempPath(), "director-paging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            CheckPrimary(folder);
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
        try { _ = stale.Actors[0].InitialState; throw new Exception("Reader mixed two replay generations."); }
        catch (IOException) { }
        using (var file = File.OpenWrite(path)) { file.Position = 12; file.WriteByte(99); }
        try { DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult(); throw new Exception("Future container accepted."); }
        catch (NotSupportedException) { }
    }
    private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
}
