using static Vega.Contracts.Localization.VegaText;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Main = Terraria.Main;
using WorldGen = Terraria.WorldGen;
using FrameHooks = HookEvents.Terraria.WorldGen;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldTileService
{
    public ValueTask<WorldTileMutationResult> PlaceStyledTileAsync(PlayerSnapshot editor, WorldTileAreaSnapshot expected,
        int tileType, int style, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(expected);
        return DispatchAsync("world.tiles.place-style", () =>
        {
            if (editingSection) return new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.busy");
            editingSection = true;
            try { return PlaceStyledTile(editor, expected, tileType, style); }
            finally { editingSection = false; }
        }, token, new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.unavailable"),
            new WorldTileMutationResult(WorldTileMutationStatus.Cancelled));
    }

    private WorldTileMutationResult PlaceStyledTile(PlayerSnapshot editor, WorldTileAreaSnapshot expected, int type, int style)
    {
        var area = expected.Bounds;
        if (area.Width != 3 || area.Height != 3 || area.X < 5 || area.Y < 5 || !ValidateBounds(area, out _) ||
            area.Right > Main.maxTilesX - 5 || area.Bottom > Main.maxTilesY - 5 || editor.WorldId != worldId || expected.WorldId != worldId ||
            type is not (TileID.Platforms or TileID.Vines or TileID.MinecartTrack) || style < 0 ||
            style > 0 && !ContentSamples.ItemsByType.Values.Any(item => item.createTile == type && item.placeStyle == style))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.invalid_placement");
        if (!CanEditSection(editor, area))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.build_denied");
        var before = Capture(worldId, area);
        if (before is null || before.WorldInstanceId != expected.WorldInstanceId || before.Revision != expected.Revision ||
            !TileContentsEqual(expected.Tiles, before.Tiles))
            return new(WorldTileMutationStatus.RevisionConflict, before, ErrorCode: "world.tiles.revision_conflict");
        if (before.Tiles[1, 1].Flags.HasFlag(SceneTileFlags.Active) || before.Tiles.Tiles.Any(tile =>
            tile.Flags.HasFlag(SceneTileFlags.Active) && !SafeFrameNeighbor(tile.TileType)))
            return new(WorldTileMutationStatus.Invalid, before, ErrorCode: "world.tiles.occupied_or_special_neighbors");

        WorldTileAreaSnapshot? after;
        try
        {
            after = PlaceAll(area, editor.Id.Slot, [new(1, 1, type, style)]) ? Capture(worldId, area) : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(ServerText("Native styled tile placement failed: {0}"), ex);
            after = null;
        }
        if (after is null)
        {
            ApplyArea(Main.tile, area, before.Tiles);
            if (!TileContentsEqual(before.Tiles, CaptureArea(Main.tile, area).Area))
                throw new InvalidOperationException(GetText("Could not restore native placement area."));
            return new(WorldTileMutationStatus.Failed, before, ErrorCode: "world.tiles.placement_declined");
        }
        try { if (Main.netMode == 2) global::Terraria.NetMessage.SendTileSquare(-1, area.X, area.Y, 3, 3); }
        catch (Exception) { return new(WorldTileMutationStatus.Applied, before, after, "world.tiles.broadcast_failed"); }
        return new(WorldTileMutationStatus.Applied, before, after);
    }

    private static bool ValidatePlacements(SceneBounds area, SceneTileArea tiles, ReadOnlySpan<WorldTilePlacement> placements)
    {
        if (placements.Length > WorldTileOperationLimits.MaximumStyledPlacements) return false;
        var centers = new HashSet<int>();
        HashSet<(int Type, int Style)>? supported = null;
        foreach (var p in placements)
        {
            if (p.X < 1 || p.Y < 1 || p.X >= area.Width - 1 || p.Y >= area.Height - 1 ||
                area.X + p.X < 6 || area.Y + p.Y < 6 || area.X + p.X >= Main.maxTilesX - 6 || area.Y + p.Y >= Main.maxTilesY - 6 ||
                p.TileType is not (TileID.Platforms or TileID.Vines or TileID.MinecartTrack) || p.Style < 0 ||
                tiles[p.X, p.Y].Flags.HasFlag(SceneTileFlags.Active) || !centers.Add(p.Y * area.Width + p.X)) return false;
            if (p.Style != 0)
            {
                supported ??= ContentSamples.ItemsByType.Values
                    .Where(i => i.createTile is TileID.Platforms or TileID.Vines or TileID.MinecartTrack)
                    .Select(i => (i.createTile, i.placeStyle)).ToHashSet();
                if (!supported.Contains((p.TileType, p.Style))) return false;
            }
            for (int y = p.Y - 1; y <= p.Y + 1; y++)
            for (int x = p.X - 1; x <= p.X + 1; x++)
            {
                var neighbor = tiles[x, y];
                if (neighbor.Flags.HasFlag(SceneTileFlags.Active) && !SafeFrameNeighbor(neighbor.TileType)) return false;
            }
        }
        return true;
    }

    private bool PlaceAll(SceneBounds area, int slot, ReadOnlySpan<WorldTilePlacement> placements)
    {
        bool declined = false;
        int centerX = 0, centerY = 0;
        // SquareTileFrame visits the neighboring cells. A request to break a tile or frame beyond
        // the authorized receipt would add unjournaled side effects (including item drops).
        void Frame(object? sender, FrameHooks.TileFrameEventArgs args)
        {
            if (!dispatcher.IsGameThread) return;
            if ((uint)(args.i - centerX + 1) <= 2 && (uint)(args.j - centerY + 1) <= 2) args.noBreak = true;
            else { args.ContinueExecution = false; declined = true; }
        }
        void Break(object? sender, FrameHooks.KillTileEventArgs args)
        {
            if (dispatcher.IsGameThread) { args.ContinueExecution = false; declined = true; }
        }
        FrameHooks.TileFrame += Frame;
        FrameHooks.KillTile += Break;
        try
        {
            foreach (var p in placements)
            {
                int x = area.X + p.X, y = area.Y + p.Y;
                centerX = x;
                centerY = y;
                if (Main.tile[x, y].active() || !WorldGen.PlaceTile(x, y, p.TileType, mute: true, plr: slot, style: p.Style) ||
                    declined || !Main.tile[x, y].active() || Main.tile[x, y].type != p.TileType) return false;
            }
            return true;
        }
        finally { FrameHooks.KillTile -= Break; FrameHooks.TileFrame -= Frame; }
    }

    private static bool PlacementsMatch(SceneTileArea actual, SceneTileArea image, ReadOnlySpan<WorldTilePlacement> placements)
    {
        // Only the requested centers and the native frames of their neighbors can differ.
        var affected = new byte[image.Tiles.Count];
        foreach (var p in placements)
        {
            var cell = actual[p.X, p.Y];
            if (!cell.Flags.HasFlag(SceneTileFlags.Active) || cell.TileType != p.TileType) return false;
            for (int y = p.Y - 1; y <= p.Y + 1; y++)
            for (int x = p.X - 1; x <= p.X + 1; x++)
                affected[y * image.Width + x] |= 1;
            affected[p.Y * image.Width + p.X] = 3;
        }
        for (int i = 0; i < affected.Length; i++)
        {
            var expected = image.Tiles[i];
            var cell = actual.Tiles[i];
            if (affected[i] == 3 || expected == cell) continue;
            if (affected[i] == 0 || expected with { FrameX = cell.FrameX, FrameY = cell.FrameY } != cell) return false;
        }
        return true;
    }

    // Native framing of falling blocks, furniture and tile entities may mutate their registries
    // or spawn actors. The stable ordinary terrain and WorldEdit's three supported types are local.
    private static bool SafeFrameNeighbor(int type) => type is TileID.Dirt or TileID.Grass or TileID.Stone or TileID.Mud or
        TileID.JungleGrass or TileID.Platforms or TileID.Vines or TileID.MinecartTrack;
}
