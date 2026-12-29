using System.Buffers.Binary;
using Multiplicity.Packets;
using Vega.Contracts.Players;
using static Vega.Contracts.Localization.VegaText;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;
using Native = Terraria;

namespace Vega.Terraria.Players;

/// <summary>Private SSC packet projection. Only the game thread touches the table or the native player.</summary>
internal sealed class InventoryPreviews
{
    private readonly Preview?[] entries = new Preview[Native.Main.maxPlayers];
    private int count;
    internal bool Active => count != 0;

    private sealed class Preview(PlayerSnapshot player, TerrariaPlayerBoundary directory, CancellationToken activation,
        Func<bool> authenticated, InventoryPreviewInput input, byte openingAck)
    {
        private readonly long started = Environment.TickCount64;
        internal readonly PlayerSnapshot Player = player;
        internal readonly TerrariaPlayerBoundary Directory = directory;
        internal readonly InventoryPreviewInput Input = input;
        internal byte OpeningAck = openingAck;
        internal long RestoringAt;
        internal bool Failed;
        internal bool Closing => Input.Closed || activation.IsCancellationRequested || !authenticated() ||
            OpeningAck != 0 && Environment.TickCount64 - started >= 10_000;
    }

    internal bool Begin(PlayerSnapshot viewer, TerrariaPlayerBoundary players, CancellationToken activation,
        Func<bool> authenticated, InventoryPreviewInput input, byte openingAck)
    {
        int slot = viewer.Id.Slot;
        if (entries[slot] is not null || activation.IsCancellationRequested || !authenticated()) return false;
        var entry = new Preview(viewer, players, activation, authenticated, input, openingAck);
        entries[slot] = entry;
        count++;
        return true;
    }

    internal void Remove(int slot, PlayerSessionId session)
    {
        if ((uint)slot >= (uint)entries.Length || entries[slot]?.Player.SessionId != session) return;
        entries[slot]!.Input.Dispose();
        entries[slot] = null;
        count--;
    }

    // A full SSC projection can cause hundreds of slot echoes. Consume them before gameplay
    // quotas can drop half a swap. They must never reach native inventory or broadcast code.
    internal bool ConsumeInput(int slot, PacketTypes type, ReadOnlySpan<byte> payload)
    {
        if ((uint)slot >= (uint)entries.Length || entries[slot] is not { } view ||
            !view.Directory.TryGetSessionPlayer(view.Player, out _)) return false;
        // The native client echoes CustomServerAck in order. Ignore the viewer's own
        // slot updates still in flight when the projection started.
        if (type == PacketTypes.CustomServerAck)
        {
            if (view.OpeningAck == 0 || payload.Length != 1 || payload[0] != view.OpeningAck) return false;
            view.OpeningAck = 0;
            return true;
        }
        if (type is not (PacketTypes.PlayerSlot or PacketTypes.SyncLoadout)) return false;
        if (view.OpeningAck == 0 && view.RestoringAt == 0 && !payload.IsEmpty && payload[0] == slot)
            view.Input.Receive(type, payload);
        return true;
    }

    // Drops, item uses, crafting and container operations must not publish preview items.
    internal bool Blocks(int slot, PacketTypes type, ReadOnlySpan<byte> payload) =>
        (uint)slot < (uint)entries.Length && entries[slot] is { } view &&
        view.Directory.TryGetSessionPlayer(view.Player, out _) && !Allowed(slot, type, payload);

    internal static bool Allowed(int slot, PacketTypes type, ReadOnlySpan<byte> payload) => type switch
    {
        PacketTypes.Ping => true,
        PacketTypes.PlayerDeathV2 or PacketTypes.PlayerHurtV2 or PacketTypes.PlayerHp =>
            !payload.IsEmpty && payload[0] == slot,
        PacketTypes.Teleport => !payload.IsEmpty && (payload[0] & 3) == (int)TeleportOperation.Acknowledge,
        PacketTypes.LoadNetModule => payload.Length >= 2 &&
            BinaryPrimitives.ReadUInt16LittleEndian(payload) == (ushort)NetworkModuleTypes.NetTextModule,
        _ => false
    };

    internal void Update()
    {
        if (!Active) return;
        for (int slot = 0; slot < entries.Length; slot++)
        {
            if (entries[slot] is not { } view || view.Player.SessionId is not { } session) continue;
            if (!view.Directory.TryGetSessionPlayer(view.Player, out var live))
            {
                Remove(slot, session);
                continue;
            }
            if (view.RestoringAt != 0)
            {
                if (!view.Failed && live.unacknowledgedTeleports == 0) Remove(slot, session);
                else if (Environment.TickCount64 - view.RestoringAt >= 10_000) Disconnect(view);
                continue;
            }
            if (!live.dead && !view.Closing) continue;
            view.Input.Dispose();
            try
            {
                // The client can move a preview item to equipment, the mouse or a bank. Restore ALL slots
                // from the current character, then wait for an ordered client acknowledgement before unlocking.
                TerrariaSandboxSscCharacterAdapter.SyncInventory(live, broadcast: false);
                int before = live.unacknowledgedTeleports;
                Native.NetMessage.SendData((int)PacketTypes.Teleport, slot, -1, null, 0, slot, live.position.X, live.position.Y, 1);
                if (live.unacknowledgedTeleports <= before) Disconnect(view);
                else view.RestoringAt = Environment.TickCount64;
            }
            catch (Exception) { Disconnect(view); }
        }
    }

    private static void Disconnect(Preview view)
    {
        view.Failed = true;
        view.RestoringAt = Environment.TickCount64;
        _ = view.Directory.KickAsync(view.Player, ForPlayer(view.Player.Id, "Inventory sync failed. Please reconnect."));
    }
}

public sealed partial class TerrariaPlayerInventoryService
{
    public ValueTask<IInventoryPreview?> PreviewInventoryAsync(PlayerSnapshot viewer, IReadOnlyList<InventoryItemSnapshot> items,
        int currentLoadout, bool editable, CancellationToken activation, CancellationToken cancellationToken)
    {
        if (items.Count != Slots.Count || currentLoadout is < 0 or > 2 || viewer.SessionId is null ||
            Epoch(viewer) is not { } epoch) return ValueTask.FromResult<IInventoryPreview?>(null);
        var snapshot = new InventorySlotReplacement[Slots.Count];
        int active = Slots.Loadout1Armor + currentLoadout * LoadoutSize;
        for (int i = 0; i < snapshot.Length; i++)
        {
            var value = items[i];
            if (value.Slot != i) return ValueTask.FromResult<IInventoryPreview?>(null);
            // Never hand the viewer the other player's cursor. Inactive slots can retain stale flags.
            snapshot[i] = i == Slots.MainCount - 1 || i >= active && i < active + LoadoutSize ||
                value.ItemType == 0 || value.Stack <= 0 ? new(i, 0, 0) :
                new(i, value.ItemType, value.Stack, value.Prefix, value.Favorited);
        }
        return DispatchAsync<IInventoryPreview?>("inventory.preview", () =>
        {
            if (!Native.Main.ServerSideCharacter || !players.TryGetSessionPlayer(viewer, out var live) ||
                live.dead || live.chest != -1 || live.unacknowledgedTeleports != 0 ||
                !live.inventory[Slots.MainCount - 1].IsAir || characterReady?.Invoke(viewer) == false) return null;
            // Showing existing items does not grant them. Apply strict placement checks only on commit.
            foreach (var item in snapshot)
                if ((uint)item.ItemType >= Native.ID.ItemID.Count || item.Stack > short.MaxValue ||
                    item.Prefix >= Native.ID.PrefixID.Count) return null;
            var lease = new InventoryPreviewInput(snapshot, currentLoadout, editable, activation);
            // Use a single 7-bit byte for the ordered marker. It has no authorization role.
            byte openingAck = editable ? (byte)Random.Shared.Next(1, 128) : (byte)0;
            if (!players.Previews.Begin(viewer, players, activation, () => Epoch(viewer) == epoch, lease, openingAck)) return null;
            try
            {
                var bytes = EncodePreview(viewer.Id.Slot, snapshot, currentLoadout, openingAck);
                if (TrySendGuiBytes(viewer, bytes)) return lease;
                lease.Dispose();
                return null;
            }
            catch { lease.Dispose(); throw; }
        }, cancellationToken);
    }

    internal static byte[] EncodePreview(int recipient, InventorySlotReplacement[] items, int currentLoadout, byte openingAck)
    {
        using var stream = new MemoryStream(11 + items.Length * 12);
        new SyncLoadout { PlayerId = checked((byte)recipient), LoadoutIndex = checked((byte)currentLoadout) }.ToStream(stream);
        var packet = new PlayerSlot { PlayerId = checked((byte)recipient) };
        foreach (var item in items)
        {
            packet.SlotId = checked((short)ToPacketSlot(item.Slot));
            packet.Stack = checked((short)item.Stack);
            packet.ItemNetId = checked((short)item.ItemType);
            packet.Prefix = item.Prefix;
            packet.ItemFlags = item.Favorited ? (byte)1 : (byte)0;
            packet.ToStream(stream);
        }
        if (openingAck != 0) new CustomServerAck { Value = openingAck }.ToStream(stream);
        return stream.ToArray();
    }
}
