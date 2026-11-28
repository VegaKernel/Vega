using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Regions;

public sealed partial class PlayerGameplayIntentPolicy
{
    private PacketProcessingDecision ProcessItem(scoped in PacketProcessingContext<PacketView> context, PlayerId id)
    {
        // The initial character upload precedes world entry and has no playing session yet.
        if (!players.TryGet(id, out var snapshot) || snapshot?.Connection?.LoginPhase != ConnectionLoginPhase.FullyConnected)
            return PacketProcessingDecision.Allow;
        var player = Resolve(id, context.ConnectionId, out _);
        if (player?.SessionId is not { } session) return PacketProcessingDecision.Reject("packet.item_policy.session_unavailable");
        PlayerItemChangeRequest change;
        switch (context.Packet.PacketType)
        {
            case PacketTypes.PlayerSlot:
                var inv = context.Packet.AsPlayerSlotView();
                change = new(world, id, session, PlayerItemChangeKind.InventorySlot, inv.SlotId, inv.ItemNetId, inv.Stack, inv.Prefix);
                break;
            case PacketTypes.ChestItem:
                var chest = context.Packet.AsChestItemView();
                change = new(world, id, session, PlayerItemChangeKind.ChestSlot, chest.ItemSlot, chest.ItemNetId, chest.Stack, chest.Prefix, chest.ChestId);
                break;
            case PacketTypes.ItemDrop:
                var drop = context.Packet.AsItemDropView();
                if (drop.ItemIndex != 400) return PacketProcessingDecision.Allow;
                change = new(world, id, session, PlayerItemChangeKind.NewWorldDrop, drop.ItemIndex, drop.ItemNetId, drop.Stack, drop.Prefix);
                break;
            default:
                var update = context.Packet.AsUpdateItemDropView();
                if (update.ItemIndex != 400) return PacketProcessingDecision.Allow;
                change = new(world, id, session, PlayerItemChangeKind.NewWorldDrop, update.ItemIndex, update.ItemNetId, update.Stack, update.Prefix);
                break;
        }
        var decision = ObserveAndDecide(change, player, false, true, "packet.item_policy");
        if (decision.Kind != PacketDecisionKind.Allow && Capture(player).HasValue) correctItem?.Invoke(player, change);
        return decision;
    }
}
