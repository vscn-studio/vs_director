using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VSDirector;

internal static class DirectorReplayCandidateChecks
{
    private sealed class TestEntity : Entity
    {
        public bool Creature;
        public override bool IsCreature => Creature;
    }

    internal static void Run(Type managerType)
    {
        object manager = RuntimeHelpers.GetUninitializedObject(managerType);
        void Set(string name, object value) => AccessTools.Field(managerType, name).SetValue(manager, value);
        IList NewList(string name)
        {
            var list = (IList)Activator.CreateInstance(AccessTools.Field(managerType, name).FieldType)!;
            Set(name, list);
            return list;
        }
        IList scan = NewList("captureScan"), sorted = NewList("captureCandidates");
        var actor = AccessTools.Property(sorted.GetType().GenericTypeArguments[0], "Entity");
        var config = new DirectorConfig { ReplayIncludeNonCreatures = true };
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        var loaded = game.LoadedEntities = new();
        var ghosts = new Dictionary<Entity, string>(ReferenceEqualityComparer.Instance);
        var excluded = new HashSet<Entity>(ReferenceEqualityComparer.Instance);
        var ids = new HashSet<long>();
        var queue = new Queue<long>();
        Set("config", config);
        Set("game", game);
        Set("actionWorkflowRecordingGhosts", ghosts);
        Set("actionWorkflowRecordingExcludedEntities", excluded);
        Set("recordingLoadedEntityIds", ids);
        Set("pendingEntityStateCaptures", queue);
        var refresh = AccessTools.Method(managerType, "RefreshCaptureCandidates").CreateDelegate<System.Func<int>>(manager);
        var clear = AccessTools.Method(managerType, "ClearCaptureCandidates").CreateDelegate<Action>(manager);
        var enqueue = AccessTools.Method(managerType, "QueueEntityStateCapture").CreateDelegate<Action>(manager);
        var eligible = AccessTools.Method(managerType, "IsRecordingCaptureEntityEligible")
            .CreateDelegate<System.Func<Entity, bool>>(manager);

        void Expect(params Entity[] expected)
        {
            int count = refresh();
            if (count != Math.Min(expected.Length, Math.Clamp(config.ReplayMaxActors, 1, 2048))
                || sorted.Count != expected.Length || scan.Count != expected.Length
                || !ids.SetEquals(expected.Select(e => e.EntityId)))
                throw new InvalidOperationException("Recording capacity or full lifetime membership changed.");
            for (int i = 0; i < expected.Length; i++)
                if (!ReferenceEquals(expected[i], actor.GetValue(sorted[i])))
                    throw new InvalidOperationException($"Wrong actor reference at recording priority {i}.");
            enqueue();
            if (!queue.SequenceEqual(expected.Take(count).Select(e => e.EntityId)))
                throw new InvalidOperationException("State checkpoint queue diverged from pose selection.");
            queue.Clear();
        }

        var a = new TestEntity { EntityId = 1 };
        var b = new TestEntity { EntityId = 2, Creature = true };
        var item = new EntityItem { EntityId = 4, Itemstack = new ItemStack(new Item { ItemId = 12 }) };
        var falling = new EntityBlockFalling { EntityId = 3, DoRender = true };
        var player = (EntityPlayer)RuntimeHelpers.GetUninitializedObject(typeof(EntityPlayer));
        player.EntityId = 5;
        foreach (Entity entity in new Entity[] { a, item, b, player, falling }) loaded.Add(entity.EntityId, entity);
        Expect(player, falling, item, b, a);
        // List.Sort invalidates existing enumerators, even when order is unchanged.
        IEnumerator stable = sorted.GetEnumerator();
        config.ReplayMaxActors = 1;
        Expect(player, falling, item, b, a);
        config.ReplayMaxActors = 4;
        Expect(player, falling, item, b, a);
        stable.MoveNext();
        ghosts.Add(a, "ghost");
        Expect(a, player, falling, item, b);
        excluded.Add(a);
        Expect(player, falling, item, b);
        excluded.Clear();
        ghosts.Clear();
        b.Creature = false;
        Expect(player, falling, item, a, b);
        loaded[1] = a = new TestEntity { EntityId = 1 };
        Expect(player, falling, item, a, b);
        a.EntityId = 6;
        Expect(player, falling, item, b, a);
        item.WatchedAttributes.SetInt("entityDead", 1);
        falling.DoRender = false;
        Expect(player, b, a);
        item.WatchedAttributes.SetInt("entityDead", 0);
        Expect(player, item, b, a);
        item.Itemstack = null!;
        Expect(player, b, a);
        config.ReplayIncludeNonCreatures = false;
        Expect(player);
        loaded.Clear();
        Expect();
        loaded.Add(6, a);
        config.ReplayIncludeNonCreatures = true;
        Expect(a);
        clear();
        if (scan.Count != 0 || sorted.Count != 0 || ids.Count != 0)
            throw new InvalidOperationException("Capture reset retained loaded entities.");
        Expect(a);
        Console.WriteLine("PASS capture order, replacement, eligibility, capacity, lifetime membership and checkpoint queue");

        // Reproduce the former scan, comparator and loaded-ID rebuild. Keep
        // comparison counting outside the timed samples.
        var previous = new List<Entity>();
        var oldIds = new HashSet<long>();
        static bool Transient(Entity e) => e is EntityItem
            || string.Equals(e.GetType().FullName, "Vintagestory.GameContent.EntityBlockFalling", StringComparison.Ordinal);
        int Compare(Entity left, Entity right)
        {
            int value = ghosts.ContainsKey(right).CompareTo(ghosts.ContainsKey(left));
            if (value != 0) return value;
            value = (right is EntityPlayer).CompareTo(left is EntityPlayer);
            if (value != 0) return value;
            value = Transient(right).CompareTo(Transient(left));
            if (value != 0) return value;
            value = right.IsCreature.CompareTo(left.IsCreature);
            return value != 0 ? value : left.EntityId.CompareTo(right.EntityId);
        }
        Comparison<Entity> comparison = Compare;
        int FullSort()
        {
            previous.Clear();
            foreach (Entity entity in loaded.Values) if (eligible(entity)) previous.Add(entity);
            previous.Sort(comparison);
            oldIds.Clear();
            foreach (Entity entity in previous) oldIds.Add(entity.EntityId);
            return Math.Min(previous.Count, Math.Clamp(config.ReplayMaxActors, 1, 2048));
        }
        config.ReplayMaxActors = 256;
        foreach (int size in new[] { 100, 500, 2000 })
        {
            loaded.Clear();
            int[] order = Enumerable.Range(1, size).ToArray();
            new Random(42).Shuffle(order);
            foreach (int id in order) loaded.Add(id, new TestEntity { EntityId = id, Creature = id % 4 != 0 });
            int comparisons = 0;
            comparison = (left, right) => { comparisons++; return Compare(left, right); };
            FullSort();
            comparison = Compare;
            Expect(previous.ToArray());
            stable = sorted.GetEnumerator();
            var cached = Measure(refresh);
            stable.MoveNext();
            var original = Measure(FullSort);
            if (cached.Bytes > 256) throw new InvalidOperationException("Stable recording candidate scan allocated.");
            Console.WriteLine($"PASS {size} entities, stable order vs full sort: 0 vs {comparisons} comparisons per pass, "
                + $"{cached.Ms:F2} vs {original.Ms:F2} ms, {cached.Bytes} vs {original.Bytes} bytes per 100 passes (5-round median)");
        }
    }

    private static (double Ms, long Bytes) Measure(System.Func<int> scan)
    {
        long[] ticks = new long[5], bytes = new long[5];
        for (int i = 0; i < 100; i++) scan();
        for (int round = 0; round < ticks.Length; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
            for (int i = 0; i < 100; i++) scan();
            ticks[round] = Stopwatch.GetTimestamp() - started;
            bytes[round] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(ticks);
        Array.Sort(bytes);
        return (ticks[2] * 1000d / Stopwatch.Frequency, bytes[2]);
    }
}
