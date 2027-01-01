using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Regions;

/// <summary>Host-only current native state, captured after revalidating an exact player snapshot.</summary>
public readonly record struct CurrentPlayerIntentState(PlayerPosition Position, bool IsHostile, int Team, int MaxMinions = 0, int MaxSentries = 0);

/// <summary>Supplementary typed plugin restrictions. Register after built-in checks; a plugin may only deny.</summary>
public sealed partial class PlayerGameplayIntentPolicy(IPlayerDirectory players, IWorldInteractionState interactions,
    IWorldGameplayEvents events, IGameThreadDispatcher dispatcher, WorldId world, Func<PlayerSnapshot, CurrentPlayerIntentState?> currentState,
    IOperationsLogger logger, Action<PlayerSnapshot, PlayerItemChangeRequest>? correctItem = null,
    Func<int, ProjectileTraits>? projectileDefaults = null) : IPacketProcessor<PacketView>
{
    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound || context.PlayerId is not { } id) return PacketProcessingDecision.Allow;
        if (context.Packet.PacketType is PacketTypes.PlayerSlot or PacketTypes.ChestItem or PacketTypes.ItemDrop or PacketTypes.UpdateItemDrop &&
            events.HasPolicies<PlayerItemChangeRequest>())
        {
            var itemDecision = ProcessItem(in context, id);
            if (itemDecision.Kind != PacketDecisionKind.Allow) return itemDecision;
        }
        if (context.Packet.PacketType == PacketTypes.ProjectileNew)
            return events.HasPolicies<ProjectileSyncRequest>() ? ProcessProjectile(in context, id) : PacketProcessingDecision.Allow;
        if (context.Packet.PacketType is PacketTypes.PlayerSlot or PacketTypes.PlayerInfo)
            return events.HasPolicies<PlayerStateSyncRequest>() ? ProcessSync(in context, id) : PacketProcessingDecision.Allow;
        if (context.Packet.PacketType is PacketTypes.TogglePvp or PacketTypes.PlayerTeam or PacketTypes.TeamChangeFromUI)
            return ProcessPvp(in context, id);
        bool restricted = events.HasPolicies<PlayerTileInteractionEvent>();
        bool observed = events.HasSubscribers<PlayerTileInteractionEvent>();
        bool committed = events.HasSubscribers<PlayerTileChangesCommittedEvent>() || events.HasSubscribers<FallingBlockLandedEvent>() ||
            (context.Packet.PacketType is PacketTypes.TileSendSquare or PacketTypes.PlaceTileEntity && events.AdditionalPylonPolicy is not null) ||
            (context.Packet.PacketType == PacketTypes.Tile && events.IceRodPolicy is not null);
        if ((!restricted && !observed && !committed) ||
            TileInteractionArea.FromPacket(context.Packet, interactions) is not { } target) return PacketProcessingDecision.Allow;

        PlayerSnapshot? player = Resolve(id, context.ConnectionId, out _);
        if (player?.SessionId is not { } session)
            return restricted ? PacketProcessingDecision.Reject("packet.tile_policy.session_unavailable") : PacketProcessingDecision.Allow;

        var intent = DescribeInteraction(context.Packet, target, id, session);
        var decision = ObserveAndDecide(intent, player, observed, restricted, "packet.tile_policy");
        if (committed && decision.Kind == PacketDecisionKind.Allow)
        {
            try { events.Publish(new PlayerTileInteractionAcceptedEvent(intent)); }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "gameplay-intent", ServerText("Unable to observe accepted tile interaction."), ex); }
        }
        return decision;
    }

    private PlayerTileInteractionEvent DescribeInteraction(PacketView packet, TileInteractionArea target, PlayerId id, PlayerSessionId session)
    {
        var (operation, contentType) = DescribeEdit(packet);
        return new(world, id, session, Kind(packet.PacketType), target.Access, target.Start, target.End, operation, contentType)
        { Details = DescribeAction(packet) };
    }

    internal bool ShowBuildPermissionWarning(PacketView packet, TileInteractionArea target, PlayerSnapshot player)
    {
        if (packet.PacketType != PacketTypes.Tile || player.SessionId is not { } session || !events.HasPolicies<BuildPermissionWarning>())
            return true;
        var blocked = DescribeInteraction(packet, target, player.Id, session) with { BlockedByProtection = true };
        try { return events.Allows(new BuildPermissionWarning(blocked)); }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "gameplay-intent", ServerText("Build warning policy failed."), ex);
            return true;
        }
    }

    // Only notify observers. Never publish a commit or run mutation policies for a rejected edit.
    internal void ObserveProtectedClick(scoped in PacketProcessingContext<PacketView> context, TileInteractionArea target)
    {
        if (!events.HasSubscribers<PlayerTileInteractionEvent>() || context.PlayerId is not { } id ||
            Resolve(id, context.ConnectionId, out _)?.SessionId is not { } session) return;
        try { events.Publish(DescribeInteraction(context.Packet, target, id, session) with { BlockedByProtection = true }); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "gameplay-intent", ServerText("Gameplay intent observation failed."), ex); }
    }

    /// <summary>One candidate in a native nearby operation. Exclusion must not cancel the entire request.</summary>
    public bool AllowsNearbyChest(PlayerSnapshot player, WorldTilePosition origin, string action)
    {
        if (!dispatcher.IsGameThread || player.WorldId != world || player.SessionId is not { } session) return false;
        bool restricted = events.HasPolicies<PlayerTileInteractionEvent>();
        bool observed = events.HasSubscribers<PlayerTileInteractionEvent>();
        if (!restricted && !observed) return true;
        var intent = new PlayerTileInteractionEvent(world, player.Id, session, TileInteractionKind.Container,
            TileInteractionAccess.Use, origin, origin) { Details = new(action) };
        return ObserveAndDecide(intent, player, observed, restricted, "packet.tile_policy").Kind == PacketDecisionKind.Allow;
    }

    private PacketProcessingDecision ProcessPvp(scoped in PacketProcessingContext<PacketView> context, PlayerId id)
    {
        bool restricted = events.HasPolicies<PlayerPvpChangeRequestedEvent>();
        bool observed = events.HasSubscribers<PlayerPvpChangeRequestedEvent>();
        if (!restricted && !observed) return PacketProcessingDecision.Allow;
        PlayerSnapshot? player = Resolve(id, context.ConnectionId, out var live);
        if (player?.SessionId is not { } session)
            return restricted ? PacketProcessingDecision.Reject("packet.pvp_policy.session_unavailable") : PacketProcessingDecision.Allow;

        bool? hostile = context.Packet.PacketType == PacketTypes.TogglePvp ? context.Packet.AsTogglePvpView().PvpEnabled : null;
        int? team = context.Packet.PacketType switch
        {
            PacketTypes.PlayerTeam => context.Packet.AsPlayerTeamView().Team,
            PacketTypes.TeamChangeFromUI => context.Packet.AsTeamChangeFromUIView().Team,
            _ => null
        };
        return ObserveAndDecide(new PlayerPvpChangeRequestedEvent(world, id, session, live.Position,
            hostile.HasValue ? PlayerPvpChangeKind.Hostility : PlayerPvpChangeKind.Team, live.IsHostile, live.Team,
            hostile, team), player, observed, restricted, "packet.pvp_policy");
    }

    private PlayerSnapshot? Resolve(PlayerId id, ConnectionId connectionId, out CurrentPlayerIntentState live)
    {
        live = default;
        if (!dispatcher.IsGameThread || !players.TryGet(id, out var player) || player is not { SessionId: not null } ||
            player.WorldId != world || player.Connection is not { LoginPhase: ConnectionLoginPhase.FullyConnected } connection ||
            connection.ConnectionId != connectionId || Capture(player) is not { } state) return null;
        live = state;
        return player;
    }

    private PacketProcessingDecision ObserveAndDecide<T>(T intent, PlayerSnapshot player, bool observed, bool restricted, string reason)
        where T : struct
    {
        // Host-internal subscribers may also exist; an observation failure must never break native processing.
        try { if (observed) events.Publish(intent); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "gameplay-intent", ServerText("Gameplay intent observation failed."), ex); }
        try
        {
            if (restricted && !events.Allows(intent)) return PacketProcessingDecision.Reject(reason + ".denied");
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "gameplay-intent", ServerText("Gameplay intent decision failed."), ex);
            return PacketProcessingDecision.Reject(reason + ".failed");
        }

        return Capture(player).HasValue ? PacketProcessingDecision.Allow : PacketProcessingDecision.Reject(reason + ".session_unavailable");
    }

    private CurrentPlayerIntentState? Capture(PlayerSnapshot player)
    {
        try { return currentState(player); }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "gameplay-intent", ServerText("Live gameplay intent session unavailable."), ex);
            return null;
        }
    }

    private static TileInteractionKind Kind(PacketTypes kind) => kind switch
    {
        PacketTypes.Tile => TileInteractionKind.Tile,
        PacketTypes.PlaceObject => TileInteractionKind.ObjectPlacement,
        PacketTypes.DoorUse => TileInteractionKind.Door,
        PacketTypes.PaintTile or PacketTypes.PaintWall => TileInteractionKind.Paint,
        PacketTypes.SignRead or PacketTypes.SignNew => TileInteractionKind.Sign,
        PacketTypes.ChestItem or PacketTypes.SyncChestSize or PacketTypes.ChestOpen or PacketTypes.PlaceChest or
            PacketTypes.ChestGetContents or PacketTypes.ChestName or PacketTypes.ChestUnlock => TileInteractionKind.Container,
        PacketTypes.LiquidSet => TileInteractionKind.Liquid,
        PacketTypes.PlaceTileEntity or PacketTypes.PlaceItemFrame or PacketTypes.RequestTileEntityInteraction or
            PacketTypes.TileEntityDisplayDollItemSync or PacketTypes.TileEntityHatRackItemSync or PacketTypes.FoodPlatterTryPlacing or
            PacketTypes.TEDeadCellsDisplayJar or PacketTypes.TELeashedEntityAnchorPlaceItem => TileInteractionKind.TileEntity,
        PacketTypes.MassWireOperation or PacketTypes.HitSwitch => TileInteractionKind.Wiring,
        _ => TileInteractionKind.Other
    };

    private static TileInteractionDetails DescribeAction(PacketView packet)
    {
        switch (packet.PacketType)
        {
            case PacketTypes.Tile:
                var tile = packet.AsTileView();
                return new(Enum.GetName(tile.Action), Style: tile.Style)
                {
                    HitOnly = tile.Value == 1 && tile.Action is TileAction.KillTile or TileAction.KillTileNoItem or TileAction.KillTileKeepTileType
                };
            case PacketTypes.PlaceObject:
                return new(nameof(PacketTypes.PlaceObject), Style: packet.AsPlaceObjectView().Style);
            case PacketTypes.PlaceChest:
                var chest = packet.AsPlaceChestView();
                return new(Enum.GetName(chest.Action), Style: chest.Style);
            case PacketTypes.PaintTile:
                var tilePaint = packet.AsPaintTileView();
                return new(nameof(PacketTypes.PaintTile), PaintColor: tilePaint.Color, Coating: tilePaint.Coat);
            case PacketTypes.PaintWall:
                var wallPaint = packet.AsPaintWallView();
                return new(nameof(PacketTypes.PaintWall), PaintColor: wallPaint.Color, Coating: wallPaint.Coat);
            case PacketTypes.MassWireOperation:
                return new(nameof(PacketTypes.MassWireOperation), Wiring: (WiringToolMode)packet.AsMassWireOperationView().ToolMode);
            default:
                return new(Enum.GetName(packet.PacketType));
        }
    }

    private static (TileEditOperation?, int?) DescribeEdit(PacketView packet)
    {
        if (packet.PacketType == PacketTypes.HitSwitch) return (TileEditOperation.Activate, null);
        if (packet.PacketType == PacketTypes.PlaceObject) return (TileEditOperation.PlaceTile, packet.AsPlaceObjectView().Type);
        if (packet.PacketType == PacketTypes.PlaceTileEntity) return (null, (int)packet.AsPlaceTileEntityView().EntityType);
        if (packet.PacketType == PacketTypes.TELeashedEntityAnchorPlaceItem) return (null, packet.AsTELeashedEntityAnchorPlaceItemView().ItemType);
        if (packet.PacketType != PacketTypes.Tile) return (null, null);
        var tile = packet.AsTileView();
        return tile.Action switch
        {
            TileAction.KillTile or TileAction.KillTileNoItem or TileAction.KillTileKeepTileType => (TileEditOperation.BreakTile, null),
            TileAction.PlaceTile => (TileEditOperation.PlaceTile, tile.Value),
            TileAction.ReplaceTile => (TileEditOperation.ReplaceTile, tile.Value),
            TileAction.KillWall => (TileEditOperation.BreakWall, null),
            TileAction.PlaceWall => (TileEditOperation.PlaceWall, tile.Value),
            TileAction.ReplaceWall => (TileEditOperation.ReplaceWall, tile.Value),
            TileAction.PlaceWire or TileAction.PlaceWire2 or TileAction.PlaceWire3 or TileAction.PlaceWire4 => (TileEditOperation.AddWire, null),
            TileAction.KillWire or TileAction.KillWire2 or TileAction.KillWire3 or TileAction.KillWire4 => (TileEditOperation.RemoveWire, null),
            TileAction.PlaceActuator => (TileEditOperation.AddActuator, null),
            TileAction.KillActuator => (TileEditOperation.RemoveActuator, null),
            TileAction.PoundTile or TileAction.SlopeTile or TileAction.PoundTileWithSlope => (TileEditOperation.ChangeShape, null),
            TileAction.FrameTrack => (TileEditOperation.FrameTrack, null),
            TileAction.Actuate => (TileEditOperation.Activate, null),
            TileAction.PokeLogicGate => (TileEditOperation.LogicGate, null),
            _ => (TileEditOperation.Other, null)
        };
    }
}
