using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Networking;

public sealed class SceneEntityInteractionAuthorityPolicy(ISceneVisibilityRuntime visibility, WorldId? ownedWorld = null)
    : IPacketProcessor<PacketView>
{
    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound ||
            context.PlayerId is not { } playerId ||
            !visibility.HasAssignments)
        {
            return PacketProcessingDecision.Allow;
        }

        var world = ownedWorld ?? WorldId.Primary;
        // Both packets lead with the target slot. Leave decoding and validation to the native policies.
        if (context.Packet.PacketType is PacketTypes.PlayerHurtV2 or PacketTypes.PlayerAddBuff &&
            context.Packet.PayloadSpan is [var target, ..] && !visibility.CanInteract(world, playerId, new(target)))
            return PacketProcessingDecision.Reject("scene.cross_room_interaction");

        return !TryResolve(context.Packet, out SceneEntity entity) || visibility.CanObserve(world, playerId, entity)
            ? PacketProcessingDecision.Allow
            : PacketProcessingDecision.Reject("scene.hidden_entity_interaction");
    }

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
