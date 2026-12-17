using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayAnimationSnapshotChecks
{
    private sealed class TestEntity : Entity { }
    private delegate DirectorReplayActorSample Capture(Entity entity, double seconds);

    internal static void Run()
    {
        Type manager = typeof(VSDirectorModSystem).Assembly.GetType(
            "VSDirector.Replay.DirectorReplayManager", throwOnError: true)!;
        MethodInfo method = manager.GetMethod(
            "SortActiveAnimationSnapshot",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(manager.FullName, "SortActiveAnimationSnapshot");
        var sort = method.CreateDelegate<Action<KeyValuePair<string, AnimationMetaData>[], int>>();

        var entries = new KeyValuePair<string, AnimationMetaData>[]
        {
            new("z-last", null!),
            new("WALK", null!),
            new("walk", null!),
            new("Walk", null!),
            new("a-first", null!)
        };
        sort(entries, entries.Length);
        string[] expected = ["a-first", "WALK", "walk", "Walk", "z-last"];
        if (!entries.Select(pair => pair.Key).SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidOperationException("Pooled animation snapshot sort changed ordinal-ignore-case ordering or stability.");

        const int iterations = 10000;
        for (int i = 0; i < 100; i++)
        {
            (entries[0], entries[^1]) = (entries[^1], entries[0]);
            sort(entries, entries.Length);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            (entries[0], entries[^1]) = (entries[^1], entries[0]);
            sort(entries, entries.Length);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated > 256)
            throw new InvalidOperationException($"Pooled animation snapshot sort allocated {allocated} bytes.");
        Console.WriteLine($"PASS replay animation snapshot sort preserves stable case-insensitive order; {iterations} sorts allocated {allocated} bytes");

        CheckActorCapture(manager);
    }

    private static void CheckActorCapture(Type managerType)
    {
        object manager = RuntimeHelpers.GetUninitializedObject(managerType);
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        game.InWorldStopwatch = Stopwatch.StartNew();
        AccessTools.Field(managerType, "game").SetValue(manager, game);
        FieldInfo poses = AccessTools.Field(managerType, "renderedCapturePoses");
        poses.SetValue(manager, Activator.CreateInstance(poses.FieldType));

        // Bind the private scratch argument before measuring. MethodInfo.Invoke
        // would allocate a parameter array and box the time on every sample.
        MethodInfo method = AccessTools.Method(managerType, "CaptureSample");
        Type scratchType = method.GetParameters()[2].ParameterType;
        Capture Bind(object? scratch)
        {
            var actor = Expression.Parameter(typeof(Entity));
            var seconds = Expression.Parameter(typeof(double));
            return Expression.Lambda<Capture>(
                Expression.Call(Expression.Constant(manager), method, actor, seconds,
                    Expression.Constant(scratch, scratchType)), actor, seconds).Compile();
        }
        Capture reuse = Bind(Activator.CreateInstance(scratchType, nonPublic: true));
        Capture standalone = Bind(null);
        var entity = CreateEntity(1);
        var active = entity.AnimManager!.ActiveAnimationsByAnimCode;
        active["upper-body"] = new AnimationMetaData
        {
            Code = "modpose", Animation = "upper-body", AnimationSpeed = .5f,
            ElementWeight = new() { ["UpperArmR"] = 20f },
            ElementBlendMode = new() { ["UpperArmR"] = EnumAnimationBlendMode.Average }
        };
        active["face"] = new AnimationMetaData
        {
            Code = "modpose", Animation = "face", Weight = .25f,
            ElementWeight = new() { ["Head"] = 5f },
            ElementBlendMode = new() { ["Head"] = EnumAnimationBlendMode.Add }
        };

        var original = standalone(entity, 0);
        string retained = JsonSerializer.Serialize(original);
        var pose = reuse(entity, 0);
        if (JsonSerializer.Serialize(pose) != retained
            || pose.AnimationStates.Count != 2
            || pose.AnimationStates[0].StateCode != "face"
            || pose.AnimationStates[0].ElementWeights["Head"] != 5f
            || pose.AnimationStates[1].ElementBlendModes["UpperArmR"] != (int)EnumAnimationBlendMode.Average)
            throw new InvalidOperationException("Actor capture changed animation layers or per-bone metadata.");
        MeasureActorCapture(entity, reuse, standalone);

        // The surviving layer now occupies the slot previously used by face.
        var firstLayer = pose.AnimationStates[0];
        firstLayer.RecordedFrame = 10f;
        firstLayer.ShouldRewind = true;
        active.Remove("face");
        active["upper-body"].ElementWeight["UpperArmR"] = 30f;
        active["upper-body"].AnimationSpeed = 2f;
        entity.Pos.SetPos(12, 14, 16);
        var changed = reuse(entity, 1);
        if (!ReferenceEquals(pose, changed) || changed.AnimationStates.Count != 1
            || !ReferenceEquals(firstLayer, changed.AnimationStates[0])
            || firstLayer.ElementWeights["UpperArmR"] != 30f
            || JsonSerializer.Serialize(changed) != JsonSerializer.Serialize(standalone(entity, 1)))
            throw new InvalidOperationException("Reusing a layer retained stale animation state or overwrote the wrong bone.");

        // Simulate an earlier item render and borrowed inventory views. The next
        // actor owns neither the render state nor the backing inventory lists.
        changed.HasItemRenderState = true;
        changed.ItemRenderElapsedMilliseconds = changed.ItemTouchGroundAgeMilliseconds = 101;
        changed.ItemScaleRandom = changed.ItemYawRandom = changed.ItemRenderAccumulator = 2f;
        changed.ItemRenderXAngle = changed.ItemRenderYAngle = changed.ItemRenderZAngle = 3f;
        changed.RightHandItem = changed.LeftHandItem = [1, 2];
        var equipment = changed.EquipmentItems = [[3]];
        var backpack = changed.BackpackItems = [[4]];
        var other = CreateEntity(2);
        var empty = reuse(other, 2);
        if (!ReferenceEquals(pose, empty) || empty.Animations.Count != 0 || empty.AnimationStates.Count != 0
            || equipment.Count != 1 || backpack.Count != 1
            || JsonSerializer.Serialize(empty) != JsonSerializer.Serialize(standalone(other, 2))
            || JsonSerializer.Serialize(original) != retained)
            throw new InvalidOperationException("Actor scratch leaked item or animation data, or mutated a retained sample.");
        Console.WriteLine("PASS actor scratch isolates two animation layers, changing bone metadata, item state and standalone frames");
    }

    private static TestEntity CreateEntity(long id)
    {
        var entity = new TestEntity { EntityId = id };
        entity.SetCollisionBox(.6f, 1.8f);
        entity.SetSelectionBox(.6f, 1.8f);
        entity.Pos.SetPos(id, 10, 20);
        return entity;
    }

    private static void MeasureActorCapture(Entity entity, Capture reuse, Capture standalone)
    {
        const int count = 10_000, rounds = 5;
        (long Bytes, double Ms) Measure(Capture capture)
        {
            long[] allocations = new long[rounds], elapsed = new long[rounds];
            for (int i = 0; i < count; i++) capture(entity, i / 30d);
            for (int round = 0; round < rounds; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long started = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++) capture(entity, i / 30d);
                elapsed[round] = Stopwatch.GetTimestamp() - started;
                allocations[round] = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Array.Sort(allocations);
            Array.Sort(elapsed);
            return (allocations[rounds / 2], elapsed[rounds / 2] * 1000d / Stopwatch.Frequency);
        }

        var borrowed = Measure(reuse);
        var owned = Measure(standalone);
        if (borrowed.Bytes >= owned.Bytes / 10)
            throw new InvalidOperationException($"Actor scratch allocated {borrowed.Bytes} bytes vs {owned.Bytes} standalone.");
        Console.WriteLine($"PASS {rounds} rounds of {count} two-layer actor captures, scratch vs standalone median {borrowed.Bytes} vs {owned.Bytes} bytes, {borrowed.Ms:F2} vs {owned.Ms:F2} ms");
    }
}
