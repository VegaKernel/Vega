using System.Buffers.Binary;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Terraria.ObjectData;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Main = Terraria.Main;
using NetMessage = Terraria.NetMessage;

namespace Vega.Terraria.Hooking;

/// <summary>Reconciles ordinary client prediction after a denied content action.</summary>
internal sealed class RejectedContentStateCorrection
{
    private readonly RejectedNpcStateCorrection npc = new();

    // A predicted killing blow hides the NPC locally regardless of which policy rejected it.
    internal static bool ShouldRestore(PacketTypes type, string? reason) =>
        type is PacketTypes.PlayerSlot or PacketTypes.ChestItem or PacketTypes.SyncLoadout ||
        type == PacketTypes.SyncItemDespawn && reason == "scene.cross_room_item" ||
        type is PacketTypes.NpcStrike or PacketTypes.NpcItemStrike or PacketTypes.NpcAddBuff ||
        reason is "restriction.item_use" or "restriction.projectile" or "restriction.tile" or "scene.cross_room_projectile" or
            "packet.projectile_policy.denied" or "packet.projectile_policy.failed";

    internal static void ReturnPickup(int slot, ReadOnlySpan<byte> payload)
    {
        if (!TerrariaInboundPacketRates.IsWorldItemAcknowledgement((int)PacketTypes.SyncItemDespawn, slot, payload)) return;
        int index = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        var item = Main.item[index];
        item.playerIndexTheItemIsReservedFor = Main.maxPlayers;
        item.timeSinceTheItemHasBeenReservedForSomeone = 0;
        NetMessage.TrySendData((int)PacketTypes.ItemDrop, slot, -1, null, index);
        NetMessage.TrySendData((int)PacketTypes.ItemOwner, -1, -1, null, index);
    }

    internal void Restore(PacketView packet, int slot, string? reason)
    {
        switch (packet.PacketType)
        {
            case PacketTypes.PlayerSlot:
            case PacketTypes.ChestItem:
            case PacketTypes.SyncLoadout:
                RestoreInventory(packet, slot);
                break;
            case PacketTypes.SyncItemDespawn:
                ReturnPickup(slot, packet.PayloadSpan);
                break;
            case PacketTypes.ProjectileNew:
                var projectile = packet.AsProjectileNewView();
                if (projectile.Key.Spawner != slot) return;
                int key = projectile.Key.ToInt32();
                // Remove only this client's prediction. If the same live native
                // projectile was admitted before a ban, retire its exact identity too.
                if (reason is "restriction.projectile" or "scene.cross_room_projectile" &&
                    NativeEntityVisibilityProjection.TryResolveProjectile(key, out var entity) &&
                    Main.projectile[entity.Id] is { active: true } live && live.owner == slot && live.type == projectile.Type)
                {
                    live.Despawn();
                    NetMessage.SendData((int)PacketTypes.ProjectileDestroy, -1, -1, null, key, float.NaN, float.NaN);
                }
                else NetMessage.SendData((int)PacketTypes.ProjectileDestroy, slot, -1, null, key, float.NaN, float.NaN);
                break;
            case PacketTypes.Tile:
                var tile = packet.AsTileView();
                RestoreTile(slot, tile.TileX, tile.TileY,
                    tile.Action is TileAction.PlaceTile or TileAction.ReplaceTile ? tile.Value : -1, tile.Style, 0);
                break;
            case PacketTypes.PlaceObject:
                var placed = packet.AsPlaceObjectView();
                RestoreTile(slot, placed.X, placed.Y, placed.Type, placed.Style, placed.Alternate);
                break;
            case PacketTypes.PlaceChest:
                var chest = packet.AsPlaceChestView();
                TerrariaPlayerBoundary.CorrectBuildInteraction(slot, new(chest.TileX - 2, chest.TileY - 2), new(chest.TileX + 2, chest.TileY + 2));
                break;
            case PacketTypes.TileSendSquare:
                var square = packet.AsTileSendSquareView();
                TerrariaPlayerBoundary.CorrectBuildInteraction(slot, new(square.TileX, square.TileY),
                    new(square.TileX + square.Width - 1, square.TileY + square.Height - 1));
                break;
            default:
                npc.TryRestore(packet, slot);
                break;
        }
    }

    private static void RestoreInventory(PacketView packet, int slot)
    {
        NetworkDeliveryMetrics.InventoryRejected.Add(1);
        if ((uint)slot >= Main.maxPlayers || Main.player[slot] is not { active: true } player) return;
        int owner = slot, index;
        switch (packet.PacketType)
        {
            case PacketTypes.PlayerSlot:
                var change = packet.AsPlayerSlotView();
                index = change.SlotId;
                if (change.PlayerId != slot || (uint)index >= TerrariaPacketSecurityLimits.CharacterSlotCount) return;
                break;
            case PacketTypes.ChestItem:
                var chest = packet.AsChestItemView();
                owner = chest.ChestId;
                index = chest.ItemSlot;
                // A denied packet cannot be used to read a different or unopened chest.
                if (player.chest != owner || (uint)owner >= Main.chest.Length ||
                    Main.chest[owner]?.item is not { } items || (uint)index >= items.Length) return;
                break;
            default:
                if (new SyncLoadoutView(packet).PlayerId != slot) return;
                index = player.CurrentLoadoutIndex;
                break;
        }
        // Native serialization reads the current item. Never echo the rejected stack or prefix.
        NetMessage.SendData((int)packet.PacketType, slot, -1, null, owner, index);
        NetworkDeliveryMetrics.InventoryResync.Add(1);
    }

    private static void RestoreTile(int slot, int x, int y, int type, int style, int alternate)
    {
        WorldTilePosition first = new(x, y), last = first;
        if (type >= 0 && type < Main.tileFrameImportant.Length && Main.tileFrameImportant[type] &&
            TileObjectData.GetTileData(type, style, alternate) is { } data)
        {
            first = new(x - data.Origin.X, y - data.Origin.Y);
            last = new(first.X + data.Width - 1, first.Y + data.Height - 1);
        }
        TerrariaPlayerBoundary.CorrectBuildInteraction(slot, first, last);
    }
}
