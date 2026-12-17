using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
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
}
