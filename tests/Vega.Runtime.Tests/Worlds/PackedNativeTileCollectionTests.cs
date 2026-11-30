using System.Runtime.CompilerServices;
using NUnit.Framework;
using Terraria;
using Terraria.IO;
using Vega.Terraria.Worlds;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class PackedNativeTileCollectionTests
{
    [Test]
    public void ImageRunAcrossPagesPreservesPayloadAndPublishedReferences()
    {
        Assert.That(Unsafe.SizeOf<PackedTile>(), Is.EqualTo(14));
        var grid = new PackedNativeTileCollection(2, 130);
        for (int y = 62; y < 68; y++) grid.ClearCell(0, y);
        var value = new PackedTile(9, 10, 11, 12, 13, 14, 15, -16, 17);
        var retained = grid[0, 65];
        grid[1, 0] = retained;
        Assert.That(grid.TryApplyImageRun(0, 62, 5, value), Is.True);
        for (int y = 62; y < 68; y++) Assert.That(grid.Read(0, y), Is.EqualTo(value));
        Assert.That(grid[1, 0], Is.SameAs(grid[0, 65]));
        retained.type = 99;
        Assert.That(grid.Read(0, 65).Type, Is.EqualTo(99));
        grid[0, 65] = null!;
        Assert.That(grid[0, 65], Is.Null);
        Assert.That(grid[1, 0].type, Is.EqualTo(99));
        Assert.That(grid[0, 64].type, Is.EqualTo(9));
        var references = new ITile[64];
        Parallel.For(0, references.Length, n => references[n] = grid[0, 67]);
        Assert.That(references.All(t => ReferenceEquals(t, references[0])), Is.True);
        grid.ClearCell(0, 67);
        Assert.That(references[0].type, Is.Zero);
    }

    private sealed class RecordingTile : Tile
    {
        public ITile? Source { get; private set; }
        public override void CopyFrom(ITile source)
        {
            Source = source;
            base.CopyFrom(source);
        }
    }

    [Test]
    public void CustomTileMayKeepOriginalSourceEvenAcrossAnImageRun()
    {
        var grid = new PackedNativeTileCollection(1, 3);
        grid.ClearCell(0, 0);
        var external = new RecordingTile();
        grid[0, 1] = external;
        grid.ClearCell(0, 2);
        var value = new PackedTile(1, 2, 3, 4, 5, 6, 7, 8, 9);
        Assert.That(grid.TryApplyImageRun(0, 0, 2, value), Is.True);
        Assert.That(external.Source, Is.SameAs(grid[0, 0]));
        Tile? scratch = null;
        Assert.That(grid.ReadForSave(0, 2, ref scratch), Is.SameAs(grid[0, 2]));
        external.Source!.wall = 123;
        Assert.That(grid.Read(0, 0).Wall, Is.EqualTo(123));
        Assert.That(grid.Read(0, 2), Is.EqualTo(value));
    }

    [Test]
    public void DryWaterScanClearsOnlyTheNativeCheckingBitAndKeepsWetCellsForTerraria()
    {
        var grid = new PackedNativeTileCollection(1, 2);
        grid.ClearCell(0, 0);
        grid.ClearCell(0, 1);
        var value = new PackedTile(1, 2, 0, 4, 5, 6, 255, 8, 9);
        grid.TryApplyImageRun(0, 0, 0, value);
        grid.TryApplyImageRun(0, 1, 0, value with { Liquid = 9 });
        Assert.That(grid.CompleteDryWaterCheck(0, 0), Is.True);
        Assert.That(grid.Read(0, 0), Is.EqualTo(value with { BTileHeader3 = 247 }));
        Assert.That(grid.CompleteDryWaterCheck(0, 1), Is.False);
        Assert.That(grid.Read(0, 1), Is.EqualTo(value with { Liquid = 9 }));
        _ = grid[0, 0];
        Assert.That(grid.CompleteDryWaterCheck(0, 0), Is.False);
    }

    [TestCase(false, new string[] { "-port", "12345" })]
    [TestCase(true, new string[] { "--vega-packed-tiles=on", "-port", "12345" })]
    [TestCase(true, new string[] { "--vega-paged-tiles=off", "-port", "12345", "--vega-packed-tiles", "on" })]
    public void PackedStorageIsOptInAndOnlyNativeArgumentsReachTheServer(bool packed, string[] arguments)
    {
        var options = NativeTileStorageOptions.Parse(arguments);
        Assert.That(options.Enabled, Is.True);
        Assert.That(options.Packed, Is.EqualTo(packed));
        Assert.That(options.ServerArguments, Is.EqualTo(new[] { "-port", "12345" }));
    }

    [Test]
    public void NativeCodecAndCollisionMatchPagedWorldIncludingNullMargin()
    {
        const int width = 3, height = 100;
        var oldGrid = Main.tile;
        var oldSize = (Main.maxTilesX, Main.maxTilesY);
        var oldCounts = WorldGen.tileCounts;
        var totals = (WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2);
        var oldStatus = Main.statusText;
        bool solid = Main.tileSolid[1], solidTop = Main.tileSolidTop[1];
        try
        {
            (Main.maxTilesX, Main.maxTilesY) = (width, height);
            Main.tileSolid[1] = true;
            Main.tileSolidTop[1] = false;
            Main.tile = new PagedNativeTileCollection(width, height);
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                var tile = new Tile { type = 1, wall = 2, liquid = 23 };
                tile.active(y > 13);
                tile.wire(y % 7 == 0);
                Main.tile[x, y] = tile;
            }
            byte[] expected = Save();
            bool[] expectedHits = Enumerable.Range(0, 65).Select(y => Collision.SolidTiles(0, 2, y, y)).ToArray();
            Assert.That(expectedHits[10], Is.False);
            Assert.That(expectedHits[15], Is.True);
            using var hooks = new PackedNativeTileHooks();
            var packed = new PackedNativeTileCollection(width, height);
            Main.tile = packed;
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++) packed.ClearCell(x, y);
            WorldGen.tileCounts = (int[])oldCounts.Clone();
            using var reader = new BinaryReader(new MemoryStream(expected));
            WorldFile.terraria_runtime_hook_LoadWorldTiles(reader, Main.tileFrameImportant);
            Assert.That(Save(), Is.EqualTo(expected));
            Assert.That(Enumerable.Range(0, 65).Select(y => Collision.SolidTiles(0, 2, y, y)), Is.EqualTo(expectedHits));
            packed[0, 33] = null!;
            Assert.That(Collision.SolidTiles(0, 2, 33, 33), Is.False);
        }
        finally
        {
            Main.tile = oldGrid;
            (Main.maxTilesX, Main.maxTilesY) = oldSize;
            WorldGen.tileCounts = oldCounts;
            (WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2) = totals;
            Main.statusText = oldStatus;
            Main.tileSolid[1] = solid;
            Main.tileSolidTop[1] = solidTop;
        }
    }

    private static byte[] Save()
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        WorldFile.terraria_runtime_hook_SaveWorldTiles(writer);
        return bytes.ToArray();
    }
}
