namespace VSDirector.Data;

/// <summary>Single-writer capture storage. Freeze publishes read-only views for
/// asynchronous save and retries. Release them after the final reader exits.</summary>
internal sealed class ReplayRecordingSession(DirectorReplayDocument document) : IDisposable
{
    private readonly Dictionary<DirectorReplayActorTrack, Track> tracks = new(ReferenceEqualityComparer.Instance);
    private readonly ReplayCaptureDefinitions definitions = new();
    private bool frozen, disposed;
    internal int ItemDefinitionCount => definitions.ItemCount;
    internal int AnimationDefinitionCount => definitions.AnimationCount;

    internal void Register(DirectorReplayActorTrack actor)
    {
        EnsureWritable();
        if (tracks.ContainsKey(actor)) return;
        int id = document.Actors.Count - 1;
        if (id < 0 || !ReferenceEquals(document.Actors[id], actor)) id = document.Actors.IndexOf(actor);
        if (id < 0) throw new InvalidOperationException("Add the actor to the recording before registration.");
        var track = new Track(id);
        tracks.Add(actor, track);
        actor.Samples = track.View();
    }

    internal void Capture(DirectorReplayActorTrack actor, DirectorReplayActorSample sample)
    {
        EnsureWritable();
        tracks[actor].Capture(sample, definitions);
    }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (frozen) throw new InvalidOperationException("The recording has been frozen.");
    }

    internal void Freeze()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (frozen) return;
        foreach (var (actor, track) in tracks)
            if (track.Id >= document.Actors.Count || !ReferenceEquals(document.Actors[track.Id], actor))
                throw new InvalidOperationException("Actor order changed during recording.");
        foreach (var (actor, track) in tracks) actor.Samples = track.View();
        frozen = true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var track in tracks.Values) track.Dispose();
        tracks.Clear();
        definitions.Clear();
    }

    private sealed class Track(int id) : IDisposable
    {
        internal int Id => id;
        private readonly List<ReplayCapturePage> pages = new();
        // Normal capture and server recovery arrive in time order. Allocate the
        // logical-to-physical index only for a late insertion into existing data.
        private List<int>? order;
        private int count;
        private bool disposed;

        private int Physical(int logical) => order is null ? logical : order[logical];

        private ReplayCaptureTime TimeAt(int logical)
        {
            int index = Physical(logical);
            return pages[index / ReplayCapturePage.Capacity].TimeAt(index % ReplayCapturePage.Capacity);
        }

        internal void Capture(DirectorReplayActorSample sample, ReplayCaptureDefinitions definitions)
        {
            var time = new ReplayCaptureTime(sample.TimeSeconds);
            int position = count;
            if (count > 0 && TimeAt(count - 1).CompareTo(time) >= 0)
            {
                position = Search(time.Seconds, false);
                if (TimeAt(position).CompareTo(time) == 0)
                {
                    int original = Physical(position);
                    pages[original / ReplayCapturePage.Capacity].Write(original % ReplayCapturePage.Capacity, time, sample, definitions);
                    return;
                }
                order ??= new List<int>(Enumerable.Range(0, count));
            }
            int local = count % ReplayCapturePage.Capacity;
            if (local == 0) pages.Add(new ReplayCapturePage());
            pages[^1].Write(local, time, sample, definitions);
            order?.Insert(position, count);
            count++;
        }

        internal DirectorReplayList<DirectorReplayActorSample> View() => new(count, Read, Search);

        private DirectorReplayActorSample Read(int logical)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            int index = Physical(logical);
            return pages[index / ReplayCapturePage.Capacity].Read(index % ReplayCapturePage.Capacity);
        }

        private int Search(double seconds, bool inclusive)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            int low = 0, high = count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                double at = TimeAt(mid).Seconds;
                if (inclusive ? at <= seconds : at < seconds) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        public void Dispose()
        {
            disposed = true;
            foreach (var page in pages) page.Dispose();
            pages.Clear();
            order = null;
        }
    }

    // Run on the normalized save snapshot. Normalization can remove empty
    // tracks, join lifetimes and repair short gaps in the animation capture.
    internal static void BuildActorEvents(DirectorReplayDocument document, CancellationToken token = default)
        => document.ActorEvents = CreateActorEvents(document, token);

    internal static DirectorReplayList<ReplayActorEvent> CreateActorEvents(DirectorReplayDocument document, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var events = new DirectorReplayList<ReplayActorEvent>();
        var previousLayers = new HashSet<(string Code, string StateCode)>();
        var layers = new HashSet<(string Code, string StateCode)>();
        for (int id = 0; id < document.Actors.Count; id++)
        {
            token.ThrowIfCancellationRequested();
            var actor = document.Actors[id];
            void Add(double time, ReplayActorEventKind kind, int slot = -1, string code = "", string stateCode = "")
                => events.Add(new ReplayActorEvent
                {
                    TimeSeconds = time, TrackId = id, Kind = kind, Slot = slot, Code = code, StateCode = stateCode
                });

            void Slots(double time, ReplayActorEventKind kind, List<byte[]>? previous, List<byte[]> current)
            {
                int oldCount = previous?.Count ?? 0;
                for (int i = 0; i < Math.Max(oldCount, current.Count); i++)
                {
                    byte[]? before = i < oldCount ? previous![i] : null;
                    byte[]? after = i < current.Count ? current[i] : null;
                    if (!before.AsSpan().SequenceEqual(after)) Add(time, kind, i);
                }
            }

            foreach (var lifetime in actor.Lifetimes)
            {
                Add(lifetime.StartSeconds, ReplayActorEventKind.Spawn);
                if (lifetime.EndedByDespawn) Add(lifetime.EndSeconds, ReplayActorEventKind.Despawn);
            }

            int nextLifetime = 0;
            DirectorReplayActorSample? previous = null;
            previousLayers.Clear();
            foreach (var sample in actor.Samples)
            {
                token.ThrowIfCancellationRequested();
                double time = sample.TimeSeconds;
                if (previous is null && actor.Lifetimes.Count == 0) Add(time, ReplayActorEventKind.Spawn);
                while (nextLifetime < actor.Lifetimes.Count && actor.Lifetimes[nextLifetime].StartSeconds <= time)
                {
                    nextLifetime++;
                    previous = null;
                    previousLayers.Clear();
                }
                layers.Clear();
                foreach (var state in sample.AnimationStates)
                    if (state.IsActive || state.IsRunning || state.EasingFactor > 0.0001f || state.BlendedWeight > 0.0001f)
                        layers.Add((state.Code, state.StateCode));
                if (sample.AnimationStates.Count == 0)
                    foreach (var code in sample.Animations) layers.Add((code, code));
                foreach (var layer in previousLayers)
                    if (!layers.Contains(layer)) Add(time, ReplayActorEventKind.AnimationStop, -1, layer.Code, layer.StateCode);
                foreach (var layer in layers)
                    if (!previousLayers.Contains(layer)) Add(time, ReplayActorEventKind.AnimationStart, -1, layer.Code, layer.StateCode);
                (previousLayers, layers) = (layers, previousLayers);

                if (!sample.RightHandItem.AsSpan().SequenceEqual(previous?.RightHandItem))
                    Add(time, ReplayActorEventKind.RightHand);
                if (!sample.LeftHandItem.AsSpan().SequenceEqual(previous?.LeftHandItem))
                    Add(time, ReplayActorEventKind.LeftHand);
                Slots(time, ReplayActorEventKind.Equipment, previous?.EquipmentItems, sample.EquipmentItems);
                Slots(time, ReplayActorEventKind.Backpack, previous?.BackpackItems, sample.BackpackItems);
                previous = sample;
            }
        }

        events.Sort(static (a, b) =>
        {
            int c = a.TimeSeconds.CompareTo(b.TimeSeconds);
            if (c == 0) c = a.TrackId.CompareTo(b.TrackId);
            if (c == 0) c = Priority(a.Kind).CompareTo(Priority(b.Kind));
            if (c == 0) c = a.Slot.CompareTo(b.Slot);
            if (c == 0) c = string.CompareOrdinal(a.Code, b.Code);
            return c != 0 ? c : string.CompareOrdinal(a.StateCode, b.StateCode);
        });
        token.ThrowIfCancellationRequested();
        return events;
    }

    private static int Priority(ReplayActorEventKind kind) => kind switch
    {
        ReplayActorEventKind.Spawn => -2,
        ReplayActorEventKind.AnimationStop => -1,
        ReplayActorEventKind.Despawn => int.MaxValue,
        _ => (int)kind
    };
}
