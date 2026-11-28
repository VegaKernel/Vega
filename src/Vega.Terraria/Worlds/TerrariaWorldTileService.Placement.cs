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
        if (editor.SessionId is null || sectionAuthorization?.Invoke(editor, area) != true)
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.build_denied");
        var before = Capture(worldId, area);
        if (before is null || before.WorldInstanceId != expected.WorldInstanceId || before.Revision != expected.Revision ||
            !TileContentsEqual(expected.Tiles, before.Tiles))
            return new(WorldTileMutationStatus.RevisionConflict, before, ErrorCode: "world.tiles.revision_conflict");
        if (before.Tiles[1, 1].Flags.HasFlag(SceneTileFlags.Active) || before.Tiles.Tiles.Any(tile =>
            tile.Flags.HasFlag(SceneTileFlags.Active) && !SafeFrameNeighbor(tile.TileType)))
            return new(WorldTileMutationStatus.Invalid, before, ErrorCode: "world.tiles.occupied_or_special_neighbors");

        int x = area.X + 1, y = area.Y + 1;
        bool declined = false;
        // SquareTileFrame visits the neighboring cells. A request to break a tile or frame beyond
        // the authorized receipt would add unjournaled side effects (including item drops).
        void Frame(object? sender, FrameHooks.TileFrameEventArgs args)
        {
            if (!dispatcher.IsGameThread) return;
            if (area.Contains(args.i, args.j)) args.noBreak = true;
            else { args.ContinueExecution = false; declined = true; }
        }
        void Break(object? sender, FrameHooks.KillTileEventArgs args)
        {
            if (dispatcher.IsGameThread) { args.ContinueExecution = false; declined = true; }
        }
        FrameHooks.TileFrame += Frame;
        FrameHooks.KillTile += Break;
        WorldTileAreaSnapshot? after;
        try
        {
            bool placed = WorldGen.PlaceTile(x, y, type, mute: true, plr: editor.Id.Slot, style: style);
            after = placed && !declined && Main.tile[x, y].active() && Main.tile[x, y].type == type ? Capture(worldId, area) : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(ServerText("Native styled tile placement failed: {0}"), ex);
            after = null;
        }
        finally { FrameHooks.KillTile -= Break; FrameHooks.TileFrame -= Frame; }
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

    // Native framing of falling blocks, furniture and tile entities may mutate their registries
    // or spawn actors. The stable ordinary terrain and WorldEdit's three supported types are local.
    private static bool SafeFrameNeighbor(int type) => type is TileID.Dirt or TileID.Grass or TileID.Stone or TileID.Mud or
        TileID.JungleGrass or TileID.Platforms or TileID.Vines or TileID.MinecartTrack;
}
