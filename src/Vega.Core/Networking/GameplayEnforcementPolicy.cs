using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Authorization;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;

namespace Vega.Core.Networking;

public sealed class GameplayEnforcementPolicy : IPacketProcessor<PacketView>, IDisposable
{
    private readonly object sync = new();
    private readonly GameplayEnforcementOptions options;
    private readonly IPlayerAuthorizationService authorization;
    private readonly IPlayerDirectory players;
    private readonly IPlayerSessionLifecycle sessions;
    private readonly Func<PlayerId, bool> isDead;
    private readonly Action<PacketProcessingContext<PacketView>>? observeDistantClick;
    private readonly Dictionary<PlayerId, DateTimeOffset> lastDeaths = [];
    private bool disposed;

    public GameplayEnforcementPolicy(
        GameplayEnforcementOptions options,
        IPlayerAuthorizationService authorization,
        IPlayerDirectory players,
        IPlayerSessionLifecycle sessions, Func<PlayerId, bool> isDead,
        Action<PacketProcessingContext<PacketView>>? observeDistantClick = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        this.players = players ?? throw new ArgumentNullException(nameof(players));
        this.isDead = isDead;
        this.observeDistantClick = observeDistantClick;
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        sessions.Closed += OnSessionClosed;
    }

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound || context.PlayerId is not PlayerId playerId)
            return PacketProcessingDecision.Allow;
        var type = context.Packet.PacketType;
        if (options.PreventDeadModification && ChangesWorld(type) && isDead(playerId))
            return DeadModification;
        if (ExceedsDamageCap(context.Packet, playerId.Slot) && !authorization.HasPermission(playerId, "vega.ignore.damage"))
            return DamageExceeded;
        if (!options.Enabled || authorization.HasPermission(playerId, options.BypassPermission))
        {
            return PacketProcessingDecision.Allow;
        }

        players.TryGet(playerId, out PlayerSnapshot? player);
        if (context.Packet.PacketType == PacketTypes.PlayerUpdate &&
            options.RejectLivingGhost &&
            player is { IsDead: false } &&
            (context.Packet.AsPlayerUpdateView().MovementFlags & UpdatePlayerMovementFlags.IsGhost) != 0 &&
            (players is not IPlayerGhostAppearance ghosts || !ghosts.HasNativeGhostMode(player)))
        {
            return PacketProcessingDecision.Reject("packet.gameplay.living_ghost");
        }

        if (context.Packet.PacketType == PacketTypes.SpectatePlayer &&
            options.RestrictSpectateToDeadPlayers &&
            player is { IsDead: false } &&
            context.Packet.AsSpectatePlayerView().TargetPlayerId >= 0)
        {
            return PacketProcessingDecision.Reject("packet.gameplay.spectate_while_alive");
        }

        if (context.Packet.PacketType == PacketTypes.PlayerDeathV2 &&
            options.MinimumDeathIntervalMilliseconds > 0 &&
            IsRepeatedDeath(playerId, context.Timestamp))
        {
            return PacketProcessingDecision.Reject("packet.gameplay.repeated_death");
        }

        if (player is null || options.MaximumInteractionDistanceTiles <= 0 ||
            !BeyondReach(context.Packet, player.Position, options.MaximumInteractionDistanceTiles))
            return PacketProcessingDecision.Allow;

        if (type is PacketTypes.Tile or PacketTypes.MassWireOperation)
            observeDistantClick?.Invoke(context);
        return PacketProcessingDecision.Reject("packet.gameplay.interaction_too_far");
    }

    private static readonly PacketProcessingDecision DeadModification = PacketProcessingDecision.Reject("packet.gameplay.dead_modification");
    private static readonly PacketProcessingDecision DamageExceeded = PacketProcessingDecision.Reject("packet.combat.damage_limit");

    private bool ExceedsDamageCap(PacketView packet, int slot)
    {
        switch (packet.PacketType)
        {
            case PacketTypes.NpcStrike:
                return packet.AsNpcStrikeView().Damage >= options.MaxDamage;
            case PacketTypes.ProjectileNew:
                var projectile = packet.AsProjectileNewView();
                return projectile.Damage > options.MaxProjDamage || projectile.OriginalDamage > options.MaxProjDamage;
            case PacketTypes.PlayerHurtV2:
                var hit = packet.AsPlayerHurtV2View();
                return hit.PlayerId != slot && hit.Damage > options.MaxDamage;
            default:
                return false;
        }
    }

    private static bool ChangesWorld(PacketTypes type) => type is PacketTypes.Tile or PacketTypes.TileSendSquare or
        PacketTypes.PlaceObject or PacketTypes.PaintTile or PacketTypes.PaintWall or PacketTypes.LiquidSet or
        PacketTypes.MassWireOperation or PacketTypes.PlaceChest or PacketTypes.SignNew or PacketTypes.PlaceTileEntity or
        PacketTypes.PlaceItemFrame or PacketTypes.TELeashedEntityAnchorPlaceItem or PacketTypes.GemLockToggle or PacketTypes.DoorUse;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        sessions.Closed -= OnSessionClosed;
        lock (sync)
        {
            lastDeaths.Clear();
        }

        disposed = true;
    }

    private bool IsRepeatedDeath(PlayerId playerId, DateTimeOffset timestamp)
    {
        lock (sync)
        {
            bool repeated = lastDeaths.TryGetValue(playerId, out DateTimeOffset previous) &&
                timestamp >= previous &&
                timestamp - previous < TimeSpan.FromMilliseconds(options.MinimumDeathIntervalMilliseconds);
            if (!repeated)
            {
                lastDeaths[playerId] = timestamp;
            }

            return repeated;
        }
    }

    private static bool BeyondReach(PacketView packet, PlayerPosition position, int maximumTiles)
    {
        if (packet.PacketType == PacketTypes.MassWireOperation)
        {
            var wire = packet.AsMassWireOperationView();
            return !IsWithinDistance(position, wire.StartX, wire.StartY, maximumTiles) ||
                !IsWithinDistance(position, wire.EndX, wire.EndY, maximumTiles);
        }
        (int tileX, int tileY) = packet.PacketType switch
        {
            PacketTypes.Tile => (packet.AsTileView().TileX, packet.AsTileView().TileY),
            PacketTypes.PlaceObject => (packet.AsPlaceObjectView().X, packet.AsPlaceObjectView().Y),
            PacketTypes.DoorUse => (packet.AsDoorUseView().TileX, packet.AsDoorUseView().TileY),
            PacketTypes.PaintTile => (packet.AsPaintTileView().X, packet.AsPaintTileView().Y),
            PacketTypes.PaintWall => (packet.AsPaintWallView().X, packet.AsPaintWallView().Y),
            PacketTypes.SignRead => (packet.AsSignReadView().X, packet.AsSignReadView().Y),
            PacketTypes.SignNew => (packet.AsSignNewView().X, packet.AsSignNewView().Y),
            PacketTypes.PlaceChest => (packet.AsPlaceChestView().TileX, packet.AsPlaceChestView().TileY),
            PacketTypes.LiquidSet => (packet.AsLiquidSetView().X, packet.AsLiquidSetView().Y),
            _ => (int.MinValue, int.MinValue)
        };
        return tileX != int.MinValue && !IsWithinDistance(position, tileX, tileY, maximumTiles);
    }

    private static bool IsWithinDistance(
        PlayerPosition position,
        int tileX,
        int tileY,
        int maximumTiles)
    {
        float playerTileX = position.X / 16f;
        float playerTileY = position.Y / 16f;
        return MathF.Abs(playerTileX - tileX) <= maximumTiles &&
            MathF.Abs(playerTileY - tileY) <= maximumTiles;
    }

    private void OnSessionClosed(PlayerSessionClosed closed)
    {
        lock (sync)
        {
            lastDeaths.Remove(closed.PlayerId);
        }
    }
}
