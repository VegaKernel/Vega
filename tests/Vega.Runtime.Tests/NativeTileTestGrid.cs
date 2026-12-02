using System.Reflection;
using Terraria;

namespace Vega.Runtime.Tests;

// Test-only ownership boundary. Production code can never replace Main.tile
// arbitrarily; these nonparallel fixtures install and restore tiny worlds.
internal static class NativeTileTestGrid
{
    private static readonly PropertyInfo Canonical = typeof(Main).GetProperty(nameof(Main.tile))!;
    private static readonly MethodInfo Initialize = typeof(TileMap).GetMethod("InitializeWorld", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static TileMap Create(int width, int height)
    {
        var grid = new TileMap(width, height);
        Initialize.Invoke(grid, [width, height]);
        return grid;
    }

    internal static void Set(TileMap grid) => Canonical.SetValue(null, grid);
}
