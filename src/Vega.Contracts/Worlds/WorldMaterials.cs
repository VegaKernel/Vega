namespace Vega.Contracts.Worlds;

/// <summary>A tile's stable symbolic name and native type flags. Cell state such as actuation is separate.</summary>
/// <param name="Id">The tile type, including zero for dirt.</param>
/// <param name="Name">The game's symbolic tile name, independent of language.</param>
/// <param name="Solid">Whether the game marks this type as solid.</param>
/// <param name="FrameImportant">Whether the tile requires its saved frame coordinates.</param>
public readonly record struct WorldTileMaterial(int Id, string Name, bool Solid, bool FrameImportant);

/// <summary>A wall type and its language-independent symbolic name. Zero means no wall.</summary>
public readonly record struct WorldWallMaterial(int Id, string Name);

/// <summary>A placeable item or paint. Several items may place the same tile with different styles.</summary>
/// <param name="Id">The native item type.</param>
/// <param name="Name">The symbolic item name, independent of language.</param>
/// <param name="DisplayName">The item name in the game's startup language, falling back to the symbolic name.</param>
/// <param name="TileType">Index in the tile catalog, or -1 if this item places no tile.</param>
/// <param name="Style">The native placement style for this item.</param>
/// <param name="WallType">Index in the wall catalog, or zero if this item places no wall.</param>
/// <param name="Paint">The paint ID, or zero for items other than paint.</param>
public readonly record struct WorldMaterialItem(int Id, string Name, string DisplayName, int TileType, int Style, int WallType, byte Paint);

/// <summary>Detached, read-only material definitions for a single loaded game version. Safe to use on worker threads.</summary>
/// <param name="ContentVersion">The game's content version for world and schematic files.</param>
/// <param name="PaintColorCount">Upper exclusive paint ID, including zero for unpainted tiles and walls.</param>
/// <param name="Tiles">All tile definitions indexed by tile type.</param>
/// <param name="Walls">All wall definitions indexed by wall type.</param>
/// <param name="Items">Placeable items and paints in item ID order. This filtered list is not indexed by item ID.</param>
public sealed record WorldMaterialCatalog(int ContentVersion, int PaintColorCount,
    IReadOnlyList<WorldTileMaterial> Tiles, IReadOnlyList<WorldWallMaterial> Walls, IReadOnlyList<WorldMaterialItem> Items)
{
    /// <summary>Empty catalog returned before game content is ready and after the plugin has stopped.</summary>
    public static WorldMaterialCatalog Unavailable { get; } = new(0, 0, [], [], []);

    /// <summary>True once native material definitions have been loaded.</summary>
    public bool IsAvailable => Tiles.Count != 0;
}
