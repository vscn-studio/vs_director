using System.Buffers;

namespace VSDirector.Data;

// Times are relative to the recording start. Keep the exact seconds for export
// and as a tie-breaker if two observations fall inside the same 100 ns tick.
internal readonly record struct ReplayCaptureTime(long Ticks, double Seconds) : IComparable<ReplayCaptureTime>
{
    internal ReplayCaptureTime(double seconds)
        : this(checked((long)Math.Round(seconds * TimeSpan.TicksPerSecond)), seconds) { }

    public int CompareTo(ReplayCaptureTime other)
    {
        int order = Ticks.CompareTo(other.Ticks);
        return order != 0 ? order : Seconds.CompareTo(other.Seconds);
    }
}

// One owner per recording. The dictionaries only retain private copies, never
// a game inventory, a scratch pose or an animation manager's mutable bone maps.
internal sealed class ReplayCaptureDefinitions
{
    private sealed class ItemComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);
        public int GetHashCode(byte[] bytes)
        {
            var hash = new HashCode();
            hash.AddBytes(bytes);
            return hash.ToHashCode();
        }
    }

    private readonly Dictionary<byte[], byte[]> items = new(new ItemComparer());
    private readonly Dictionary<AnimationKey, Animation> animations = new();
    internal int ItemCount => items.Count;
    internal int AnimationCount { get; private set; }

    internal byte[] Item(byte[] data, byte[]? previous)
    {
        if (data.Length == 0) return [];
        if (previous is not null && data.AsSpan().SequenceEqual(previous)) return previous;
        if (items.TryGetValue(data, out var found)) return found;
        byte[] copy = (byte[])data.Clone();
        items.Add(copy, copy);
        return copy;
    }

    internal byte[][] Slots(List<byte[]> slots, byte[][]? previous)
    {
        if (slots.Count == 0) return [];
        byte[][]? changed = previous?.Length == slots.Count ? null : new byte[slots.Count][];
        for (int i = 0; i < slots.Count; i++)
        {
            byte[]? old = previous is not null && i < previous.Length ? previous[i] : null;
            byte[] item = Item(slots[i], old);
            if (changed is null && !ReferenceEquals(old, item)) changed = (byte[][])previous!.Clone();
            if (changed is not null) changed[i] = item;
        }
        return changed ?? previous!;
    }

    internal readonly record struct AnimationKey(string Code, string StateCode, int BlendMode, int EaseIn, int EaseOut);

    internal sealed class Animation(AnimationKey key, DirectorReplayAnimationSample source, Animation? previous)
    {
        internal readonly Animation? Previous = previous;
        internal bool HasKey(AnimationKey candidate) => key.Equals(candidate);
        private readonly KeyValuePair<string, float>[] weights = source.ElementWeights.ToArray();
        private readonly KeyValuePair<string, int>[] modes = source.ElementBlendModes.ToArray();

        internal bool Matches(DirectorReplayAnimationSample state)
        {
            if (weights.Length != state.ElementWeights.Count || modes.Length != state.ElementBlendModes.Count)
                return false;
            int i = 0;
            foreach (var pair in state.ElementWeights)
            {
                var saved = weights[i++];
                if (pair.Key != saved.Key || BitConverter.SingleToInt32Bits(pair.Value) != BitConverter.SingleToInt32Bits(saved.Value))
                    return false;
            }
            i = 0;
            foreach (var pair in state.ElementBlendModes)
            {
                var saved = modes[i++];
                if (pair.Key != saved.Key || pair.Value != saved.Value) return false;
            }
            return true;
        }

        internal void Apply(DirectorReplayAnimationSample target)
        {
            target.Code = key.Code;
            target.StateCode = key.StateCode;
            target.BlendMode = key.BlendMode;
            target.EaseInSpeed = BitConverter.Int32BitsToSingle(key.EaseIn);
            target.EaseOutSpeed = BitConverter.Int32BitsToSingle(key.EaseOut);
            foreach (var pair in weights) target.ElementWeights.Add(pair.Key, pair.Value);
            foreach (var pair in modes) target.ElementBlendModes.Add(pair.Key, pair.Value);
        }
    }

    internal Animation Define(DirectorReplayAnimationSample state, Animation? last)
    {
        var key = new AnimationKey(state.Code, state.StateCode, state.BlendMode,
            BitConverter.SingleToInt32Bits(state.EaseInSpeed), BitConverter.SingleToInt32Bits(state.EaseOutSpeed));
        // Stable layers reuse the previous row's immutable definition. Check
        // the bone maps too, since mods can edit metadata in place.
        if (last is not null && last.HasKey(key) && last.Matches(state)) return last;
        animations.TryGetValue(key, out var head);
        for (var entry = head; entry is not null; entry = entry.Previous)
            if (entry.Matches(state)) return entry;
        AnimationCount++;
        return animations[key] = new Animation(key, state, head);
    }

    internal void Clear()
    {
        items.Clear();
        animations.Clear();
        AnimationCount = 0;
    }
}

// Fixed-size columns for time and poses, with a variable-length layer column.
// All input objects can be reused as soon as Write returns.
internal sealed class ReplayCapturePage : IDisposable
{
    internal const int Capacity = 64;
    private ReplayCaptureTime[] times = ArrayPool<ReplayCaptureTime>.Shared.Rent(Capacity);
    private ActorSample[] poses = ArrayPool<ActorSample>.Shared.Rent(Capacity);
    private Layer[] layers = [];
    private int count, layerCount;

    private readonly record struct Layer(ReplayCaptureDefinitions.Animation Definition,
        float Progress, float? RecordedFrame, float Speed, float Easing, float BlendedWeight,
        int Iterations, float Weight, bool Active, bool Running, bool Playing, bool Rewind, bool TillEnd)
    {
        internal DirectorReplayAnimationSample Materialize()
        {
            var state = new DirectorReplayAnimationSample
            {
                Progress = Progress, RecordedFrame = RecordedFrame, AnimationSpeed = Speed,
                EasingFactor = Easing, BlendedWeight = BlendedWeight, Iterations = Iterations,
                Weight = Weight, IsActive = Active, IsRunning = Running, NowPlaying = Playing,
                ShouldRewind = Rewind, ShouldPlayTillEnd = TillEnd
            };
            Definition.Apply(state);
            return state;
        }
    }

    private struct ActorSample
    {
        internal double X, Y, Z, MotionX, MotionY, MotionZ, LocalEyePosX, LocalEyePosY, LocalEyePosZ;
        internal long ItemRenderElapsedMilliseconds, ItemTouchGroundAgeMilliseconds;
        internal int Dimension, Controls, ServerControls, HandUse, ServerHandUse;
        internal int FirstLayer, LayerCount;
        internal float Yaw, Pitch, Roll, HeadYaw, HeadPitch, BodyYaw, BodyYawServer;
        internal float ThirdPersonBodyYaw, ThirdPersonHeadYaw, ThirdPersonHeadPitch;
        internal float SelectionBoxY2, CollisionBoxY2, WalkYaw, WalkPitch;
        internal float ItemScaleRandom, ItemYawRandom, ItemRenderXAngle, ItemRenderYAngle, ItemRenderZAngle, ItemRenderAccumulator;
        internal bool HasThirdPersonPose, HasMotion, HasRenderState, OnGround, FeetInLiquid, Swimming, HasItemRenderState;
        internal bool HasAgentState, HasPlayerState, HasPlayerPostureState, CanStandUp;
        internal string ClimbingOnFace;
        internal string[] Animations;
        internal byte[] RightHandItem, LeftHandItem;
        internal byte[][] EquipmentItems, BackpackItems;
    }

    internal ReplayCaptureTime TimeAt(int index) => times[index];

    internal void Write(int index, ReplayCaptureTime time, DirectorReplayActorSample s, ReplayCaptureDefinitions definitions)
    {
        ref ActorSample old = ref poses[index];
        int start = index == count ? layerCount : old.FirstLayer;
        int oldLength = index == count ? 0 : old.LayerCount;
        int length = s.AnimationStates.Count;
        ResizeLayers(index, start, oldLength, length);
        // A rented array can contain arbitrary data. Only consult previously written rows.
        ref readonly ActorSample last = ref poses[Math.Max(0, index - 1)];
        for (int i = 0; i < length; i++)
        {
            var state = s.AnimationStates[i];
            var previous = index > 0 && i < last.LayerCount ? layers[last.FirstLayer + i].Definition : null;
            layers[start + i] = new Layer(definitions.Define(state, previous), state.Progress, state.RecordedFrame,
                state.AnimationSpeed, state.EasingFactor, state.BlendedWeight, state.Iterations, state.Weight,
                state.IsActive, state.IsRunning, state.NowPlaying, state.ShouldRewind, state.ShouldPlayTillEnd);
        }
        times[index] = time;
        old = new ActorSample
        {
            X = s.X, Y = s.Y, Z = s.Z, Dimension = s.Dimension,
            Yaw = s.Yaw, Pitch = s.Pitch, Roll = s.Roll, HeadYaw = s.HeadYaw, HeadPitch = s.HeadPitch, BodyYaw = s.BodyYaw,
            HasThirdPersonPose = s.HasThirdPersonPose, ThirdPersonBodyYaw = s.ThirdPersonBodyYaw,
            ThirdPersonHeadYaw = s.ThirdPersonHeadYaw, ThirdPersonHeadPitch = s.ThirdPersonHeadPitch,
            HasMotion = s.HasMotion, MotionX = s.MotionX, MotionY = s.MotionY, MotionZ = s.MotionZ,
            HasRenderState = s.HasRenderState, OnGround = s.OnGround, FeetInLiquid = s.FeetInLiquid, Swimming = s.Swimming,
            ClimbingOnFace = s.ClimbingOnFace, LocalEyePosX = s.LocalEyePosX, LocalEyePosY = s.LocalEyePosY, LocalEyePosZ = s.LocalEyePosZ,
            SelectionBoxY2 = s.SelectionBoxY2, CollisionBoxY2 = s.CollisionBoxY2, HasItemRenderState = s.HasItemRenderState,
            ItemRenderElapsedMilliseconds = s.ItemRenderElapsedMilliseconds, ItemTouchGroundAgeMilliseconds = s.ItemTouchGroundAgeMilliseconds,
            ItemScaleRandom = s.ItemScaleRandom, ItemYawRandom = s.ItemYawRandom, ItemRenderXAngle = s.ItemRenderXAngle,
            ItemRenderYAngle = s.ItemRenderYAngle, ItemRenderZAngle = s.ItemRenderZAngle, ItemRenderAccumulator = s.ItemRenderAccumulator,
            HasAgentState = s.HasAgentState, BodyYawServer = s.BodyYawServer, HasPlayerState = s.HasPlayerState,
            HasPlayerPostureState = s.HasPlayerPostureState, CanStandUp = s.CanStandUp, Controls = s.Controls,
            ServerControls = s.ServerControls, HandUse = s.HandUse, ServerHandUse = s.ServerHandUse, WalkYaw = s.WalkYaw, WalkPitch = s.WalkPitch,
            FirstLayer = start, LayerCount = length,
            RightHandItem = definitions.Item(s.RightHandItem, index == 0 ? null : last.RightHandItem),
            LeftHandItem = definitions.Item(s.LeftHandItem, index == 0 ? null : last.LeftHandItem),
            EquipmentItems = definitions.Slots(s.EquipmentItems, index == 0 ? null : last.EquipmentItems),
            BackpackItems = definitions.Slots(s.BackpackItems, index == 0 ? null : last.BackpackItems),
            Animations = index > 0 && SameCodes(s.Animations, last.Animations) ? last.Animations : s.Animations.ToArray()
        };
        if (index == count) count++;
    }

    private static bool SameCodes(List<string> codes, string[] previous)
    {
        if (codes.Count != previous.Length) return false;
        for (int i = 0; i < previous.Length; i++) if (codes[i] != previous[i]) return false;
        return true;
    }

    private void ResizeLayers(int index, int start, int oldLength, int length)
    {
        int delta = length - oldLength;
        if (delta == 0) return;
        int required = checked(layerCount + delta);
        if (required > layers.Length)
        {
            var expanded = ArrayPool<Layer>.Shared.Rent(Math.Max(required, layers.Length * 2));
            layers.AsSpan(0, layerCount).CopyTo(expanded);
            if (layers.Length > 0) ArrayPool<Layer>.Shared.Return(layers, clearArray: true);
            layers = expanded;
        }
        // Replacing a backfilled timestamp can change the number of layers.
        if (index + 1 < count)
        {
            Array.Copy(layers, start + oldLength, layers, start + length, layerCount - start - oldLength);
            for (int i = index + 1; i < count; i++) poses[i].FirstLayer += delta;
        }
        if (delta < 0) Array.Clear(layers, required, -delta);
        layerCount = required;
    }

    internal DirectorReplayActorSample Read(int index)
    {
        ref readonly ActorSample p = ref poses[index];
        var sample = new DirectorReplayActorSample
        {
            TimeSeconds = times[index].Seconds, X = p.X, Y = p.Y, Z = p.Z, Dimension = p.Dimension,
            Yaw = p.Yaw, Pitch = p.Pitch, Roll = p.Roll, HeadYaw = p.HeadYaw, HeadPitch = p.HeadPitch, BodyYaw = p.BodyYaw,
            HasThirdPersonPose = p.HasThirdPersonPose, ThirdPersonBodyYaw = p.ThirdPersonBodyYaw,
            ThirdPersonHeadYaw = p.ThirdPersonHeadYaw, ThirdPersonHeadPitch = p.ThirdPersonHeadPitch,
            HasMotion = p.HasMotion, MotionX = p.MotionX, MotionY = p.MotionY, MotionZ = p.MotionZ,
            HasRenderState = p.HasRenderState, OnGround = p.OnGround, FeetInLiquid = p.FeetInLiquid, Swimming = p.Swimming,
            ClimbingOnFace = p.ClimbingOnFace, LocalEyePosX = p.LocalEyePosX, LocalEyePosY = p.LocalEyePosY, LocalEyePosZ = p.LocalEyePosZ,
            SelectionBoxY2 = p.SelectionBoxY2, CollisionBoxY2 = p.CollisionBoxY2, HasItemRenderState = p.HasItemRenderState,
            ItemRenderElapsedMilliseconds = p.ItemRenderElapsedMilliseconds, ItemTouchGroundAgeMilliseconds = p.ItemTouchGroundAgeMilliseconds,
            ItemScaleRandom = p.ItemScaleRandom, ItemYawRandom = p.ItemYawRandom, ItemRenderXAngle = p.ItemRenderXAngle,
            ItemRenderYAngle = p.ItemRenderYAngle, ItemRenderZAngle = p.ItemRenderZAngle, ItemRenderAccumulator = p.ItemRenderAccumulator,
            HasAgentState = p.HasAgentState, BodyYawServer = p.BodyYawServer, HasPlayerState = p.HasPlayerState,
            HasPlayerPostureState = p.HasPlayerPostureState, CanStandUp = p.CanStandUp, Controls = p.Controls,
            ServerControls = p.ServerControls, HandUse = p.HandUse, ServerHandUse = p.ServerHandUse, WalkYaw = p.WalkYaw, WalkPitch = p.WalkPitch,
            RightHandItem = Copy(p.RightHandItem), LeftHandItem = Copy(p.LeftHandItem)
        };
        foreach (var slot in p.EquipmentItems) sample.EquipmentItems.Add(Copy(slot));
        foreach (var slot in p.BackpackItems) sample.BackpackItems.Add(Copy(slot));
        sample.Animations.AddRange(p.Animations);
        sample.AnimationStates.EnsureCapacity(p.LayerCount);
        for (int i = 0; i < p.LayerCount; i++) sample.AnimationStates.Add(layers[p.FirstLayer + i].Materialize());
        return sample;
    }

    private static byte[] Copy(byte[] value) => value.Length == 0 ? [] : (byte[])value.Clone();

    public void Dispose()
    {
        if (times.Length == 0) return;
        ArrayPool<ReplayCaptureTime>.Shared.Return(times);
        ArrayPool<ActorSample>.Shared.Return(poses, clearArray: true);
        if (layers.Length > 0) ArrayPool<Layer>.Shared.Return(layers, clearArray: true);
        times = [];
        poses = [];
        layers = [];
    }
}
