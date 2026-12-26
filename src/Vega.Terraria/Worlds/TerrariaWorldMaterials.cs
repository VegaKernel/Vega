using Terraria.ID;
using Vega.Contracts.Worlds;
using Main = Terraria.Main;

namespace Vega.Terraria.Worlds;

internal static class TerrariaWorldMaterials
{
    // Called once on the native world-ready hook, before the first tick. No live samples escape.
    internal static WorldMaterialCatalog Capture()
    {
        var tiles = new WorldTileMaterial[TileID.Count];
        for (int id = 0; id < tiles.Length; id++)
            tiles[id] = new(id, TileID.Search.TryGetName(id, out string tileName) ? tileName : string.Empty,
                Main.tileSolid[id], Main.tileFrameImportant[id]);

        var walls = new WorldWallMaterial[WallID.Count];
        for (int id = 0; id < walls.Length; id++)
            walls[id] = new(id, WallID.Search.TryGetName(id, out string wallName) ? wallName : string.Empty);

        var items = new List<WorldMaterialItem>();
        for (int id = 1; id < ItemID.Count; id++)
        {
            if (!ContentSamples.ItemsByType.TryGetValue(id, out var item)) continue;
            int tile = (uint)item.createTile < tiles.Length ? item.createTile : -1;
            int wall = (uint)item.createWall < walls.Length ? item.createWall : 0;
            if (tile < 0 && wall == 0 && item.paint == 0) continue;
            string key = ItemID.Search.TryGetName(id, out string name) ? name : string.Empty;
            string display = global::Terraria.Lang.GetItemNameValue(id);
            items.Add(new(id, key, string.IsNullOrEmpty(display) ? key : display, tile, item.placeStyle, wall, item.paint));
        }
        return new(Main.curRelease, Main.numTileColors + 1, Array.AsReadOnly(tiles), Array.AsReadOnly(walls), items.AsReadOnly());
    }
}
