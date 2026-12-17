using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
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
        List<byte[]> Capture(IInventory inventory, List<byte[]>? prior, double seconds) =>
            (List<byte[]>)readSlots.Invoke(watch, [manager, inventory, prior, seconds])!;
        byte[] Hand(ItemSlot slot, byte[]? prior, double seconds) =>
            (byte[])readHand.Invoke(watch, [manager, slot, prior, seconds])!;
        var inventory = new InventoryGeneric(15, "capture-slots", null!);
        var stack = new ItemStack(new Item { ItemId = 7, Code = new AssetLocation("game:watched") }, 3);
        stack.Attributes.SetInt("wear", 1);
        inventory[12]!.Itemstack = stack;
        var initial = Capture(inventory, null, 0);
        byte[] original = initial[12].ToArray();
        Require(original.SequenceEqual(stack.ToBytes()), "Initial slot data differs.");
        stack.Attributes.SetInt("wear", 2);
        Require(ReferenceEquals(initial, Capture(inventory, initial, .02)), "An unchanged slot was polled early.");
        inventory.PerformNotifySlot(12);
        var notified = Capture(inventory, initial, .03);
        Require(notified[12].SequenceEqual(stack.ToBytes()) && initial[12].SequenceEqual(original),
            "Slot notification was delayed or a previous frame changed.");
        stack.Attributes.SetInt("wear", 3);
        var verified = notified;
        for (int i = 0; i < 8; i++) verified = Capture(inventory, verified, .3 + i / 30d);
        Require(verified[12].SequenceEqual(stack.ToBytes()), "A silent in-place change escaped the verification window.");
        stack.StackSize++;
        var quantity = Capture(inventory, verified, .55);
        Require(quantity[12].SequenceEqual(stack.ToBytes()), "Quantity change was delayed.");
        stack.Attributes.SetInt("wear", 4);
        AccessTools.Field(managerType, "verifyInventoryBoundary").SetValue(manager, true);
        var final = Capture(inventory, quantity, .56);
        Require(final[12].SequenceEqual(stack.ToBytes()), "A boundary sample missed an in-place change.");
        AccessTools.Field(managerType, "verifyInventoryBoundary").SetValue(manager, false);

        var hotbar = new InventoryGeneric(2, "capture-hotbar", null!);
        hotbar[0]!.Itemstack = stack;
        var held = Hand(hotbar[0]!, null, 1);
        Require(held.SequenceEqual(stack.ToBytes()), "Initial hand sample differs.");
        Require(Hand(hotbar[1]!, held, 1.01).Length == 0, "Switching to an empty hotbar slot retained an item.");
        watch.Dispose();
        foreach (var source in new[] { inventory, hotbar })
        foreach (string name in new[] { "SlotModified", "SlotNotified" })
        {
            var handlers = (Delegate?)AccessTools.Field(typeof(InventoryBase), name).GetValue(source);
            Require(handlers?.GetInvocationList().Any(d => ReferenceEquals(d.Target, watch)) != true,
                "Inventory retained a capture listener after detachment.");
        }
        Console.WriteLine("PASS replay inventory notifications, bounded verification, final samples, hotbar and listener release");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
