using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private readonly Dictionary<EntityPlayer, PlayerInventoryCapture> inventoryCaptures = new(ReferenceEqualityComparer.Instance);
    private readonly List<EntityPlayer> expiredInventoryCaptures = new();
    private bool verifyInventoryBoundary;

    private void CaptureInventoryBoundaryFrame(double time)
    {
        verifyInventoryBoundary = true;
        try { CaptureFrame(time); }
        finally { verifyInventoryBoundary = false; }
    }

    private void CapturePlayerInventory(EntityPlayer? player, DirectorReplayActorSample sample, bool recordingPose)
    {
        if (player is null) return;
        var right = player.RightHandItemSlot;
        var left = player.LeftHandItemSlot;
        var manager = player.Player?.InventoryManager;
        var equipment = manager?.GetOwnInventory("character");
        var backpack = manager?.GetOwnInventory("backpack");
        // Standalone actions and preview ghosts have no recording lifecycle.
        if (!recordingPose)
        {
            sample.RightHandItem = SerializeCaptureItem(right?.Itemstack, null);
            sample.LeftHandItem = SerializeCaptureItem(left?.Itemstack, null);
            sample.EquipmentItems = SerializeCaptureInventory(equipment, null);
            sample.BackpackItems = SerializeCaptureInventory(backpack, null);
            return;
        }
        if (!inventoryCaptures.TryGetValue(player, out var watch))
            inventoryCaptures.Add(player, watch = new PlayerInventoryCapture());
        watch.LastCapture = sample.TimeSeconds;
        sample.RightHandItem = watch.Right.ReadHand(this, right, sample.TimeSeconds);
        sample.LeftHandItem = watch.Left.ReadHand(this, left, sample.TimeSeconds);
        sample.EquipmentItems = watch.Equipment.ReadSlots(this, equipment, sample.TimeSeconds);
        sample.BackpackItems = watch.Backpack.ReadSlots(this, backpack, sample.TimeSeconds);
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
            internal byte[]? Data;
            internal int Id, Quantity, AttributeCount, Dirty;
            internal EnumItemClass Class;
            internal double VerifyAfter;
        }

        private IInventory? inventory;
        private ItemSlot? hand;
        private int handSlotId = -1;
        private SlotState[] slots = [];
        private List<byte[]> slotView = new();
        private int cursor;

        private void Bind(IInventory? next, ItemSlot? selected, int count)
        {
            if (ReferenceEquals(next, inventory) && ReferenceEquals(selected, hand) && count == slots.Length) return;
            Dispose();
            hand = selected;
            inventory = next;
            slots = new SlotState[count];
            slotView = new List<byte[]>(count);
            for (int i = 0; i < count; i++) slotView.Add(Array.Empty<byte>());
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

        internal byte[] ReadHand(DirectorReplayManager owner, ItemSlot? selected, double time)
        {
            Bind(selected?.Inventory, selected, 1);
            return ReadSlot(owner, 0, selected?.Itemstack, time, verify: true);
        }

        internal List<byte[]> ReadSlots(DirectorReplayManager owner, IInventory? current, double time)
        {
            int count = current?.Count ?? 0;
            Bind(current, null, count);
            // Rotate the verification window. Dirty slots, replaced stacks and
            // final samples bypass it, even if many items changed together.
            int start = cursor;
            cursor = count == 0 ? 0 : (cursor + 2) % count;
            for (int i = 0; i < count; i++)
            {
                int distance = i - start;
                if (distance < 0) distance += count;
                slotView[i] = ReadSlot(owner, i, current![i]?.Itemstack, time, distance < 2);
            }
            return slotView;
        }

        private byte[] ReadSlot(DirectorReplayManager owner, int index, ItemStack? stack, double time, bool verify)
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
            if (!dirty && !owner.verifyInventoryBoundary && state.Data is not null
                && ReferenceEquals(state.Stack, stack) && state.Quantity == stack.StackSize
                && state.Class == stack.Class && state.Id == stack.Id
                && ReferenceEquals(state.Attributes, attributes) && count == state.AttributeCount
                && (count == 0 || !verify || time < state.VerifyAfter))
                return state.Data;

            bool sameItem = ReferenceEquals(state.Stack, stack) && state.Class == stack.Class && state.Id == stack.Id;
            byte[] data = owner.SerializeCaptureItem(stack, state.Data);
            // A failed mod serializer is not a slot removal. Keep the last
            // confirmed state for this item and retry even without a notification.
            if (data.Length == 0)
            {
                Interlocked.Exchange(ref state.Dirty, 1);
                return sameItem && state.Data is not null ? state.Data : Array.Empty<byte>();
            }
            state.Stack = stack;
            state.Quantity = stack.StackSize;
            state.Id = stack.Id;
            state.Class = stack.Class;
            state.Attributes = attributes;
            state.AttributeCount = count;
            // Mods can edit nested attributes without marking the slot dirty.
            state.VerifyAfter = time + (hand is null ? .25d : .1d);
            state.Data = data;
            return data;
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
            slotView.Clear();
            cursor = 0;
        }
    }
}
