using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Regions;

public sealed class RegionBuildAuthorizationPolicy(
    IRegionService regions,
    IPlayerDirectory players,
    IPlayerAuthorizationService authorization,
    IPlayerAccountSessionService? accountSessions = null,
    IWorldInteractionState? worldInteractions = null,
    WorldBuildProtection? worldProtection = null,
    RegionCommand? selection = null,
    Action<PlayerSnapshot, WorldTilePosition, WorldTilePosition, MessageDescriptor?>? correct = null,
    PlayerGameplayIntentPolicy? intents = null) : IPacketProcessor<PacketView>
{
    public const string BypassPermission = "vega.regions.bypass";
    public const string BuildPermission = "vega.world.modify";
    private readonly Dictionary<PlayerId, (PlayerSessionId? Session, long At)> warnings = [];

    /// <summary>Check the native chest origin using the same region rules as a direct open.</summary>
    public bool CanUseChest(PlayerSnapshot player, WorldTilePosition origin)
    {
        if (player.SessionId is null || !players.TryGet(player.Id, out var current) ||
            current?.SessionId != player.SessionId || current.WorldId != player.WorldId) return false;
        return BypassesRegions(current.Id) ||
            regions.TrySnapshotRegions(current.WorldId, out var snapshot) &&
            IsAllowed(RegionSnapshot.TopAt(snapshot, origin.X, origin.Y), current, current.Id, TileInteractionAccess.Use);
    }

    // An unowned world effect cannot borrow the permissions of a player currently in the slot.
    public bool CanEditTerrain(WorldId world, PlayerSnapshot? owner, SceneBounds bounds)
    {
        if (owner != null) return owner.WorldId == world && CanEditSection(owner, bounds);
        if (worldProtection?.AllowsUnownedEdit(bounds) == false || !regions.TrySnapshotRegions(world, out var snapshot))
            return false;
        if (snapshot.Count == 0) return true;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        for (int x = bounds.X; x < bounds.Right; x++)
            if (RegionSnapshot.TopAt(snapshot, x, y) is { } region &&
                (!region.Flags.TryGetValue("protected", out bool enabled) || enabled) &&
                (!region.Flags.TryGetValue("build", out bool everyone) || !everyone)) return false;
        return true;
    }

    public bool CanEditSection(PlayerSnapshot editor, SceneBounds bounds)
    {
        if (editor.SessionId is null || !players.TryGet(editor.Id, out var current) || current?.SessionId != editor.SessionId ||
            current.WorldId != editor.WorldId || !authorization.HasPermission(editor.Id, BuildPermission) ||
            worldProtection?.Evaluate(editor.WorldId, editor.Id, bounds.X, bounds.Y, bounds.Right - 1, bounds.Bottom - 1)
                is { Kind: not PacketDecisionKind.Allow }) return false;
        if (BypassesRegions(editor.Id)) return true;
        // Visit the exact top region once per cell only where a restricted region intersects the edit.
        if (!regions.TrySnapshotRegions(editor.WorldId, out var snapshot)) return false;
        foreach (var region in snapshot)
        {
            if (!bounds.TryIntersect(new(region.X, region.Y, region.Width, region.Height), out var area) ||
                IsAllowed(region, current, editor.Id, TileInteractionAccess.Build)) continue;
            for (int y = area.Y; y < area.Bottom; y++)
            for (int x = area.X; x < area.Right; x++)
                if (RegionSnapshot.TopAt(snapshot, x, y)?.Id == region.Id) return false;
        }
        return true;
    }

    private bool BypassesRegions(PlayerId player) => (authorization.HasPermission(player, BypassPermission) ||
        authorization.HasPermission(player, "vega.world.editregion")) && (accountSessions is null || accountSessions.TryGetAccount(player, out _));

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound ||
            context.PlayerId is not PlayerId playerId ||
            TileInteractionArea.FromPacket(context.Packet, worldInteractions) is not { } target)
        {
            return PacketProcessingDecision.Allow;
        }

        if (!players.TryGet(playerId, out PlayerSnapshot? player) || player is null)
        {
            return PacketProcessingDecision.Reject("packet.region.player_unavailable");
        }

        var (first, last, _) = target;
        bool rectangle = context.Packet.PacketType == PacketTypes.TileSendSquare;
        bool regionBypass = BypassesRegions(playerId);
        if (rectangle && (last.X - first.X >= 4 || last.Y - first.Y >= 4) &&
            !(regionBypass && authorization.HasPermission(playerId, "vega.ignore.sendtilesquare")))
            return PacketProcessingDecision.Reject("packet.region.invalid_tile_rectangle");

        if (TrySelect(in context, player, last))
            return new(PacketDecisionKind.Handled, "packet.region.point_selected");

        var result = Authorize(context.Packet, player, target, regionBypass, rectangle);
        if (result.Kind == PacketDecisionKind.Reject && context.Packet.PacketType is PacketTypes.Tile or PacketTypes.MassWireOperation)
            intents?.ObserveProtectedClick(in context, target);
        return result;
    }

    // The range guard runs before ordinary bounds checks. A valid selection consumes
    // the click, but the original packet must stay rejected and never mutate the world.
    public void ObserveDistantClick(scoped in PacketProcessingContext<PacketView> context, IPacketProcessor<PacketView> sanity)
    {
        if (context.Direction != PacketDirection.Inbound || context.PlayerId is not { } id ||
            context.Packet.PacketType is not (PacketTypes.Tile or PacketTypes.MassWireOperation) ||
            sanity.Process(in context).Kind != PacketDecisionKind.Allow ||
            TileInteractionArea.FromPacket(context.Packet, worldInteractions) is not { } target ||
            !players.TryGet(id, out var player) || player?.Connection?.ConnectionId != context.ConnectionId) return;
        if (!TrySelect(in context, player, target.End))
            intents?.ObserveProtectedClick(in context, target);
    }

    private bool TrySelect(scoped in PacketProcessingContext<PacketView> context, PlayerSnapshot player, WorldTilePosition point)
    {
        if (selection is null || context.Packet.PacketType is not (PacketTypes.Tile or PacketTypes.MassWireOperation) ||
            player.Connection?.ConnectionId != context.ConnectionId ||
            selection.SelectAt(player, point, authorization) is not { } selected) return false;
        correct?.Invoke(player, point, point, selected);
        return true;
    }

    private PacketProcessingDecision Authorize(PacketView packet, PlayerSnapshot player, TileInteractionArea target,
        bool regionBypass, bool rectangle)
    {
        var (first, last, interaction) = target;
        PlayerId playerId = player.Id;
        var footprint = GetObjectFootprint(packet, first.X, first.Y);
        if (footprint is { } area)
        {
            first = new(area.X, area.Y);
            last = new(area.Right - 1, area.Bottom - 1);
            rectangle = true;
        }

        if (interaction == TileInteractionAccess.Build)
        {
            if (!authorization.HasPermission(playerId, BuildPermission))
                return Deny("packet.build.permission", player, first, rectangle ? last : first,
                    intents?.ShowBuildPermissionWarning(packet, target, player) ?? true);
            var decision = worldProtection?.Evaluate(player.WorldId, playerId, first.X, first.Y, last.X, last.Y);
            if (decision is { Kind: not PacketDecisionKind.Allow })
                return Deny(decision.Reason!, player, first, rectangle ? last : first);
        }
        if (regionBypass) return PacketProcessingDecision.Allow;
        if (!regions.TrySnapshotRegions(player.WorldId, out var snapshot))
            return Deny(interaction == TileInteractionAccess.Use ? "packet.region.use_denied" : "packet.region.build_denied",
                player, first, rectangle ? last : first);

        if (packet.PacketType == PacketTypes.MassWireOperation)
        {
            return IsMassWireAllowed(snapshot, first.X, first.Y, last.X, last.Y, player, playerId)
                ? PacketProcessingDecision.Allow
                : Deny("packet.region.build_denied", player, first, first);
        }

        if (rectangle)
        {
            for (int x = first.X; x <= last.X; x++)
            for (int y = first.Y; y <= last.Y; y++)
                if (!IsAllowed(RegionSnapshot.TopAt(snapshot, x, y), player, playerId, interaction))
                    return Deny("packet.region.build_denied", player, first, last);
            return PacketProcessingDecision.Allow;
        }

        RegionSnapshot? start = RegionSnapshot.TopAt(snapshot, first.X, first.Y);
        RegionSnapshot? end = first == last
            ? start
            : RegionSnapshot.TopAt(snapshot, last.X, last.Y);
        return IsAllowed(start, player, playerId, interaction) &&
            IsAllowed(end, player, playerId, interaction)
            ? PacketProcessingDecision.Allow
            : Deny(interaction == TileInteractionAccess.Use ? "packet.region.use_denied" : "packet.region.build_denied", player, first, first);
    }

    private SceneBounds? GetObjectFootprint(PacketView packet, int x, int y)
    {
        if (worldInteractions is null) return null;
        if (packet.PacketType == PacketTypes.PlaceObject)
        {
            var placed = packet.AsPlaceObjectView();
            return worldInteractions.PlacementBounds(x, y, placed.Type, placed.Style, placed.Alternate);
        }
        if (packet.PacketType == PacketTypes.Tile && packet.AsTileView().Action is TileAction.KillTile or TileAction.KillTileNoItem or TileAction.KillTileKeepTileType or TileAction.ReplaceTile ||
            packet.PacketType == PacketTypes.PlaceChest && packet.AsPlaceChestView().Action is PlaceChestAction.KillChest or PlaceChestAction.KillChest2 or PlaceChestAction.KillDresser)
            return worldInteractions.ExistingObjectBounds(x, y);
        return null;
    }

    private PacketProcessingDecision Deny(string reason, PlayerSnapshot player, WorldTilePosition first, WorldTilePosition last, bool warn = true)
    {
        if (correct is not null)
        {
            MessageDescriptor? message = null;
            long now = Environment.TickCount64;
            if (warn && (!warnings.TryGetValue(player.Id, out var lastWarning) || lastWarning.Session != player.SessionId || now - lastWarning.At >= 2000))
            {
                warnings[player.Id] = (player.SessionId, now);
                message = MessageDescriptor.Warning(reason).WithDefaultText(reason switch
                {
                    "packet.build.disabled" => "Building is disabled on this world.",
                    "packet.build.permission" => "You do not have permission to build.",
                    "packet.build.spawn_protected" => "Spawn is protected.",
                    "packet.region.use_denied" => "This region is protected from use.",
                    _ => "This area is protected from building."
                });
            }
            correct(player, first, last, message);
        }
        return PacketProcessingDecision.Reject(reason);
    }

    private bool IsAllowed(
        RegionSnapshot? region,
        PlayerSnapshot player,
        PlayerId playerId,
        TileInteractionAccess interaction)
    {
        string? subject = accountSessions is null ? player.Name :
            accountSessions.TryGetAccount(playerId, out AccountSnapshot? account) ? account?.Name : null;
        if (region is null ||
            (region.Flags.TryGetValue("protected", out bool protectedFlag) && !protectedFlag) ||
            (region.Flags.TryGetValue(
                interaction == TileInteractionAccess.Use ? "use" : "build",
                out bool publicAccess) && publicAccess) ||
            (subject is not null && (string.Equals(region.Owner, subject, StringComparison.OrdinalIgnoreCase) ||
            region.Members.Contains(subject))))
        {
            return true;
        }

        return subject is not null && region.Groups.Count != 0 && authorization.GetEffectiveGroupName(playerId) is { } group &&
            region.Groups.Contains(group);
    }

    private bool IsMassWireAllowed(
        IReadOnlyList<RegionSnapshot> snapshot,
        int startX,
        int startY,
        int endX,
        int endY,
        PlayerSnapshot player,
        PlayerId playerId)
    {
        int minimumX = Math.Min(startX, endX);
        int maximumX = Math.Max(startX, endX);
        for (int x = minimumX; x <= maximumX; x++)
        {
            if (!IsAllowed(RegionSnapshot.TopAt(snapshot, x, startY), player, playerId, TileInteractionAccess.Build) ||
                !IsAllowed(RegionSnapshot.TopAt(snapshot, x, endY), player, playerId, TileInteractionAccess.Build))
            {
                return false;
            }
        }

        int minimumY = Math.Min(startY, endY);
        int maximumY = Math.Max(startY, endY);
        for (int y = minimumY; y <= maximumY; y++)
        {
            if (!IsAllowed(RegionSnapshot.TopAt(snapshot, startX, y), player, playerId, TileInteractionAccess.Build) ||
                !IsAllowed(RegionSnapshot.TopAt(snapshot, endX, y), player, playerId, TileInteractionAccess.Build))
            {
                return false;
            }
        }

        return true;
    }
}
