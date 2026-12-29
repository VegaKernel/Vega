using System.Buffers.Binary;
using Multiplicity.Packets;
using Terraria.ID;
using Vega.Contracts.Players;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Terraria.Players;

// The network handler owns the incoming stream. A plugin command can read or finish the
// draft on another thread. Never retain a native item, client buffer or plugin callback.
internal sealed class InventoryPreviewInput(InventorySlotReplacement[] original, int loadout,
    bool editable, CancellationToken activation) : IInventoryPreview
{
    private const int SetSize = Slots.Loadout2Armor - Slots.Loadout1Armor;
    private readonly Dictionary<int, InventorySlotReplacement> edits = [];
    private static readonly short[] PacketSlots = BuildPacketSlots();
    private readonly int originalLoadout = loadout;
    private int displayedLoadout = loadout;
    private long lastInput = Environment.TickCount64;
    private volatile bool closed;
    internal bool Closed => closed || activation.IsCancellationRequested ||
        Environment.TickCount64 - Volatile.Read(ref lastInput) >= 600_000;

    public bool HasChanges { get { lock (edits) return !Closed && edits.Count != 0; } }

    public void Dispose() { lock (edits) closed = true; }

    public InventoryPreviewEdits? ReadChanges(bool finish = false)
    {
        lock (edits)
        {
            if (Closed) return null;
            bool cursor = edits.ContainsKey(Slots.MainCount - 1);
            if (finish && !cursor) closed = true;
            return new(edits.Values.ToArray(), cursor);
        }
    }

    internal void Receive(PacketTypes type, ReadOnlySpan<byte> data)
    {
        if (!editable || Closed) return;
        lock (edits)
        {
            if (Closed) return;
            if (type == PacketTypes.SyncLoadout)
            {
                if (data.Length == 4 && data[1] < 3) displayedLoadout = data[1];
                else closed = true;
                return;
            }
            if (type != PacketTypes.PlayerSlot || data.Length != 9) { closed = true; return; }
            int slot = MapSlot(BinaryPrimitives.ReadInt16LittleEndian(data[1..]));
            int stack = BinaryPrimitives.ReadInt16LittleEndian(data[3..]);
            int item = BinaryPrimitives.ReadInt16LittleEndian(data[6..]);
            if (slot < 0 || stack < 0 || (uint)item >= ItemID.Count || item != 0 && stack == 0 ||
                data[5] >= PrefixID.Count || (data[8] & ~3) != 0) { closed = true; return; }
            if (slot >= Slots.Loadout1Armor && (slot - Slots.Loadout1Armor) / SetSize == originalLoadout)
            {
                if (item != 0) closed = true;
                return;
            }
            var change = item == 0 ? new InventorySlotReplacement(slot, 0, 0) :
                new(slot, item, stack, data[5], (data[8] & 1) != 0);
            if (original[slot] == change) edits.Remove(slot);
            else edits[slot] = change;
            Volatile.Write(ref lastInput, Environment.TickCount64);
        }
    }

    private static short[] BuildPacketSlots()
    {
        var slots = new short[TerrariaPlayerInventoryService.ToPacketSlot(Slots.Count - 1) + 1];
        Array.Fill(slots, (short)-1);
        for (short i = 0; i < Slots.Count; i++)
            slots[TerrariaPlayerInventoryService.ToPacketSlot(i)] = i;
        return slots;
    }

    private int MapSlot(int wire)
    {
        if ((uint)wire >= PacketSlots.Length) return -1;
        int slot = PacketSlots[wire];

        // Terraria swaps the selected set into the equipped slots locally. Switching the
        // viewer's tab must never switch the owner's loadout or overwrite its empty buffer.
        if (displayedLoadout == originalLoadout) return slot;
        if (slot is >= Slots.Armor and < Slots.MiscEquips)
            return Slots.Loadout1Armor + displayedLoadout * SetSize + slot - Slots.Armor;
        if (slot < Slots.Loadout1Armor) return slot;
        int set = (slot - Slots.Loadout1Armor) / SetSize;
        int offset = (slot - Slots.Loadout1Armor) % SetSize;
        if (set == originalLoadout) return Slots.Armor + offset;
        return set == displayedLoadout ? Slots.Loadout1Armor + originalLoadout * SetSize + offset : slot;
    }
}
