using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private readonly Dictionary<EntityPlayer, PlayerInventoryCapture> inventoryCaptures = new(ReferenceEqualityComparer.Instance);
    private readonly List<EntityPlayer> expiredInventoryCaptures = new();
    private EntityPlayer? capturingInventoryFor;
    private bool verifyInventoryBoundary;

    private void CaptureInventoryBoundaryFrame(double time)
    {
        verifyInventoryBoundary = true;
        try { CaptureFrame(time); }
        finally { verifyInventoryBoundary = false; }
    }

    private void CapturePlayerInventory(EntityPlayer? player, DirectorReplayActorSample sample,
        DirectorReplayActorSample? previous)
    {
        if (player is null) return;
        var right = player.RightHandItemSlot;
        var left = player.LeftHandItemSlot;
        var manager = player.Player?.InventoryManager;
        var equipment = manager?.GetOwnInventory("character");
        var backpack = manager?.GetOwnInventory("backpack");
        // Standalone actions and preview ghosts have no recording lifecycle.
        if (!ReferenceEquals(capturingInventoryFor, player))
        {
            sample.RightHandItem = SerializeCaptureItem(right?.Itemstack, previous?.RightHandItem);
            sample.LeftHandItem = SerializeCaptureItem(left?.Itemstack, previous?.LeftHandItem);
            sample.EquipmentItems = SerializeCaptureInventory(equipment, previous?.EquipmentItems);
            sample.BackpackItems = SerializeCaptureInventory(backpack, previous?.BackpackItems);
            return;
        }
        if (!inventoryCaptures.TryGetValue(player, out var watch))
            inventoryCaptures.Add(player, watch = new PlayerInventoryCapture());
        watch.LastCapture = sample.TimeSeconds;
        sample.RightHandItem = watch.Right.ReadHand(this, right, previous?.RightHandItem, sample.TimeSeconds);
        sample.LeftHandItem = watch.Left.ReadHand(this, left, previous?.LeftHandItem, sample.TimeSeconds);
        sample.EquipmentItems = watch.Equipment.ReadSlots(this, equipment, previous?.EquipmentItems, sample.TimeSeconds);
        sample.BackpackItems = watch.Backpack.ReadSlots(this, backpack, previous?.BackpackItems, sample.TimeSeconds);
    }

    private void ReleaseInventoryCapture(Entity entity)
    {
        if (entity is EntityPlayer player && inventoryCaptures.Remove(player, out var watch)) watch.Dispose();
    }

    private void PruneInventoryCaptures(double time)
    {
        expiredInventoryCaptures.Clear();
        foreach (var pair in inventoryCaptures)
            if (pair.Value.LastCapture != time) expiredInventoryCaptures.Add(pair.Key);
        foreach (var player in expiredInventoryCaptures) ReleaseInventoryCapture(player);
        expiredInventoryCaptures.Clear();
    }

    private void ClearInventoryCaptures()
    {
        foreach (var watch in inventoryCaptures.Values) watch.Dispose();
        inventoryCaptures.Clear();
        expiredInventoryCaptures.Clear();
    }

    private sealed class PlayerInventoryCapture : IDisposable
    {
        internal double LastCapture;
        internal readonly InventoryWatch Right = new(), Left = new(), Equipment = new(), Backpack = new();

        public void Dispose()
        {
            Right.Dispose();
            Left.Dispose();
            Equipment.Dispose();
            Backpack.Dispose();
        }
    }

    // Events only invalidate a slot. Serialize on the next sampled pose, after
    // the native notification and any collectible callbacks have completed.
    private sealed class InventoryWatch : IDisposable
    {
        private struct SlotState
        {
            internal ItemStack? Stack;
            internal object? Attributes;
            internal int Id, Quantity, AttributeCount, Dirty;
            internal EnumItemClass Class;
            internal double VerifyAfter;
        }

        private IInventory? inventory;
        private ItemSlot? hand;
        private int handSlotId = -1;
        private SlotState[] slots = [];
        private int cursor;

        private void Bind(IInventory? next, ItemSlot? selected, int count)
        {
            if (ReferenceEquals(next, inventory) && ReferenceEquals(selected, hand) && count == slots.Length) return;
            Dispose();
            hand = selected;
            inventory = next;
            slots = new SlotState[count];
            if (inventory is null) return;
            handSlotId = hand is null ? -1 : inventory.GetSlotId(hand);
            inventory.SlotModified += Invalidate;
            inventory.SlotNotified += Invalidate;
        }

        private void Invalidate(int id)
        {
            var current = slots;
            if (hand is not null)
            {
                if (id != handSlotId && handSlotId >= 0 && id >= 0) return;
                id = 0;
            }
            if ((uint)id < (uint)current.Length) Interlocked.Exchange(ref current[id].Dirty, 1);
            else foreach (ref var state in current.AsSpan()) Interlocked.Exchange(ref state.Dirty, 1);
        }

        internal byte[] ReadHand(DirectorReplayManager owner, ItemSlot? selected, byte[]? previous, double time)
        {
            Bind(selected?.Inventory, selected, 1);
            return ReadSlot(owner, 0, selected?.Itemstack, previous, time, verify: true);
        }

        internal List<byte[]> ReadSlots(DirectorReplayManager owner, IInventory? current, List<byte[]>? previous, double time)
        {
            int count = current?.Count ?? 0;
            Bind(current, null, count);
            List<byte[]>? changed = previous?.Count == count ? null : new List<byte[]>(count);
            // Rotate the verification window. Dirty slots, replaced stacks and
            // final samples bypass it, even if many items changed together.
            int start = cursor;
            cursor = count == 0 ? 0 : (cursor + 2) % count;
            for (int i = 0; i < count; i++)
            {
                byte[]? old = previous is not null && i < previous.Count ? previous[i] : null;
                int distance = i - start;
                if (distance < 0) distance += count;
                byte[] data = ReadSlot(owner, i, current![i]?.Itemstack, old, time, distance < 2);
                if (changed is null && !ReferenceEquals(old, data))
                {
                    changed = new List<byte[]>(count);
                    for (int j = 0; j < i; j++) changed.Add(previous![j]);
                }
                changed?.Add(data);
            }
            return changed ?? previous!;
        }

        private byte[] ReadSlot(DirectorReplayManager owner, int index, ItemStack? stack, byte[]? previous,
            double time, bool verify)
        {
            ref var state = ref slots[index];
            if (stack is null)
            {
                state = default;
                return Array.Empty<byte>();
            }
            bool dirty = Interlocked.Exchange(ref state.Dirty, 0) != 0;
            var attributes = stack.Attributes;
            int count = attributes?.Count ?? 0;
            if (!dirty && !owner.verifyInventoryBoundary && previous is { Length: > 0 }
                && ReferenceEquals(state.Stack, stack) && state.Quantity == stack.StackSize
                && state.Class == stack.Class && state.Id == stack.Id
                && ReferenceEquals(state.Attributes, attributes) && count == state.AttributeCount
                && (count == 0 || !verify || time < state.VerifyAfter))
                return previous;

            state.Stack = stack;
            state.Quantity = stack.StackSize;
            state.Id = stack.Id;
            state.Class = stack.Class;
            state.Attributes = attributes;
            state.AttributeCount = count;
            // Mods can edit nested attributes without marking the slot dirty.
            state.VerifyAfter = time + (hand is null ? .25d : .1d);
            return owner.SerializeCaptureItem(stack, previous);
        }

        public void Dispose()
        {
            if (inventory is not null)
            {
                inventory.SlotModified -= Invalidate;
                inventory.SlotNotified -= Invalidate;
            }
            inventory = null;
            hand = null;
            slots = [];
            cursor = 0;
        }
    }
}
