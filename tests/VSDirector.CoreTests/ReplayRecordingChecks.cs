using System.Text.Json;
using VSDirector.Data;

internal static class ReplayRecordingChecks
{
    internal static void Run()
    {
        CaptureRoundTrip();
        EventBoundaries();
        AnimationPairing();
    }

    private static void CaptureRoundTrip()
    {
        var actor = new DirectorReplayActorTrack { ActorKey = "capture" };
        var second = new DirectorReplayActorTrack { ActorKey = "other" };
        var doc = new DirectorReplayDocument { Actors = [actor, second] };
        using var recording = new ReplayRecordingSession(doc);
        recording.Register(second);
        recording.Register(actor);
        var expected = new SortedDictionary<double, string>();
        var pose = new DirectorReplayActorSample
        {
            X = double.Epsilon, Y = Math.BitIncrement(123456d), Z = -0d, Dimension = -7,
            Yaw = .1f, Pitch = -.2f, Roll = .3f, HeadYaw = .4f, HeadPitch = -.5f, BodyYaw = .6f,
            HasThirdPersonPose = true, ThirdPersonBodyYaw = .7f, ThirdPersonHeadYaw = .8f, ThirdPersonHeadPitch = .9f,
            HasMotion = true, MotionX = Math.PI, MotionY = Math.E, MotionZ = -0d,
            HasRenderState = true, OnGround = true, FeetInLiquid = true, Swimming = true, ClimbingOnFace = "north",
            LocalEyePosX = 1.1d, LocalEyePosY = 1.2d, LocalEyePosZ = 1.3d, SelectionBoxY2 = 1.4f, CollisionBoxY2 = 1.5f,
            HasItemRenderState = true, ItemRenderElapsedMilliseconds = long.MaxValue, ItemTouchGroundAgeMilliseconds = 42,
            ItemScaleRandom = .11f, ItemYawRandom = .12f, ItemRenderXAngle = .13f, ItemRenderYAngle = .14f,
            ItemRenderZAngle = .15f, ItemRenderAccumulator = .16f, HasAgentState = true, BodyYawServer = .17f,
            HasPlayerState = true, HasPlayerPostureState = true, CanStandUp = false, Controls = -17, ServerControls = 21,
            HandUse = 22, ServerHandUse = 23, WalkYaw = .18f, WalkPitch = .19f,
            RightHandItem = [1, 2], LeftHandItem = [3], EquipmentItems = [[1, 2], [], [3]], BackpackItems = [[3]],
            Animations = ["walk", "independent-code"],
            AnimationStates = [new()
            {
                Code = "walk", StateCode = "move", Progress = .2f, AnimationSpeed = .3f, EasingFactor = .4f,
                BlendedWeight = .5f, Iterations = 3, IsActive = false, IsRunning = false, NowPlaying = true,
                ShouldRewind = true, ShouldPlayTillEnd = true, Weight = .6f, EaseInSpeed = .7f, EaseOutSpeed = .8f,
                BlendMode = 2, ElementWeights = new() { ["head"] = -0f, ["arm"] = .6f },
                ElementBlendModes = new() { ["head"] = 2, ["arm"] = 3 }
            }]
        };
        void Capture(double time)
        {
            pose.TimeSeconds = time;
            expected[time] = JsonSerializer.Serialize(pose);
            recording.Capture(actor, pose);
        }
        var state = pose.AnimationStates[0];
        for (int i = 0; i < 140; i++)
        {
            state.Progress = i / 140f;
            state.RecordedFrame = i == 0 ? null : i * 2.5f;
            state.AnimationSpeed = MathF.BitIncrement(i / 10f);
            Capture(i);
        }
        recording.Capture(second, pose);
        Require(recording.AnimationDefinitionCount == 1 && recording.ItemDefinitionCount == 2,
            "Repeated definitions were retained per frame, slot or actor.");
        pose.AnimationStates.Add(state.DeepClone());
        pose.AnimationStates[1].ElementWeights["head"] = 0f;
        Capture(63);
        Capture(65);
        pose.AnimationStates[1].ElementBlendModes = new() { ["arm"] = 3, ["head"] = 2 };
        Capture(62);
        Require(recording.AnimationDefinitionCount == 3, "Animation map order or signed zero was lost.");
        pose.AnimationStates.Clear();
        Capture(65);
        Capture(66.5);
        Capture(Math.BitIncrement(66.5));
        pose.RightHandItem[0] = 9;
        pose.EquipmentItems[0][0] = 8;
        pose.BackpackItems.Clear();
        pose.Animations.Clear();
        state.ElementWeights.Clear();
        Capture(66.5);
        pose.EquipmentItems.Clear();
        pose.RightHandItem[0] = 10;
        recording.Freeze();
        recording.Freeze();
        Require(actor.Samples.IsReadOnly && actor.Samples.Count == expected.Count, "Frozen sample count differs.");
        int index = 0;
        foreach (var (time, serialized) in expected)
        {
            Require(DirectorReplayTimeSearch.LowerBound(actor.Samples, time, s => s.TimeSeconds) == index,
                "Indexed capture time differs.");
            Require(JsonSerializer.Serialize(actor.Samples[index++]) == serialized, $"Captured fields differ at {time:R}.");
        }
        var edited = actor.Samples[1];
        edited.AnimationStates[0].ElementWeights["head"] = 9;
        edited.EquipmentItems[0][0] = 11;
        Require(JsonSerializer.Serialize(actor.Samples[1]) == expected[1]
            && JsonSerializer.Serialize(second.Samples[0]) == expected[139], "A reader mutated retained capture data.");
        try { recording.Capture(actor, pose); throw new Exception("Frozen capture remained writable."); }
        catch (InvalidOperationException) { }
        recording.Dispose();
        recording.Dispose();
        try { _ = actor.Samples[0]; throw new Exception("A view read a returned pool buffer."); }
        catch (ObjectDisposedException) { }
    }

    private static void AnimationPairing()
    {
        static DirectorReplayAnimationSample Layer(string code, string key, float weight) => new()
        {
            Code = code, StateCode = key, Weight = weight, ElementWeights = new() { ["arm"] = weight },
            ElementBlendModes = new() { ["arm"] = 2 }
        };
        var left = new DirectorReplayActorSample { AnimationStates = [Layer("Run", "legs", 1), Layer("RUN", "arms", 2)] };
        var right = new DirectorReplayActorSample { TimeSeconds = 1, AnimationStates = [Layer("run", "arms", 4), Layer("Run", "legs", 5)] };
        var actor = new DirectorReplayActorTrack { Samples = new() { left, right } };
        var result = new DirectorReplayActorSample();
        void Sample() => DirectorReplayMath.TrySample(actor, .25, result);
        Sample();
        Require(result.Animations.SequenceEqual(["Run"]) && result.AnimationStates.Count == 2
            && result.AnimationStates[0].Weight == 2 && result.AnimationStates[1].Weight == 2.5f,
            "Reordered layers with the same code crossed identities.");
        result.AnimationStates[0].ElementWeights["arm"] = 15;
        for (int i = 0; i < 200; i++) Sample();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) Sample();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated < 1024 && left.AnimationStates[0].ElementWeights["arm"] == 1,
            $"Stable playback layers allocated {allocated} bytes or changed a source mask.");

        right.AnimationStates[0] = Layer("jump", "full", 1);
        Sample();
        Require(result.AnimationStates.Count == 3 && result.Animations.SequenceEqual(["Run", "jump"])
            && result.AnimationStates[1].EasingFactor == .75f && result.AnimationStates[2].EasingFactor == .25f,
            "A partial match leaked into the crossfade.");
        left.AnimationStates = Enumerable.Range(0, 150).Select(i => Layer($"layer{i}", "pose", i)).ToList();
        right.AnimationStates = left.AnimationStates.AsEnumerable().Reverse().ToList();
        Sample();
        Require(result.Animations.Count == 150 && result.AnimationStates[149].Weight == 149,
            "A large modded animation stack was truncated.");
    }

    private static void EventBoundaries()
    {
        var first = new DirectorReplayActorTrack
        {
            ActorKey = "z", Lifetimes = [new() { StartSeconds = 0, EndSeconds = 2, EndedByDespawn = true },
                new() { StartSeconds = 4, EndSeconds = 5 }]
        };
        var second = new DirectorReplayActorTrack { ActorKey = "a" };
        var doc = new DirectorReplayDocument { Actors = [first, second] };
        using var recording = new ReplayRecordingSession(doc);
        recording.Register(second);
        recording.Register(first);
        var sample = new DirectorReplayActorSample
        {
            RightHandItem = [4], EquipmentItems = [[], [2]],
            AnimationStates = [new() { Code = "walk", StateCode = "legs" }]
        };
        recording.Capture(first, sample);
        sample.TimeSeconds = 1;
        sample.AnimationStates[0].Progress = .5f;
        recording.Capture(first, sample);
        sample.TimeSeconds = 2;
        sample.AnimationStates[0].IsActive = sample.AnimationStates[0].IsRunning = false;
        sample.AnimationStates[0].EasingFactor = sample.AnimationStates[0].BlendedWeight = 0f;
        sample.EquipmentItems.Clear();
        sample.RightHandItem = [];
        sample.LeftHandItem = [4];
        sample.BackpackItems = [[7]];
        recording.Capture(first, sample);
        sample.TimeSeconds = 4;
        recording.Capture(first, sample);
        recording.Capture(second, new() { TimeSeconds = .5d, Animations = ["idle"] });
        recording.Freeze();
        ReplayRecordingSession.BuildActorEvents(doc);
        var events = doc.ActorEvents;
        Require(events.Count == 15 && events.Select(e => e.TimeSeconds).SequenceEqual(events.Select(e => e.TimeSeconds).Order()),
            "Actor events were duplicated, skipped or unordered.");
        Require(events.Count(e => e.Kind == ReplayActorEventKind.Spawn) == 3
            && events.Single(e => e.Kind == ReplayActorEventKind.Despawn).TimeSeconds == 2,
            "A lifetime end was mistaken for a despawn.");
        Require(events.Single(e => e.Kind == ReplayActorEventKind.AnimationStart && e.Code == "idle").TrackId == 1
            && events.Single(e => e.Kind == ReplayActorEventKind.AnimationStop).StateCode == "legs"
            && events.All(e => e.TimeSeconds != 1), "Animation timing, track IDs or layer identity differ.");
        Require(events.Count(e => e.Kind == ReplayActorEventKind.Equipment && e.Slot == 1) == 2
            && events.Count(e => e.Kind == ReplayActorEventKind.Backpack && e.Slot == 0) == 2
            && events.Count(e => e.Kind == ReplayActorEventKind.RightHand) == 2
            && events.Count(e => e.Kind == ReplayActorEventKind.LeftHand) == 2, "Inventory event boundaries differ.");
        try
        {
            ReplayRecordingSession.BuildActorEvents(doc, new CancellationToken(true));
            throw new Exception("Cancelled event indexing succeeded.");
        }
        catch (OperationCanceledException) { }
        Require(ReferenceEquals(events, doc.ActorEvents), "Cancelled indexing published partial events.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
