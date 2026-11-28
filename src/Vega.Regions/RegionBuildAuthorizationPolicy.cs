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
    Action<PlayerSnapshot, WorldTilePosition, WorldTilePosition, MessageDescriptor?>? correct = null) : IPacketProcessor<PacketView>
{
    public const string BypassPermission = "vega.regions.bypass";
    public const string BuildPermission = "tshock.world.modify";
    private readonly Dictionary<PlayerId, (PlayerSessionId? Session, long At)> warnings = [];

    public bool CanEditSection(PlayerSnapshot editor, SceneBounds bounds)
    {
        if (editor.SessionId is null || !players.TryGet(editor.Id, out var current) || current?.SessionId != editor.SessionId ||
            current.WorldId != editor.WorldId || !authorization.HasPermission(editor.Id, BuildPermission) ||
            worldProtection?.Evaluate(editor.WorldId, editor.Id, bounds.X, bounds.Y, bounds.Right - 1, bounds.Bottom - 1)
                is { Kind: not PacketDecisionKind.Allow }) return false;
        if (BypassesRegions(editor.Id)) return true;
        // Visit the exact top region once per cell only where a restricted region intersects the edit.
        foreach (var region in regions.SnapshotRegions(editor.WorldId))
        {
            if (!bounds.TryIntersect(new(region.X, region.Y, region.Width, region.Height), out var area) ||
                IsAllowed(region, current, editor.Id, RegionInteraction.Build)) continue;
            for (int y = area.Y; y < area.Bottom; y++)
            for (int x = area.X; x < area.Right; x++)
                if (regions.FindTopRegion(editor.WorldId, x, y)?.Id == region.Id) return false;
        }
        return true;
    }

    private bool BypassesRegions(PlayerId player) => (authorization.HasPermission(player, BypassPermission) ||
        authorization.HasPermission(player, "tshock.world.editregion")) && (accountSessions is null || accountSessions.TryGetAccount(player, out _));

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound ||
            context.PlayerId is not PlayerId playerId ||
            !TryGetInteractionArea(worldInteractions,
                context.Packet,
                out int startX,
                out int startY,
                out int endX,
                out int endY,
                out RegionInteraction interaction))
        {
            return PacketProcessingDecision.Allow;
        }

        if (!players.TryGet(playerId, out PlayerSnapshot? player) || player is null)
        {
            return PacketProcessingDecision.Reject("packet.region.player_unavailable");
        }

        bool rectangle = context.Packet.PacketType == PacketTypes.TileSendSquare;
        bool regionBypass = BypassesRegions(playerId);
        if (rectangle && (endX - startX >= 4 || endY - startY >= 4) &&
            !(regionBypass && authorization.HasPermission(playerId, "tshock.ignore.sendtilesquare")))
            return PacketProcessingDecision.Reject("packet.region.invalid_tile_rectangle");

        var first = new WorldTilePosition(startX, startY);
        var last = new WorldTilePosition(endX, endY);
        if (context.Packet.PacketType is PacketTypes.Tile or PacketTypes.MassWireOperation &&
            selection is not null && player.Connection?.ConnectionId == context.ConnectionId &&
            selection.SelectAt(player, last, authorization) is { } selected)
        {
            correct?.Invoke(player, last, last, selected);
            return new(PacketDecisionKind.Handled, "packet.region.point_selected");
        }

        var footprint = GetObjectFootprint(context.Packet, startX, startY);
        if (footprint is { } area)
        {
            startX = area.X; startY = area.Y; endX = area.Right - 1; endY = area.Bottom - 1;
            first = new(startX, startY); last = new(endX, endY); rectangle = true;
        }

        if (interaction == RegionInteraction.Build)
        {
            if (!authorization.HasPermission(playerId, BuildPermission))
                return Deny("packet.build.permission", player, first, rectangle ? last : first);
            var decision = worldProtection?.Evaluate(player.WorldId, playerId, startX, startY, endX, endY);
            if (decision is { Kind: not PacketDecisionKind.Allow })
                return Deny(decision.Reason!, player, first, rectangle ? last : first);
        }
        if (regionBypass) return PacketProcessingDecision.Allow;

        if (context.Packet.PacketType == PacketTypes.MassWireOperation)
        {
            return IsMassWireAllowed(player.WorldId, startX, startY, endX, endY, player, playerId)
                ? PacketProcessingDecision.Allow
                : Deny("packet.region.build_denied", player, first, first);
        }

        if (rectangle)
        {
            for (int x = startX; x <= endX; x++)
            for (int y = startY; y <= endY; y++)
                if (!IsAllowed(regions.FindTopRegion(player.WorldId, x, y), player, playerId, interaction))
                    return Deny("packet.region.build_denied", player, first, last);
            return PacketProcessingDecision.Allow;
        }

        RegionSnapshot? start = regions.FindTopRegion(player.WorldId, startX, startY);
        RegionSnapshot? end = startX == endX && startY == endY
            ? start
            : regions.FindTopRegion(player.WorldId, endX, endY);
        return IsAllowed(start, player, playerId, interaction) &&
            IsAllowed(end, player, playerId, interaction)
            ? PacketProcessingDecision.Allow
            : Deny(interaction == RegionInteraction.Use ? "packet.region.use_denied" : "packet.region.build_denied", player, first, first);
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

    private PacketProcessingDecision Deny(string reason, PlayerSnapshot player, WorldTilePosition first, WorldTilePosition last)
    {
        if (correct is not null)
        {
            MessageDescriptor? message = null;
            long now = Environment.TickCount64;
            if (!warnings.TryGetValue(player.Id, out var lastWarning) || lastWarning.Session != player.SessionId || now - lastWarning.At >= 2000)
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
        RegionInteraction interaction)
    {
        string? subject = accountSessions is null ? player.Name :
            accountSessions.TryGetAccount(playerId, out AccountSnapshot? account) ? account?.Name : null;
        if (region is null ||
            (region.Flags.TryGetValue("protected", out bool protectedFlag) && !protectedFlag) ||
            (region.Flags.TryGetValue(
                interaction == RegionInteraction.Use ? "use" : "build",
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
        WorldId worldId,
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
            if (!IsAllowed(regions.FindTopRegion(worldId, x, startY), player, playerId, RegionInteraction.Build) ||
                !IsAllowed(regions.FindTopRegion(worldId, x, endY), player, playerId, RegionInteraction.Build))
            {
                return false;
            }
        }

        int minimumY = Math.Min(startY, endY);
        int maximumY = Math.Max(startY, endY);
        for (int y = minimumY; y <= maximumY; y++)
        {
            if (!IsAllowed(regions.FindTopRegion(worldId, startX, y), player, playerId, RegionInteraction.Build) ||
                !IsAllowed(regions.FindTopRegion(worldId, endX, y), player, playerId, RegionInteraction.Build))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryGetInteractionArea(
        IWorldInteractionState? worldInteractions,
        PacketView packet,
        out int startX,
        out int startY,
        out int endX,
        out int endY,
        out RegionInteraction interaction)
    {
        if (packet.PacketType == PacketTypes.TileSendSquare)
        {
            var square = packet.AsTileSendSquareView();
            startX = square.TileX;
            startY = square.TileY;
            endX = startX + square.Width - 1;
            endY = startY + square.Height - 1;
            interaction = RegionInteraction.Build;
            return true;
        }
        int? chestId = packet.PacketType switch
        {
            PacketTypes.ChestItem => packet.AsChestItemView().ChestId,
            PacketTypes.SyncChestSize => packet.AsSyncChestSizeView().ChestId,
            _ => null
        };
        if (chestId is int resolvedChestId)
        {
            if (worldInteractions is null ||
                !worldInteractions.TryGetChestPosition(resolvedChestId, out WorldTilePosition position))
            {
                (startX, startY, endX, endY, interaction) =
                    (int.MinValue, int.MinValue, int.MinValue, int.MinValue, RegionInteraction.Use);
                return false;
            }

            startX = endX = position.X;
            startY = endY = position.Y;
            interaction = RegionInteraction.Use;
            return true;
        }

        int? tileEntityId = packet.PacketType switch
        {
            PacketTypes.RequestTileEntityInteraction =>
                packet.AsRequestTileEntityInteractionView().TileEntityId,
            PacketTypes.TileEntityDisplayDollItemSync =>
                packet.AsTileEntityDisplayDollItemSyncView().TileEntityId,
            PacketTypes.TileEntityHatRackItemSync =>
                packet.AsTileEntityHatRackItemSyncView().TileEntityId,
            _ => null
        };
        if (tileEntityId is int resolvedTileEntityId)
        {
            if (worldInteractions is null ||
                !worldInteractions.TryGetTileEntityPosition(
                    resolvedTileEntityId,
                    out WorldTilePosition position))
            {
                (startX, startY, endX, endY, interaction) =
                    (int.MinValue, int.MinValue, int.MinValue, int.MinValue, RegionInteraction.Build);
                return false;
            }

            startX = endX = position.X;
            startY = endY = position.Y;
            interaction = RegionInteraction.Build;
            return true;
        }

        if (packet.PacketType == PacketTypes.ChestOpen)
        {
            ChestOpenView chest = packet.AsChestOpenView();
            startX = endX = chest.ChestX;
            startY = endY = chest.ChestY;
            interaction = RegionInteraction.Use;
            return true;
        }

        (startX, startY, endX, endY, interaction) = packet.PacketType switch
        {
            PacketTypes.Tile => (
                packet.AsTileView().TileX,
                packet.AsTileView().TileY,
                packet.AsTileView().TileX,
                packet.AsTileView().TileY,
                RegionInteraction.Build),
            PacketTypes.PlaceObject => (
                packet.AsPlaceObjectView().X,
                packet.AsPlaceObjectView().Y,
                packet.AsPlaceObjectView().X,
                packet.AsPlaceObjectView().Y,
                RegionInteraction.Build),
            PacketTypes.DoorUse => (
                packet.AsDoorUseView().TileX,
                packet.AsDoorUseView().TileY,
                packet.AsDoorUseView().TileX,
                packet.AsDoorUseView().TileY,
                RegionInteraction.Use),
            PacketTypes.PaintTile => (
                packet.AsPaintTileView().X,
                packet.AsPaintTileView().Y,
                packet.AsPaintTileView().X,
                packet.AsPaintTileView().Y,
                RegionInteraction.Build),
            PacketTypes.PaintWall => (
                packet.AsPaintWallView().X,
                packet.AsPaintWallView().Y,
                packet.AsPaintWallView().X,
                packet.AsPaintWallView().Y,
                RegionInteraction.Build),
            PacketTypes.SignRead => (
                packet.AsSignReadView().X,
                packet.AsSignReadView().Y,
                packet.AsSignReadView().X,
                packet.AsSignReadView().Y,
                RegionInteraction.Use),
            PacketTypes.SignNew => (
                packet.AsSignNewView().X,
                packet.AsSignNewView().Y,
                packet.AsSignNewView().X,
                packet.AsSignNewView().Y,
                RegionInteraction.Build),
            PacketTypes.PlaceChest => (
                packet.AsPlaceChestView().TileX,
                packet.AsPlaceChestView().TileY,
                packet.AsPlaceChestView().TileX,
                packet.AsPlaceChestView().TileY,
                RegionInteraction.Build),
            PacketTypes.ChestGetContents => (
                packet.AsChestGetContentsView().TileX,
                packet.AsChestGetContentsView().TileY,
                packet.AsChestGetContentsView().TileX,
                packet.AsChestGetContentsView().TileY,
                RegionInteraction.Use),
            PacketTypes.ChestName => (
                packet.AsChestNameView().ChestX,
                packet.AsChestNameView().ChestY,
                packet.AsChestNameView().ChestX,
                packet.AsChestNameView().ChestY,
                RegionInteraction.Use),
            PacketTypes.PlaceItemFrame => (
                packet.AsPlaceItemFrameView().X,
                packet.AsPlaceItemFrameView().Y,
                packet.AsPlaceItemFrameView().X,
                packet.AsPlaceItemFrameView().Y,
                RegionInteraction.Build),
            PacketTypes.ChestUnlock => (
                packet.AsChestUnlockView().X,
                packet.AsChestUnlockView().Y,
                packet.AsChestUnlockView().X,
                packet.AsChestUnlockView().Y,
                RegionInteraction.Use),
            PacketTypes.LiquidSet => (
                packet.AsLiquidSetView().X,
                packet.AsLiquidSetView().Y,
                packet.AsLiquidSetView().X,
                packet.AsLiquidSetView().Y,
                RegionInteraction.Build),
            PacketTypes.PlaceTileEntity => (
                packet.AsPlaceTileEntityView().X,
                packet.AsPlaceTileEntityView().Y,
                packet.AsPlaceTileEntityView().X,
                packet.AsPlaceTileEntityView().Y,
                RegionInteraction.Build),
            PacketTypes.GemLockToggle => (
                packet.AsGemLockToggleView().X,
                packet.AsGemLockToggleView().Y,
                packet.AsGemLockToggleView().X,
                packet.AsGemLockToggleView().Y,
                RegionInteraction.Build),
            PacketTypes.MassWireOperation => (
                packet.AsMassWireOperationView().StartX,
                packet.AsMassWireOperationView().StartY,
                packet.AsMassWireOperationView().EndX,
                packet.AsMassWireOperationView().EndY,
                RegionInteraction.Build),
            PacketTypes.FoodPlatterTryPlacing => (
                packet.AsFoodPlatterTryPlacingView().TileX,
                packet.AsFoodPlatterTryPlacingView().TileY,
                packet.AsFoodPlatterTryPlacingView().TileX,
                packet.AsFoodPlatterTryPlacingView().TileY,
                RegionInteraction.Build),
            PacketTypes.TEDeadCellsDisplayJar => (
                packet.AsTEDeadCellsDisplayJarView().TileX,
                packet.AsTEDeadCellsDisplayJarView().TileY,
                packet.AsTEDeadCellsDisplayJarView().TileX,
                packet.AsTEDeadCellsDisplayJarView().TileY,
                RegionInteraction.Build),
            PacketTypes.TELeashedEntityAnchorPlaceItem => (
                packet.AsTELeashedEntityAnchorPlaceItemView().TileX,
                packet.AsTELeashedEntityAnchorPlaceItemView().TileY,
                packet.AsTELeashedEntityAnchorPlaceItemView().TileX,
                packet.AsTELeashedEntityAnchorPlaceItemView().TileY,
                RegionInteraction.Build),
            _ => (int.MinValue, int.MinValue, int.MinValue, int.MinValue, RegionInteraction.Build)
        };
        return startX != int.MinValue;
    }

    internal enum RegionInteraction
    {
        Build,
        Use
    }
}
