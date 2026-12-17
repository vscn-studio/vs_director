using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using VSDirector;

internal static class DirectorReplayInventoryCaptureChecks
{
    internal static void Run()
    {
        Type managerType = typeof(VSDirectorModSystem).Assembly.GetType("VSDirector.Replay.DirectorReplayManager", true)!;
        object manager = RuntimeHelpers.GetUninitializedObject(managerType);
        using var scratch = new MemoryStream();
        AccessTools.Field(managerType, "captureItemBytes").SetValue(manager, scratch);
        Type watchType = managerType.GetNestedType("InventoryWatch", BindingFlags.NonPublic)!;
        using var watch = (IDisposable)Activator.CreateInstance(watchType, nonPublic: true)!;
        MethodInfo readSlots = AccessTools.Method(watchType, "ReadSlots");
        MethodInfo readHand = AccessTools.Method(watchType, "ReadHand");
        List<byte[]> Capture(IInventory inventory, double seconds) =>
            (List<byte[]>)readSlots.Invoke(watch, [manager, inventory, seconds])!;
        byte[] Hand(ItemSlot slot, double seconds) =>
            (byte[])readHand.Invoke(watch, [manager, slot, seconds])!;
        void CheckListeners(InventoryBase source, bool attached)
        {
            foreach (string name in new[] { "SlotModified", "SlotNotified" })
            {
                var handlers = (Delegate?)AccessTools.Field(typeof(InventoryBase), name).GetValue(source);
                int count = handlers?.GetInvocationList().Count(d => ReferenceEquals(d.Target, watch)) ?? 0;
                Require(count == (attached ? 1 : 0), $"Unexpected {name} capture listener count: {count}.");
            }
        }
        var inventory = new InventoryGeneric(15, "capture-slots", null!);
        var attributes = new FailOnceAttributes();
        var stack = new ItemStack(new Item { ItemId = 7, Code = new AssetLocation("game:watched") }, 3)
        {
            Attributes = attributes
        };
        stack.Attributes.SetInt("wear", 1);
        inventory[12]!.Itemstack = stack;
        var initial = Capture(inventory, 0);
        CheckListeners(inventory, attached: true);
        byte[] original = initial[12].ToArray();
        Require(original.SequenceEqual(stack.ToBytes()), "Initial slot data differs.");
        stack.Attributes.SetInt("wear", 2);
        Require(ReferenceEquals(initial, Capture(inventory, .02)) && initial[12].SequenceEqual(original),
            "The capture-owned slot view was replaced or an unchanged slot was polled early.");
        inventory.PerformNotifySlot(12);
        var notified = Capture(inventory, .03);
        Require(notified[12].SequenceEqual(stack.ToBytes()) && !original.AsSpan().SequenceEqual(notified[12]),
            "Slot notification was delayed or its retained value was not isolated.");
        Require(ReferenceEquals(notified, Capture(inventory, .04))
            && ReferenceEquals(notified[12], Capture(inventory, .05)[12]),
            "Unchanged captured inventory allocated a new list or slot payload.");
        stack.Attributes.SetInt("wear", 3);
        var verified = notified;
        for (int i = 0; i < 8; i++) verified = Capture(inventory, .3 + i / 30d);
        Require(verified[12].SequenceEqual(stack.ToBytes()), "A silent in-place change escaped the verification window.");
        stack.StackSize++;
        var quantity = Capture(inventory, .55);
        Require(quantity[12].SequenceEqual(stack.ToBytes()), "Quantity change was delayed.");
        stack.Attributes.SetInt("wear", 4);
        AccessTools.Field(managerType, "verifyInventoryBoundary").SetValue(manager, true);
        var final = Capture(inventory, .56);
        Require(final[12].SequenceEqual(stack.ToBytes()), "A boundary sample missed an in-place change.");
        AccessTools.Field(managerType, "verifyInventoryBoundary").SetValue(manager, false);

        // Fail after ItemStack has already written its header. A partial write
        // must not replace the last valid bytes or suppress an immediate retry.
        byte[] confirmed = final[12];
        stack.Attributes.SetInt("wear", 5);
        attributes.FailNext = true;
        inventory.PerformNotifySlot(12);
        Require(ReferenceEquals(confirmed, Capture(inventory, .57)[12]) && !attributes.FailNext,
            "Failed serialization cleared the slot or exposed partial bytes.");
        byte[] retried = Capture(inventory, .58)[12];
        Require(!retried.AsSpan().SequenceEqual(confirmed) && retried.SequenceEqual(stack.ToBytes()),
            "A failed inventory serialization was not retried on the next sample.");

        var hotbar = new InventoryGeneric(2, "capture-hotbar", null!);
        hotbar[0]!.Itemstack = stack;
        var held = Hand(hotbar[0]!, 1);
        CheckListeners(inventory, attached: false);
        CheckListeners(hotbar, attached: true);
        Require(held.SequenceEqual(stack.ToBytes()), "Initial hand sample differs.");
        stack.Attributes.SetInt("wear", 6);
        Require(ReferenceEquals(held, Hand(hotbar[0]!, 1.05)), "Unnotified hand state was polled early.");
        byte[] changedHand = Hand(hotbar[0]!, 1.11);
        Require(!changedHand.AsSpan().SequenceEqual(held) && changedHand.SequenceEqual(stack.ToBytes()),
            "Hand verification missed a silent in-place change.");
        var replacement = new FailOnceAttributes { FailNext = true };
        hotbar[0]!.Itemstack = new ItemStack(new Item { ItemId = 9, Code = new AssetLocation("game:replacement") }, 1)
        {
            Attributes = replacement
        };
        Require(Hand(hotbar[0]!, 1.12).Length == 0 && !replacement.FailNext,
            "Failed serialization of a replacement stack leaked the old hand item.");
        Require(Hand(hotbar[0]!, 1.13).SequenceEqual(hotbar[0]!.Itemstack!.ToBytes()),
            "An empty attribute tree prevented a retry after a failed hand serialization.");
        Require(Hand(hotbar[1]!, 1.14).Length == 0, "Switching to an empty hotbar slot retained an item.");
        CheckListeners(hotbar, attached: true);

        var ownerParameter = Expression.Parameter(typeof(object));
        var inventoryParameter = Expression.Parameter(typeof(IInventory));
        var timeParameter = Expression.Parameter(typeof(double));
        var direct = Expression.Lambda<System.Func<object, IInventory, double, List<byte[]>>>(
            Expression.Call(Expression.Constant(watch), readSlots,
                Expression.Convert(ownerParameter, managerType), inventoryParameter, timeParameter),
            ownerParameter, inventoryParameter, timeParameter).Compile();
        var stableInventory = new InventoryGeneric(16, "capture-stable-slots", null!);
        stableInventory[0]!.Itemstack = new ItemStack(new Item
        {
            ItemId = 8,
            Code = new AssetLocation("game:stable")
        }, 1);
        List<byte[]> stableView = direct(manager, stableInventory, 2);
        byte[] stableBytes = stableView[0];
        CheckListeners(hotbar, attached: false);
        CheckListeners(stableInventory, attached: true);
        const int checks = 10_000, rounds = 5;
        long[] allocations = new long[rounds], elapsed = new long[rounds];
        for (int i = 1; i <= checks; i++) direct(manager, stableInventory, 2 + i / 30d);
        for (int round = 0; round < rounds; round++)
        {
            int first = (round + 1) * checks + 1;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < checks; i++)
            {
                var view = direct(manager, stableInventory, 2 + (first + i) / 30d);
                if (!ReferenceEquals(view, stableView) || !ReferenceEquals(view[0], stableBytes))
                    throw new InvalidOperationException("Stable inventory replaced its borrowed view or payload.");
            }
            elapsed[round] = Stopwatch.GetTimestamp() - started;
            allocations[round] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(allocations);
        Array.Sort(elapsed);
        long bytes = allocations[rounds / 2];
        if (bytes > 256)
            throw new InvalidOperationException($"Stable inventory capture allocated {bytes} median bytes per {checks} checks.");
        double ms = elapsed[rounds / 2] * 1000d / Stopwatch.Frequency;
        Console.WriteLine($"PASS {rounds} rounds of {checks} unchanged inventory samples, median {bytes} bytes and {ms:F2} ms");
        watch.Dispose();
        CheckListeners(stableInventory, attached: false);
        Console.WriteLine("PASS replay inventory notifications, bounded verification, final samples, hotbar and listener release");
    }

    private sealed class FailOnceAttributes : TreeAttribute
    {
        internal bool FailNext;

        public override void ToBytes(BinaryWriter stream)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidDataException("Simulated transient item attribute failure.");
            }
            base.ToBytes(stream);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
