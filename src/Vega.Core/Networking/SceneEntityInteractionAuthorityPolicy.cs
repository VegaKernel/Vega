using System.Buffers.Binary;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Networking;

public sealed class SceneEntityInteractionAuthorityPolicy(ISceneVisibilityRuntime visibility, WorldId? ownedWorld = null,
    IWorldInteractionState? state = null)
    : IPacketProcessor<PacketView>
{
    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound ||
            context.PlayerId is not { } playerId ||
            (!visibility.HasAssignments && !visibility.HasArenas))
        {
            return PacketProcessingDecision.Allow;
        }

        var world = ownedWorld ?? WorldId.Primary;
        // Both packets lead with the target slot. Leave decoding and validation to the native policies.
        if (context.Packet.PacketType is PacketTypes.PlayerHurtV2 or PacketTypes.PlayerAddBuff &&
            context.Packet.PayloadSpan is [var target, ..] && !visibility.CanInteract(world, playerId, new(target)))
            return PacketProcessingDecision.Reject("scene.cross_room_interaction");

        if (TryResolve(context.Packet, out SceneEntity entity))
        {
            if (!visibility.CanObserve(world, playerId, entity))
                return PacketProcessingDecision.Reject("scene.hidden_entity_interaction");
            if (visibility.HasArenas)
            {
                if (!Allowed(world, playerId, state?.ActiveNpcPosition(entity.Id)))
                    return PacketProcessingDecision.Reject("scene.cross_room_interaction");
                if (context.Packet.PacketType == PacketTypes.UpdateNPCHome)
                {
                    var home = context.Packet.AsUpdateNPCHomeView();
                    // The eviction request has no destination. All other requests call moveRoom.
                    if (home.Homeless != 1 && !visibility.CanAccessArea(world, playerId, new(home.HomeTileX, home.HomeTileY, 1, 1)))
                        return PacketProcessingDecision.Reject("scene.cross_room_interaction");
                }
            }
        }
        else if (visibility.HasArenas)
        {
            var packet = context.Packet;
            switch (packet.PacketType)
            {
                case PacketTypes.ProjectileNew:
                    var shot = packet.AsProjectileNewView();
                    if (!Allowed(world, playerId, shot.PositionX, shot.PositionY))
                        return PacketProcessingDecision.Reject("scene.cross_room_projectile");
                    break;
                case PacketTypes.ItemDrop:
                    var drop = packet.AsItemDropView();
                    return CheckItem(world, playerId, drop.ItemIndex, drop.PositionX, drop.PositionY, drop.ItemNetId != 0);
                case PacketTypes.UpdateItemDrop:
                    var update = packet.AsUpdateItemDropView();
                    return CheckItem(world, playerId, update.ItemIndex, update.PositionX, update.PositionY, update.ItemNetId != 0);
                case PacketTypes.SyncItemPosition:
                    var move = packet.AsSyncItemPositionView();
                    return CheckItem(world, playerId, move.ItemId, move.PositionX, move.PositionY, true);
                case PacketTypes.SyncItemDespawn when packet.PayloadSpan.Length >= 2:
                    return CheckItem(world, playerId, BinaryPrimitives.ReadInt16LittleEndian(packet.PayloadSpan), 0, 0, false);
                // RemoveItemOwner only relinquishes a reservation. It must survive a room change.
            }
        }
        return PacketProcessingDecision.Allow;
    }

    private PacketProcessingDecision CheckItem(WorldId world, PlayerId player, int index, float x, float y, bool hasDestination)
    {
        // Never allow a client to pull a foreign item into its room by supplying a local destination.
        bool existing = index != WorldItemSyncSanityPolicy.MaximumItemIndex;
        if (existing && !Allowed(world, player, state?.DroppedItemPosition(index)) ||
            hasDestination && !Allowed(world, player, x, y))
            return PacketProcessingDecision.Reject("scene.cross_room_item");
        return PacketProcessingDecision.Allow;
    }

    private bool Allowed(WorldId world, PlayerId player, WorldTilePosition? tile) =>
        tile is { } point && visibility.CanAccessArea(world, player, new(point.X, point.Y, 1, 1));

    private bool Allowed(WorldId world, PlayerId player, float x, float y) =>
        float.IsFinite(x) && float.IsFinite(y) &&
        visibility.CanAccessArea(world, player, new((int)(x / 16), (int)(y / 16), 1, 1));

    private static bool TryResolve(PacketView packet, out SceneEntity entity)
    {
        switch (packet.PacketType)
        {
            case PacketTypes.NpcStrike:
                entity = new SceneEntity(SceneEntityKind.Npc, packet.AsNpcStrikeView().NpcSlot);
                return true;
            case PacketTypes.NpcItemStrike:
                entity = new SceneEntity(SceneEntityKind.Npc, packet.AsNpcItemStrikeView().NpcId);
                return true;
            case PacketTypes.NpcTalk:
                // -1 closes a conversation and does not target an entity.
                int target = packet.AsNpcTalkView().NpcTalkTarget;
                entity = new(SceneEntityKind.Npc, target);
                return target >= 0;
            case PacketTypes.CatchNPC:
                entity = new(SceneEntityKind.Npc, packet.AsCatchNPCView().NpcId);
                return true;
            case PacketTypes.NpcAddBuff:
                entity = new(SceneEntityKind.Npc, packet.AsNpcAddBuffView().NpcId);
                return true;
            case PacketTypes.RequestNPCBuffRemoval:
                entity = new(SceneEntityKind.Npc, packet.AsRequestNPCBuffRemovalView().NpcId);
                return true;
            case PacketTypes.UpdateNPCName:
                entity = new(SceneEntityKind.Npc, packet.AsUpdateNPCNameView().NpcId);
                return true;
            case PacketTypes.UpdateNPCHome:
                entity = new(SceneEntityKind.Npc, packet.AsUpdateNPCHomeView().NpcId);
                return true;
            case PacketTypes.ProjectileDestroy:
                // The player's wire key.Index is not a native server slot.
                // Normal projectile ownership validation is authoritative:
                // a client must be able to retire its own local projectile,
                // even if its outgoing presentation is restricted.
                entity = default;
                return false;
            default:
                entity = default;
                return false;
        }
    }
}
