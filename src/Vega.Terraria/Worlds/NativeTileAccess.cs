namespace Vega.Terraria.Worlds;

/// <summary>Preserves native absence semantics across object and source TileMap profiles.</summary>
internal static class NativeTileAccess
{
    internal static bool IsPresent(NativeTile tile)
    {
        return tile.IsValid;
    }

    internal static bool TryGet(NativeTileGrid grid, int x, int y, out NativeTile tile)
    {
        tile = grid[x, y];
        return IsPresent(tile);
    }

    // Only for detached clipboard/WLD codecs. Never captures the live map
    // or allocates a second world-sized canonical payload.
    internal static global::Terraria.Tile CreateCodecScratch()
    {
        var owner = new global::Terraria.TileMap(1, 1);
        owner.InitializeAbsent(0, 0);
        return owner[0, 0];
    }
}
