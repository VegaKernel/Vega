using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Vega.Contracts.Worlds;
using System.Diagnostics.CodeAnalysis;

namespace Vega.Terraria.Worlds;

/// <summary>Game-thread-only checks of the native container coordinate map and slot registry.</summary>
internal static class NativeContainerRegistry
{
    internal static bool TryResolveSlot(int index, [NotNullWhen(true)] out Chest? chest)
    {
        chest = null;
        if ((uint)index >= (uint)Main.chest.Length || Main.chest[index] is not { } current ||
            current.index != index ||
            !Chest._chestsByCoords.TryGetValue(new(current.x, current.y), out var registered) ||
            !ReferenceEquals(registered, current))
            return false;
        chest = current;
        return true;
    }

    internal static bool TryResolveOrigin(int x, int y, out int index, [NotNullWhen(true)] out Chest? chest)
    {
        index = -1;
        chest = null;
        if (!Chest._chestsByCoords.TryGetValue(new(x, y), out var registered) || registered is null ||
            !TryResolveSlot(registered.index, out var current) || !ReferenceEquals(registered, current) ||
            current.x != x || current.y != y)
            return false;
        index = current.index;
        chest = current;
        return true;
    }

    internal static bool ValidStorage(Chest chest) =>
        NativeChestCapacity.IsSupported(chest.maxItems) &&
        chest.maxItems <= Chest.AbsoluteMaxItemsWeCanEverReachInAChestForNow &&
        chest.item is { } items && items.Length == chest.maxItems;

    private static bool TryFrameAt(int x, int y, out NativeTile tile, out int width)
    {
        tile = default;
        width = 0;
        if ((uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY || Main.tile is not { } grid ||
            (uint)x >= (uint)grid.Width || (uint)y >= (uint)grid.Height ||
            !NativeTileAccess.TryGet(grid, x, y, out tile) || !tile.active() || tile.frameX < 0 || tile.frameY < 0)
            return false;
        width = tile.type switch { TileID.Containers or TileID.Containers2 => 2, TileID.Dressers => 3, _ => 0 };
        return width != 0;
    }

    internal static bool IsDresser(int x, int y) =>
        TryFrameAt(x, y, out var tile, out _) && tile.type == TileID.Dressers;

    internal static (ushort? TileType, int? Style) AppearanceAtOrigin(int x, int y)
    {
        if (!TryFrameAt(x, y, out var tile, out int width) || tile.frameX % (18 * width) != 0 || tile.frameY % 36 != 0)
            return default;
        return (tile.type, tile.frameX / (18 * width));
    }

    /// <summary>Resolve the top-left coordinate from native container frame dimensions.</summary>
    internal static bool TryOriginAt(int x, int y, out Point origin)
    {
        origin = default;
        if (!TryFrameAt(x, y, out var tile, out int width)) return false;
        origin = new(x - tile.frameX / 18 % width, y - tile.frameY / 18 % 2);
        return origin.X >= 0 && origin.Y >= 0;
    }

    /// <summary>Never discard an occupied or unverified dresser registration during native framing.</summary>
    internal static bool PreserveDresser(int x, int y, int type)
    {
        if (type != TileID.Dressers || !TryOriginAt(x, y, out var origin) || Main.tile[x, y].type != TileID.Dressers ||
            !Chest._chestsByCoords.ContainsKey(origin))
            return false;
        if (!TryResolveOrigin(origin.X, origin.Y, out _, out var chest) || !ValidStorage(chest))
            return true;
        // Like native Chest.CanDestroyChest, uninitialized/air slots are empty.
        foreach (var item in chest.item)
            if (item is { type: > 0, stack: > 0 }) return true;
        return false;
    }
}
