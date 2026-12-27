using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Regions;

public sealed partial class PlayerGameplayIntentPolicy
{
    private static readonly PacketProcessingDecision SuppressedSync = new(PacketDecisionKind.Handled, "packet.sync_policy");
    private readonly ulong syncSeed = (ulong)Random.Shared.NextInt64();

    private PacketProcessingDecision ProcessSync(scoped in PacketProcessingContext<PacketView> context, PlayerId id)
    {
        var player = Resolve(id, context.ConnectionId, out _);
        if (player?.SessionId is not { } session) return PacketProcessingDecision.Reject("packet.sync_policy.session_unavailable");
        int? slot = context.Packet.PacketType == PacketTypes.PlayerSlot ? context.Packet.AsPlayerSlotView().SlotId : null;
        // World-local duplicate detection only. Never expose payload bytes or hash login traffic.
        ulong signature = syncSeed;
        foreach (byte value in context.Packet.PayloadSpan)
            signature = unchecked((signature ^ value) * 1099511628211UL);
        var decision = ObserveAndDecide(new PlayerStateSyncRequest(world, id, session, slot, signature), player, false, true, "packet.sync_policy");
        // A coalesced state update is ordinary traffic, not a security incident.
        return decision.Reason == "packet.sync_policy.denied" ? SuppressedSync : decision;
    }

    private PacketProcessingDecision ProcessProjectile(scoped in PacketProcessingContext<PacketView> context, PlayerId id)
    {
        var player = Resolve(id, context.ConnectionId, out var live);
        if (player?.SessionId is not { } session) return PacketProcessingDecision.Reject("packet.projectile_policy.session_unavailable");
        var p = context.Packet.AsProjectileNewView();
        var shot = new WorldProjectileSnapshot(p.Key.ToInt32(), p.Type, p.Key.Spawner, new(p.PositionX, p.PositionY),
            p.VelocityX, p.VelocityY, p.Damage, p.KnockBack, p.AI0, p.AI1, p.AI2, projectileDefaults?.Invoke(p.Type) ?? default);
        return ObserveAndDecide(new ProjectileSyncRequest(world, id, session, shot, live.MaxMinions, live.MaxSentries),
            player, false, true, "packet.projectile_policy");
    }

    private static double DistanceSquared(PlayerPosition origin, float x, float y)
    {
        double dx = (double)x - origin.X, dy = (double)y - origin.Y;
        return (dx * dx + dy * dy) / 256;
    }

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
                change = new(world, id, session, PlayerItemChangeKind.NewWorldDrop, drop.ItemIndex, drop.ItemNetId, drop.Stack, drop.Prefix)
                { DropDistanceSquared = DistanceSquared(player.Position, drop.PositionX, drop.PositionY) };
                break;
            default:
                var update = context.Packet.AsUpdateItemDropView();
                if (update.ItemIndex != 400) return PacketProcessingDecision.Allow;
                change = new(world, id, session, PlayerItemChangeKind.NewWorldDrop, update.ItemIndex, update.ItemNetId, update.Stack, update.Prefix)
                { DropDistanceSquared = DistanceSquared(player.Position, update.PositionX, update.PositionY) };
                break;
        }
        var decision = ObserveAndDecide(change, player, false, true, "packet.item_policy");
        if (decision.Kind != PacketDecisionKind.Allow && Capture(player).HasValue) correctItem?.Invoke(player, change);
        return decision;
    }
}
