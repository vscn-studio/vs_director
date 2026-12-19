using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayCaptureChecks
{
    private sealed class TestEntity : Entity { }

    internal static void Run()
    {
        Assembly assembly = typeof(VSDirectorModSystem).Assembly;
        Type managerType = assembly.GetType("VSDirector.Replay.DirectorReplayManager", true)!;
        CheckWorldLoops(managerType);
        CheckSnapshots(managerType);
        CheckScheduledCheckpoints(managerType);
        DirectorReplayCandidateChecks.Run(managerType);
        object manager = RuntimeHelpers.GetUninitializedObject(managerType);
        void Set(string field, object? value) => AccessTools.Field(managerType, field).SetValue(manager, value);
        Set("captureItemBytes", new MemoryStream(1024));
        var serialize = AccessTools.Method(managerType, "SerializeCaptureItem")
            .CreateDelegate<System.Func<ItemStack?, byte[]?, byte[]>>(manager);
        var inventory = AccessTools.Method(managerType, "SerializeCaptureInventory")
            .CreateDelegate<System.Func<IInventory?, List<byte[]>?, List<byte[]>>>(manager);
        var stack = new ItemStack(new Item { ItemId = 42, Code = new AssetLocation("game:capture-probe") }, 3);
        stack.Attributes.SetString("quality", "initial");
        byte[] initial = serialize(stack, null);
        Check(initial.SequenceEqual(stack.ToBytes()), "Scratch serialization changed the native item payload");
        Check(ReferenceEquals(initial, serialize(stack, initial)), "Unchanged item bytes were allocated again");
        stack.Attributes.SetString("quality", "changed-in-place");
        byte[] changed = serialize(stack, initial);
        Check(!ReferenceEquals(initial, changed) && changed.SequenceEqual(stack.ToBytes()), "In-place attributes were missed");
        stack.StackSize++;
        Check(!ReferenceEquals(changed, serialize(stack, changed)), "Quantity change was missed");
        Check(serialize(null, initial).Length == 0, "Removed item remained visible");

        var slots = new InventoryGeneric(16, "capture-probe", null!);
        slots[0].Itemstack = stack;
        List<byte[]> first = inventory(slots, null);
        Check(ReferenceEquals(first, inventory(slots, first)), "Unchanged inventory list was allocated again");
        byte[] preserved = first[0].ToArray();
        stack.Attributes.SetInt("wear", 1);
        List<byte[]> second = inventory(slots, first);
        Check(!ReferenceEquals(first, second) && first[0].SequenceEqual(preserved), "Capture mutated an earlier inventory frame");
        Check(ReferenceEquals(first[1], second[1]), "Unchanged inventory slot was copied");
        slots[0].Itemstack = null;
        Check(inventory(slots, second)[0].Length == 0, "Empty inventory slot retained its old item");
        Check(inventory(null, null).Count == 0, "Missing inventory was not empty");
        var smaller = new InventoryGeneric(1, "capture-probe-small", null!);
        Check(inventory(smaller, second).Count == 1, "Inventory resize retained stale slots");

        const int iterations = 10000;
        byte[] stable = serialize(stack, null);
        for (int i = 0; i < 1000; i++) serialize(stack, stable);
        long allocation = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++) serialize(stack, stable);
        double optimizedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long optimized = GC.GetAllocatedBytesForCurrentThread() - allocation;
        allocation = GC.GetAllocatedBytesForCurrentThread();
        started = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++) GC.KeepAlive(stack.ToBytes());
        double originalMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long original = GC.GetAllocatedBytesForCurrentThread() - allocation;
        Check(optimized < original / 2, "Scratch item serialization did not reduce allocations");
        Console.WriteLine($"PASS native item capture, in-place attributes, immutable inventory sharing. {iterations} unchanged items allocated {optimized} vs {original} bytes, {optimizedMs:F2} vs {originalMs:F2} ms");

        // Patch the actual native method and drain more packets than its queue
        // retains. This also verifies Harmony's typed prefix binding.
        Type runtime = assembly.GetType("VSDirector.Replay.DirectorReplayRuntime", true)!;
        PropertyInfo owner = AccessTools.Property(runtime, "Manager");
        object? oldOwner = owner.GetValue(null);
        Type patch = assembly.GetType("VSDirector.Replay.ReplayServerMotionCapturePatch", true)!;
        var harmony = new Harmony("vsdirector.capture-probe");
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        game.InWorldStopwatch = Stopwatch.StartNew();
        Set("game", game);
        Set("recording", new DirectorReplayDocument());
        Type clockType = AccessTools.Field(managerType, "captureClock").FieldType;
        object clock = Activator.CreateInstance(clockType, true)!;
        Set("captureClock", clock);
        AccessTools.Method(clockType, "Reset").Invoke(clock, [0L]);
        FieldInfo capturesField = AccessTools.Field(managerType, "serverMotionCaptures");
        var captures = (IDictionary)Activator.CreateInstance(capturesField.FieldType)!;
        Set("serverMotionCaptures", captures);
        var entity = new TestEntity { EntityId = 22 };
        Type captureType = capturesField.FieldType.GenericTypeArguments[1];
        object capture = Activator.CreateInstance(captureType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [entity], null)!;
        captures[entity.EntityId] = capture;
        var behavior = (EntityBehaviorInterpolatePosition)RuntimeHelpers.GetUninitializedObject(typeof(EntityBehaviorInterpolatePosition));
        AccessTools.Field(typeof(EntityBehavior), "entity").SetValue(behavior, entity);
        behavior.positionQueue = new();
        int Count()
        {
            object? buffer = AccessTools.Field(captureType, "Buffer").GetValue(capture);
            return buffer is null ? 0 : (int)AccessTools.Property(buffer.GetType(), "Count").GetValue(buffer)!;
        }
        void Receive(int tick, bool teleport = false)
        {
            entity.Attributes.SetInt("tick", tick);
            entity.Attributes.SetInt("tickDiff", 1);
            entity.Pos.SetPos(tick, 20, tick % 3);
            EnumHandling handling = EnumHandling.PassThrough;
            behavior.OnReceivedServerPos(teleport, ref handling);
        }
        try
        {
            harmony.CreateClassProcessor(patch).Patch();
            owner.SetValue(null, manager);
            for (int i = 1; i <= 30; i++) Receive(i);
            Check(Count() == 30 && behavior.queueCount < 30, "Native interpolation dropped positions before capture could retain them");
            Set("recordingPaused", true);
            Receive(31);
            Check(Count() == 30, "Paused recording retained native packets");
            Set("recordingPaused", false);
            captures.Clear();
            Receive(32);
            Check(Count() == 30, "Unselected actor created a recording buffer");
            captures[entity.EntityId] = capture;
            Set("recording", null);
            Receive(33);
            Check(Count() == 30, "Stopped recording retained native packets");
            Set("recording", new DirectorReplayDocument());
            owner.SetValue(null, null);
            Receive(34);
            Check(Count() == 30, "Capture ran without the active recording owner");
            Console.WriteLine("PASS actual native server-position Harmony hook retains queued motion, respects pause, stop, actor selection and active ownership");
        }
        finally
        {
            owner.SetValue(null, oldOwner);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckWorldLoops(Type managerType)
    {
        var manager = RuntimeHelpers.GetUninitializedObject(managerType);
        var createLoop = AccessTools.Method(managerType, "CreateSuppressedWorldLoop")
            .CreateDelegate<System.Func<SoundParams, ILoadedSound?>>(manager);
        var sound = new SoundParams(new AssetLocation("game:sounds/creature/beemob.ogg")) { ShouldLoop = true };
        sound.Position.Set(1.5f, 2.8f, 3.5f);
        Check(createLoop(sound) is null, "Live block entity audio was intercepted outside playback");
        var doc = new DirectorReplayDocument();
        doc.WorldSnapshot.Chunks.Add(new() { ChunkX = 0, ChunkY = 0, ChunkZ = 0 });
        doc.WorldSnapshot.BlockEntities.Add(new() { X = 1, Y = 2, Z = 3, ClassName = "probe" });
        Type worldType = managerType.Assembly.GetType("VSDirector.Replay.DirectorReplayWorldPlayback", true)!;
        using var world = (IDisposable)Activator.CreateInstance(worldType, null, null, doc,
            (Action<bool>)(_ => { }), (System.Func<bool>)(() => false))!;
        var field = AccessTools.Field(managerType, "playback");
        var ctor = field.FieldType.GetConstructors().Single();
        var bindings = Activator.CreateInstance(ctor.GetParameters()[4].ParameterType);
        var active = ctor.Invoke([doc, "", false, null, bindings, world, 0f, 0f, 0f, 0f, 1f, null]);
        field.SetValue(manager, active);
        var session = AccessTools.Property(active.GetType(), "WorldLoops").GetValue(active)!;
        FieldInfo timeline = AccessTools.Field(session.GetType(), "TimelineLoad");
        timeline.SetValue(session, sound);
        Check(createLoop(sound) is null, "Recorded timeline sound was suppressed");
        timeline.SetValue(session, null);
        sound.ShouldLoop = false;
        Check(createLoop(sound) is null, "One-shot sound was intercepted");
        sound.ShouldLoop = true;
        sound.RelativePosition = true;
        Check(createLoop(sound) is null, "Relative sound was intercepted");
        sound.RelativePosition = false;
        sound.Position.X = 4.5f;
        Check(createLoop(sound) is null, "Sound outside recorded block entities was intercepted");
        sound.Position.X = 1.5f;
        using var loop = createLoop(sound) ?? throw new InvalidOperationException("Duplicate block loop used native audio");
        loop.Start();
        Check(loop.IsReady && loop.IsPlaying && !loop.HasStopped, "Block entity would repeatedly load its loop");
        loop.Pause();
        Check(loop.IsPaused && !loop.IsPlaying, "Loop pause state lost");
        loop.Start();
        loop.FadeOut(.2f, s => s.Stop());
        Check(loop.HasStopped, "Loop cleanup callback lost");
        loop.Start();
        AccessTools.Field(session.GetType(), "Closed").SetValue(session, true);
        Check(loop.IsDisposed && !loop.IsPlaying && createLoop(sound) is null, "World loop survived playback");
        Console.WriteLine("PASS duplicate replay block loops skip native audio and preserve timeline, relative and live sounds");
    }

    private static void CheckScheduledCheckpoints(Type managerType)
    {
        var manager = RuntimeHelpers.GetUninitializedObject(managerType);
        foreach (string fieldName in new[] { "replayActorSchedulingRequests", "scheduledReplayAnimationUpdates" })
        {
            var field = AccessTools.Field(managerType, fieldName);
            field.SetValue(manager, Activator.CreateInstance(field.FieldType));
        }
        var track = new DirectorReplayActorTrack
        {
            Lifetimes = [new() { EndSeconds = 5 }],
            Samples = new() { new() { Dimension = 1 } },
            States = new() { new() { TimeSeconds = 0 }, new() { TimeSeconds = 2 } }
        };
        var bindingType = AccessTools.Inner(managerType, "ActorBinding");
        var binding = Activator.CreateInstance(bindingType, [track, new EntityPlayer(),
            new DirectorReplayActorSample(), Array.Empty<byte>(), false, false, null, true, null, false, null, null])!;
        var playbackType = AccessTools.Inner(managerType, "Playback");
        var playback = RuntimeHelpers.GetUninitializedObject(playbackType);
        var fieldBindings = AccessTools.Field(playbackType, "<Bindings>k__BackingField");
        var bindings = (IList)Activator.CreateInstance(fieldBindings.FieldType)!;
        bindings.Add(binding);
        fieldBindings.SetValue(playback, bindings);
        var schedule = AccessTools.Method(managerType, "PrepareDedicatedAnimationSchedule");
        object? Scheduled(long frame, double time, bool full, bool reset)
        {
            AccessTools.Property(playbackType, "TimeSeconds").SetValue(playback, time);
            schedule.Invoke(manager, [playback, frame, 0, reset, full, 0d, 0d, 0, 100d]);
            return AccessTools.Property(bindingType, "ScheduledState").GetValue(binding);
        }
        Check(Scheduled(1, 3, false, false) is null, "Culled actor loaded a checkpoint.");
        Check(Scheduled(2, 3, true, false) == track.States[1], "Full sampling lost the current checkpoint.");
        AccessTools.Property(bindingType, "FullStateRestorePending").SetValue(binding, false);
        AccessTools.Property(bindingType, "LastAppliedState").SetValue(binding, track.States[1]);
        Check(Scheduled(3, 1, true, true) == track.States[0], "Rewind reused a future checkpoint.");
        Check(Scheduled(4, 6, true, true) is null, "Actor outside its lifetime loaded a checkpoint.");
        Console.WriteLine("PASS dedicated culling, full actor sampling and checkpoint selection after seek");
    }

    private sealed class SnapshotEntity : Entity
    {
        public byte[] Payload = new byte[4096];
        public Action? Nested;
        public override void ToBytes(BinaryWriter writer, bool forClient)
        {
            writer.Write(EntityId);
            Nested?.Invoke();
            writer.Write(Payload);
        }
    }

    private sealed class SnapshotBlock : BlockEntity
    {
        public int Value;
        public override void ToTreeAttributes(Vintagestory.API.Datastructures.ITreeAttribute tree)
            => tree.SetInt("value", Value);
    }

    private static void CheckSnapshots(Type managerType)
    {
        var serialization = managerType.Assembly.GetType("VSDirector.Replay.DirectorReplaySerialization")!;
        var block = new SnapshotBlock { Value = 42 };
        var saveBlock = AccessTools.Method(serialization, "SerializeBlockEntity").CreateDelegate<System.Func<BlockEntity, byte[]>>();
        var match = AccessTools.Method(serialization, "MatchesBlockEntity").CreateDelegate<System.Func<BlockEntity, byte[], bool>>();
        var baseline = saveBlock(block);
        Check(match(block, baseline) && !match(block, []), "Block scan missed an empty baseline");
        block.Value++;
        Check(!match(block, baseline) && match(block, saveBlock(block)), "Block scan lost an in-place edit");
        var serialize = AccessTools.Method(serialization, "SerializeEntity")
            .CreateDelegate<System.Func<Entity, long, bool, byte[]>>();
        var entity = new SnapshotEntity { EntityId = 12 };
        var inner = new SnapshotEntity { EntityId = 55, Payload = [3] };
        entity.Nested = () =>
        {
            byte[] nested = serialize(inner, 456, true);
            Check(nested.Length == 9 && BitConverter.ToInt64(nested) == 456 && nested[8] == 3, "Nested checkpoint changed");
        };
        byte[] saved = serialize(entity, 123, true);
        entity.Nested = () => throw new InvalidDataException();
        try { serialize(entity, 987, true); throw new Exception("Missing capture exception"); }
        catch (InvalidDataException) { }
        entity.Nested = null;
        entity.Payload[0] = 9;
        Check(entity.EntityId == 12 && inner.EntityId == 55 && saved.Length == 4104
            && BitConverter.ToInt64(saved) == 123 && saved[8] == 0 && serialize(entity, 123, true)[8] == 9,
            "A checkpoint leaked ID, nested bytes or mutable storage");
        var renderer = RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.GameContent.EntityItemRenderer));
        var apply = AccessTools.Method(managerType, "ApplyReplayItemRenderState", [typeof(object), typeof(Entity), typeof(DirectorReplayActorSample)])
            .CreateDelegate<Action<object, Entity, DirectorReplayActorSample>>();
        var pose = new DirectorReplayActorSample { ItemRenderElapsedMilliseconds = 123, ItemTouchGroundAgeMilliseconds = 26,
            ItemRenderXAngle = .1f, ItemRenderYAngle = .2f, ItemRenderZAngle = .3f, ItemScaleRandom = 5, ItemYawRandom = 7, ItemRenderAccumulator = 2 };
        entity.Pos.SetPos(10, 20, 30);
        apply(renderer, entity, pose);
        T Read<T>(string field) => (T)AccessTools.Field(renderer.GetType(), field).GetValue(renderer)!;
        Check(Read<long>("touchGroundMS") == 97 && Read<float>("scaleRand") == 5 && Read<float>("yRotRand") == 7
            && Read<float>("xangle") == .1f && Read<float>("yangle") == .2f && Read<float>("zangle") == .3f
            && Read<float>("accum") == 2 && Read<Vintagestory.API.MathTools.Vec3d>("lerpedPos").Y == 20, "Item pose changed");
        var manager = RuntimeHelpers.GetUninitializedObject(managerType);
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((m, _) => m.Name == "get_ElapsedMilliseconds"
            ? 123L : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((m, _) => m.Name == "get_World"
            ? world : ProbeDispatchProxy.DefaultValue(m.ReturnType));
        var item = new EntityItem { EntityId = 17 };
        AccessTools.Field(typeof(ClientMain), "EntityRenderers").SetValue(game,
            new Dictionary<long, EntityRenderer> { [17] = (EntityRenderer)renderer });
        AccessTools.Field(managerType, "game").SetValue(manager, game);
        AccessTools.Field(managerType, "capi").SetValue(manager, api);
        var captured = new DirectorReplayActorSample();
        AccessTools.Method(managerType, "CaptureItemRenderState").Invoke(manager, [item, captured]);
        Check(captured.HasItemRenderState && captured.ItemTouchGroundAgeMilliseconds == 26
            && captured.ItemScaleRandom == 5 && captured.ItemYawRandom == 7 && captured.ItemRenderAccumulator == 2
            && captured.ItemRenderXAngle == .1f && captured.ItemRenderYAngle == .2f && captured.ItemRenderZAngle == .3f,
            "Item capture lost a field during playback round-trip");
        void Measure(string name, Action action)
        {
            for (int i = 0; i < 1000; i++) action();
            long start = Stopwatch.GetTimestamp(), before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) action();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"PASS 10000 {name}, {bytes} bytes, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
        }
        Measure("4096-byte checkpoints", () => serialize(entity, 123, true));
        Measure("item render updates", () => apply(renderer, entity, pose));
    }
}
