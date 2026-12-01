using NUnit.Framework;
using Terraria;
using Terraria.IO;
using Vega.Terraria.Worlds;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class CompactNativeTileCollectionTests
{
    [Test]
    public void CompactStorageIsAnExplicitExclusiveOptIn()
    {
        var options = NativeTileStorageOptions.Parse(["--vega-paged-tiles=off", "--vega-compact-tiles=on", "-port", "7777"]);
        Assert.That(options.Compact, Is.True);
        Assert.That(options.Enabled, Is.True);
        Assert.That(options.Packed, Is.False);
        Assert.That(options.ServerArguments, Is.EqualTo(new[] { "-port", "7777" }));
        Assert.Throws<ArgumentException>(() => NativeTileStorageOptions.Parse(["--vega-packed-tiles=on", "--vega-compact-tiles=on"]));
    }

    [Test]
    public void CoordinateAdaptersHaveValueAssignmentAndDetachedClones()
    {
        var grid = new CompactNativeTileCollection(2, 130);
        Assert.That(grid[0, 0], Is.Null);
        var original = new Tile { type = 10, sTileHeader = 0x20, wall = 4 };
        grid[0, 63] = original;
        var reference = grid[0, 63];
        Assert.That(grid[0, 63], Is.SameAs(reference));
        original.type = 19;
        Assert.That(reference.type, Is.EqualTo(10));
        grid[0, 64] = reference;
        var clone = (ITile)reference.Clone();
        reference.sTileHeader = 0x1234;
        reference.type = 11;
        Assert.That(grid[0, 63].type, Is.EqualTo(11));
        Assert.That(grid[0, 64].type, Is.EqualTo(10));
        Assert.That(clone.sTileHeader, Is.EqualTo(0x20));
        Assert.That(clone.type, Is.EqualTo(10));
        grid[0, 63] = null!;
        Assert.That(grid[0, 63], Is.Null);
        grid[0, 64].ClearEverything();
        Assert.That(grid[0, 64], Is.Not.Null);
        Assert.That(PackedTile.From(grid[0, 64]), Is.EqualTo(default(PackedTile)));
        Assert.Throws<IndexOutOfRangeException>(() => _ = grid[2, 0]);
    }

    [Test]
    public void NativeWorldAndSectionCodecsMatchReferenceGrid()
    {
        const int width = 4, height = 192;
        var old = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.statusText, WorldGen.tileCounts,
            WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2);
        var original = new PagedNativeTileCollection(width, height);
        var compact = new CompactNativeTileCollection(width, height);
        try
        {
            Main.maxTilesX = width;
            Main.maxTilesY = height;
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                var cell = new Tile { type = 1, wall = 2, liquid = (byte)(y % 12) };
                cell.active(y > 13);
                cell.wire(y % 7 == 0);
                cell.wire2(y % 11 == 0);
                cell.actuator(y % 8 == 0);
                original[x, y] = cell;
                compact[x, y] = cell;
            }
            byte[] world = Encode(original, false);
            Assert.That(Encode(compact, false), Is.EqualTo(world));
            Assert.That(Encode(compact, true), Is.EqualTo(Encode(original, true)));
            WorldGen.tileCounts = (int[])old.tileCounts.Clone();
            Main.tile = compact;
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++) compact[x,y].ClearEverything();
            using var reader = new BinaryReader(new MemoryStream(world));
            WorldFile.terraria_runtime_hook_LoadWorldTiles(reader, Main.tileFrameImportant);
            Assert.That(Encode(compact, false), Is.EqualTo(world));
        }
        finally
        {
            (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.statusText, WorldGen.tileCounts,
                WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2) = old;
        }
    }

    private static byte[] Encode(TileGrid grid, bool section)
    {
        Main.tile = grid;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        if (section) NetMessage.terraria_runtime_hook_CompressTileBlock_Inner(writer, 0, 0, grid.Width, grid.Height);
        else WorldFile.terraria_runtime_hook_SaveWorldTiles(writer);
        writer.Flush();
        return stream.ToArray();
    }
}
