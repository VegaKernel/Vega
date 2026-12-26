using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Independent readers of canonical chests. The server never writes a client-proposed slot.</summary>
internal sealed class SharedChestLoot(TerrariaPlayerBoundary players, WorldId world, bool sealDressers)
{
    private sealed record Reader(PlayerSnapshot Player, Native.Chest Chest);
    private readonly Dictionary<int, Reader> readers = [];
    public bool HasReaders => readers.Count != 0;
    public bool HasReader(int slot) => readers.ContainsKey(slot);

    public static bool Handles(PacketTypes packet) => packet is PacketTypes.ChestGetContents or PacketTypes.ChestOpen or
        PacketTypes.ChestItem or PacketTypes.SyncChestSize or PacketTypes.ChestName or PacketTypes.SyncPlayerChestIndex or
        PacketTypes.ChestUnlock or PacketTypes.ForceItemIntoNearestChest or PacketTypes.PlaceChest;

    public void OnClosed(PlayerSessionClosed closed)
    {
        if (readers.TryGetValue(closed.PlayerId.Slot, out var reader) && reader.Player.SessionId == closed.SessionId)
            readers.Remove(closed.PlayerId.Slot);
    }

    public void CloseAll()
    {
        foreach (var reader in readers.Values)
            if (players.TryGetSessionPlayer(reader.Player, out var player) && player.chest == reader.Chest.index)
                player.chest = -1;
        readers.Clear();
    }

    public void Handle(Hooks.MessageBuffer.GetDataEventArgs args, PacketTypes kind, Func<PlayerSnapshot, bool>? ready)
    {
        int slot = args.Instance.whoAmI;
        if (kind is not (PacketTypes.ChestGetContents or PacketTypes.ChestOpen or PacketTypes.ChestItem) ||
            !NativeGameplayReadinessHooks.IsFullyConnected(slot) || !players.TryGet(new(slot), out var expected) ||
            expected is null || expected.WorldId != world || !players.TryGetSessionPlayer(expected, out var player) ||
            !MultiplicityPacketProcessing.TryParseInboundPayload(args.PacketId, args.Instance.readBuffer,
                args.ReadOffset, args.GetPayloadLength(), out var packet)) return;

        if (kind == PacketTypes.ChestOpen && packet.AsChestOpenView().ChestId == -1)
        {
            readers.Remove(slot);
            player.chest = -1;
            return;
        }
        if (player.dead || ready?.Invoke(expected) == false) return;
        if (kind == PacketTypes.ChestGetContents)
        {
            var click = packet.AsChestGetContentsView();
            if (!NativeContainerRegistry.TryResolveOrigin(click.TileX, click.TileY, out int index, out var chest) ||
                !CanRead(player, chest)) return;
            // The stock client displays the entire chest before sending any inventory changes.
            // Refuse a mixed chest in full, so a restricted stack never becomes a client-side copy.
            foreach (var source in chest.item)
                if (!CanCopy(expected.Id, source)) return;
            // Deliberately omit UsingChest: each client receives its own complete copy.
            Native.NetMessage.SendChestContentsTo(index, slot);
            Native.NetMessage.SendData((int)PacketTypes.ChestOpen, slot, -1, null, index);
            readers[slot] = new(expected, chest);
            player.chest = index;
            Native.NetMessage.SendData((int)PacketTypes.SyncPlayerChestIndex, slot, -1, null, slot, index);
            return;
        }

        // A positive ChestOpen cannot switch the reader, rename a real chest or write its slots.
        if (kind != PacketTypes.ChestItem || !readers.TryGetValue(slot, out var reader) ||
            reader.Player.SessionId != expected.SessionId) return;
        var item = packet.AsChestItemView();
        if (item.ChestId != player.chest || !NativeContainerRegistry.TryResolveSlot(item.ChestId, out var current) ||
            !ReferenceEquals(current, reader.Chest) || (uint)item.ItemSlot >= current.maxItems || !CanRead(player, current) ||
            !CanCopy(expected.Id, current.item[item.ItemSlot]))
            return;
        Native.NetMessage.SendData((int)PacketTypes.ChestItem, slot, -1, null, item.ChestId, item.ItemSlot);
    }

    private bool CanCopy(PlayerId player, Native.Item? item) =>
        item is not { type: > 0, stack: > 0 } || players.CanGiveItem(player, item.type);

    private bool CanRead(Native.Player player, Native.Chest chest) =>
        NativeContainerRegistry.ValidStorage(chest) &&
        NativeContainerRegistry.TryOriginAt(chest.x, chest.y, out var origin) && origin.X == chest.x && origin.Y == chest.y &&
        (!sealDressers || !NativeContainerRegistry.IsDresser(chest.x, chest.y)) &&
        !Native.Chest.IsLocked(chest.x, chest.y) &&
        player.IsInTileInteractionRange(chest.x, chest.y, Native.DataStructures.TileReachCheckSettings.Simple);
}
