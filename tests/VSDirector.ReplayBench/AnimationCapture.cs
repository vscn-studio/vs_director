using VSDirector.Data;

// Offline proxy for retaining the layers already selected by the recorder.
// Excludes engine enumeration, FP/TP reconciliation, other pose fields and disk I/O.
internal static class AnimationCapture
{
    internal static void Run(DirectorReplayDocument doc, int rounds)
    {
        var check = Capture(doc, compact: true, verify: true);
        Console.WriteLine($"Animation capture proxy (resident layers only, no game or I/O). " +
            $"Layers={check.Items}, actor pages={check.Pages}, unique definitions within pages={check.Definitions}, " +
            $"repeated={check.Items - check.Definitions} ({(check.Items == 0 ? 0 : 1d - check.Definitions / (double)check.Items):P2}).");
        Bench.Compare("Animation capture proxy", rounds,
            ("Per-layer DeepClone", () => Capture(doc, compact: false).Metric),
            ("Page definitions + value layers", () => Capture(doc, compact: true).Metric));
    }

    private readonly record struct Result(long Items, long Pages, long Definitions, long Checksum)
    {
        internal Metric Metric => new(Items, Pages: Pages, Checksum: Checksum);
    }

    private static Result Capture(DirectorReplayDocument doc, bool compact, bool verify = false)
    {
        long items = 0, pages = 0, definitions = 0, checksum = 0;
        var table = new Dictionary<Key, Definition>();
        var layers = new List<Layer>();
        var clones = new List<DirectorReplayAnimationSample>();
        foreach (var actor in doc.Actors)
        {
            var samples = actor.Samples;
            for (int first = 0; first < samples.Count;)
            {
                // Match the self-contained actor segments in DirectorReplayPages.
                pages++;
                double endTime = samples[first].TimeSeconds + 4d;
                int next = first;
                do
                {
                    var states = samples[next++].AnimationStates;
                    checksum = unchecked(checksum * 31 + states.Count);
                    foreach (var state in states)
                    {
                        if (!compact)
                        {
                            clones.Add(state.DeepClone());
                            continue;
                        }
                        var key = Key.From(state);
                        table.TryGetValue(key, out var head);
                        var definition = head;
                        while (definition is not null && !definition.MatchesMaps(state))
                            definition = definition.Previous;
                        if (definition is null)
                        {
                            table[key] = definition = new Definition(key, state, head);
                            definitions++;
                        }
                        layers.Add(new Layer(definition, Playback.From(state)));
                    }
                } while (next < samples.Count && next - first < 64 && samples[next].TimeSeconds < endTime);

                if (verify) VerifyPage(samples, first, next, layers);
                if (compact)
                {
                    foreach (var layer in layers) checksum = layer.State.Accumulate(checksum);
                    items += layers.Count;
                    layers.Clear();
                    table.Clear();
                }
                else
                {
                    foreach (var clone in clones) checksum = Playback.From(clone).Accumulate(checksum);
                    items += clones.Count;
                    clones.Clear();
                }
                first = next;
            }
        }
        return new Result(items, pages, definitions, checksum);
    }

    // Compare every field outside the measured rounds, including map order, nullable
    // frame, negative zero and the individual flags for held or fading layers.
    private static void VerifyPage(IReadOnlyList<DirectorReplayActorSample> samples, int first, int next, List<Layer> layers)
    {
        int index = 0;
        for (int i = first; i < next; i++)
            foreach (var source in samples[i].AnimationStates)
            {
                var layer = layers[index++];
                Key key = layer.Definition.Key;
                Playback state = layer.State;
                if (key.Code != source.Code || key.StateCode != source.StateCode || key.Speed != Bits(source.AnimationSpeed)
                    || key.EaseIn != Bits(source.EaseInSpeed) || key.EaseOut != Bits(source.EaseOutSpeed)
                    || key.BlendMode != source.BlendMode || !layer.Definition.MatchesMaps(source)
                    || state.Progress != Bits(source.Progress) || state.Frame != (source.RecordedFrame is float f ? Bits(f) : (int?)null)
                    || state.Easing != Bits(source.EasingFactor) || state.BlendedWeight != Bits(source.BlendedWeight)
                    || state.Iterations != source.Iterations || state.Weight != Bits(source.Weight)
                    || state.Active != source.IsActive || state.Running != source.IsRunning || state.Playing != source.NowPlaying
                    || state.Rewind != source.ShouldRewind || state.TillEnd != source.ShouldPlayTillEnd)
                    throw new InvalidDataException($"Animation capture mismatch at sample {i}, layer {index - 1}.");
            }
        if (index != layers.Count) throw new InvalidDataException("Animation layer count changed.");
    }

    private static int Bits(float value) => BitConverter.SingleToInt32Bits(value);

    private readonly record struct Key(string Code, string StateCode, int Speed, int EaseIn, int EaseOut, int BlendMode)
    {
        internal static Key From(DirectorReplayAnimationSample s) =>
            new(s.Code, s.StateCode, Bits(s.AnimationSpeed), Bits(s.EaseInSpeed), Bits(s.EaseOutSpeed), s.BlendMode);
    }

    // Buckets handle an animation retaining its identity while its bone maps change.
    // The page owns private snapshots of both maps.
    private sealed class Definition(Key key, DirectorReplayAnimationSample source, Definition? previous)
    {
        internal readonly Key Key = key;
        internal readonly Definition? Previous = previous;
        private readonly KeyValuePair<string, float>[] weights = source.ElementWeights.ToArray();
        private readonly KeyValuePair<string, int>[] modes = source.ElementBlendModes.ToArray();

        internal bool MatchesMaps(DirectorReplayAnimationSample state)
        {
            if (state.ElementWeights.Count != weights.Length || state.ElementBlendModes.Count != modes.Length)
                return false;
            int i = 0;
            foreach (var entry in state.ElementWeights)
            {
                var copy = weights[i++];
                if (copy.Key != entry.Key || Bits(copy.Value) != Bits(entry.Value)) return false;
            }
            i = 0;
            foreach (var entry in state.ElementBlendModes)
            {
                var copy = modes[i++];
                if (copy.Key != entry.Key || copy.Value != entry.Value) return false;
            }
            return true;
        }
    }

    private readonly record struct Layer(Definition Definition, Playback State);

    private readonly record struct Playback(int Progress, int? Frame, int Easing, int BlendedWeight,
        int Iterations, int Weight, bool Active, bool Running, bool Playing, bool Rewind, bool TillEnd)
    {
        internal static Playback From(DirectorReplayAnimationSample s) =>
            new(Bits(s.Progress), s.RecordedFrame is float frame ? Bits(frame) : null,
                Bits(s.EasingFactor), Bits(s.BlendedWeight), s.Iterations, Bits(s.Weight),
                s.IsActive, s.IsRunning, s.NowPlaying, s.ShouldRewind, s.ShouldPlayTillEnd);

        internal long Accumulate(long checksum) =>
            unchecked(checksum * 31 + Progress + (Frame ?? -1) + Easing + BlendedWeight + Iterations + Weight);
    }
}
