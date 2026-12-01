using NUnit.Framework;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.Events;
using Terraria.Graphics.Light;
using Vega.Terraria.Worlds;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class NativeTileMechanicsTests
{
#if NATIVE_TILE_DATA
    [Test]
    public void EveryStructuralMutationMatchesTheNativeTile()
    {
        var random = new Random(20261201);
        var grid = new PackedNativeTileCollection(1, 1, nativeValuesOnly: true);
        foreach (var operation in Enum.GetValues<TileDataMutation>())
        {
            string name = operation.ToString();
            name = operation == TileDataMutation.Inactive ? "inActive" : char.ToLowerInvariant(name[0]) + name[1..];
            var method = typeof(ITile).GetMethods().Single(m => (m.Name == name || m.Name == "set_" + name) &&
                m.GetParameters().Length == 1);
            Type argumentType = method.GetParameters()[0].ParameterType;
            for (int n = 0; n < 128; n++)
            {
                grid[0, 0] = null!;
                grid.ClearCell(0, 0);
                var original = new Tile();
                var value = new PackedTile((ushort)random.Next(ushort.MaxValue + 1), 7, (byte)random.Next(256),
                    (ushort)random.Next(ushort.MaxValue + 1), (byte)random.Next(256), (byte)random.Next(256),
                    (byte)random.Next(256), -123, 456);
                value.CopyTo(original);
                Assert.That(grid.TryApplyImageRun(0, 0, 0, value), Is.True);
                int argument = argumentType == typeof(bool) ? n % 2 :
                    argumentType == typeof(byte) ? random.Next(256) :
                    argumentType == typeof(short) ? random.Next(short.MinValue, short.MaxValue + 1) :
                    random.Next(ushort.MaxValue + 1);
                method.Invoke(original, [Convert.ChangeType(argument, argumentType)]);
                Assert.That(grid.TryMutateTileData(0, 0, operation, argument), Is.True);
                Assert.That(grid.TryReadPrivate(0, 0, out var actual), Is.True);
                Assert.That(actual, Is.EqualTo(PackedTile.From(original)), operation.ToString());
            }
        }
    }

    [Test]
    public void NativeWireAndActuatorPlacementLeavePrivateCellsInValueStorage()
    {
        var old = Main.tile;
        var grid = new PackedNativeTileCollection(128, 128, nativeValuesOnly: true);
        try
        {
            Main.tile = grid;
            grid.ClearCell(63, 64);
            Assert.That(WorldGen.PlaceWire(63, 64), Is.True);
            Assert.That(WorldGen.PlaceWire(63, 64), Is.False);
            Assert.That(WorldGen.PlaceActuator(63, 64), Is.True);
            Assert.That(WorldGen.PlaceActuator(63, 64), Is.False);
            Assert.That(grid.TryReadPrivate(63, 64, out var value), Is.True);
            var expected = new Tile();
            expected.wire(true);
            expected.actuator(true);
            Assert.That(value, Is.EqualTo(PackedTile.From(expected)));
            Assert.That(TerrariaWorldTileService.Snapshot(grid, 63, 64),
                Is.EqualTo(TerrariaWorldTileService.Snapshot(expected)));
            Assert.That(grid.TryReadPrivate(63, 64, out _), Is.True);
            var published = grid[63, 64];
            Assert.That(grid.TryMutateTileData(63, 64, TileDataMutation.Wire, 0), Is.False);
            Assert.That(grid.ReadType(63, 64), Is.EqualTo(published.type));
        }
        finally { Main.tile = old; }
    }

    [Test]
    public void NativeSolidTileNullChecksKeepAirAndSolidCellsUnmaterialized()
    {
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.tileSolid[1], Main.tileSolidTop[1]);
        try
        {
            var grid = new PackedNativeTileCollection(128, 128, nativeValuesOnly: true);
            Main.tile = grid;
            Main.maxTilesX = Main.maxTilesY = 128;
            Main.tileSolid[1] = true;
            Main.tileSolidTop[1] = false;
            grid.ClearCell(63, 64);
            grid.ClearCell(64, 64);
            Assert.That(grid.TryMutateTileData(63, 64, TileDataMutation.Type, 1), Is.True);
            Assert.That(grid.TryMutateTileData(63, 64, TileDataMutation.Active, 1), Is.True);
            Assert.That(WorldGen.SolidTile(63, 64), Is.True);
            Assert.That(WorldGen.SolidTile(64, 64), Is.False);
            // Native SolidTile treats missing cells as solid for collision safety.
            Assert.That(WorldGen.SolidTile(65, 64), Is.True);
            Assert.That(grid.TryReadPrivate(63, 64, out _), Is.True);
            Assert.That(grid.TryReadPrivate(64, 64, out _), Is.True);
            Assert.That(grid[65, 64], Is.Null);
        }
        finally { (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.tileSolid[1], Main.tileSolidTop[1]) = saved; }
    }

    [Test]
    public void NativeBiomeSourceInspectionDoesNotPublishPrivateCells()
    {
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY);
        try
        {
            var grid = new PackedNativeTileCollection(128, 128, nativeValuesOnly: true);
            Main.tile = grid;
            Main.maxTilesX = Main.maxTilesY = 128;
            grid.ClearCell(63, 64);
            WorldGen.SpreadGrassWalls(2, 63, 64);
            Assert.That(grid.TryReadPrivate(63, 64, out var value), Is.True);
            Assert.That(value, Is.EqualTo(default(PackedTile)));
            Assert.Throws<NullReferenceException>(() => WorldGen.SpreadGrassWalls(2, 65, 64));
        }
        finally { (Main.tile, Main.maxTilesX, Main.maxTilesY) = saved; }
    }

    [Test]
    public void NativeColumnCensusMatchesReferenceGridAndOnlyCreatesMissingCells()
    {
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.worldSurface, WorldGen.tileCounts,
            WorldGen.Skyblock.hasTile, WorldGen.Skyblock.hasWall, WorldGen.Skyblock.currentActiveTiles,
            WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2);
        try
        {
            Main.maxTilesX = Main.maxTilesY = 128;
            Main.worldSurface = 63;
            const int x = 12;
            var reference = new PagedNativeTileCollection(128, 128);
            var packed = new PackedNativeTileCollection(128, 128, nativeValuesOnly: true);
            for (int y = 40; y < 88; y++)
            {
                if (y == 60) continue;
                var tile = new Tile { type = (ushort)(y % 3 + 1), wall = (ushort)(y % 5) };
                tile.active(y % 7 != 0);
                reference[x, y] = tile;
                packed.ClearCell(x, y);
                Assert.That(packed.TryApplyImageRun(x, y, 0, PackedTile.From(tile)), Is.True);
            }
            var expected = Count(reference);
            var actual = Count(packed);
            Assert.That(actual.Counts, Is.EqualTo(expected.Counts));
            Assert.That(actual.Tiles, Is.EqualTo(expected.Tiles));
            Assert.That(actual.Walls, Is.EqualTo(expected.Walls));
            Assert.That(actual.Active, Is.EqualTo(expected.Active));
            Assert.That(actual.Totals, Is.EqualTo(expected.Totals));
            Assert.That(packed[x, 60], Is.Not.Null);
            for (int y = 40; y < 88; y++)
                if (y != 60) Assert.That(packed.TryReadPrivate(x, y, out _), Is.True, $"Cell {y} was published.");
        }
        finally
        {
            (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.worldSurface, WorldGen.tileCounts,
                WorldGen.Skyblock.hasTile, WorldGen.Skyblock.hasWall, WorldGen.Skyblock.currentActiveTiles,
                WorldGen.totalGood2, WorldGen.totalEvil2, WorldGen.totalBlood2, WorldGen.totalSolid2) = saved;
        }

        static (int[] Counts, bool[] Tiles, bool[] Walls, int Active, (int,int,int,int) Totals) Count(TileGrid grid)
        {
            Main.tile = grid;
            WorldGen.tileCounts = new int[WorldGen.tileCounts.Length];
            WorldGen.Skyblock.hasTile = new bool[WorldGen.Skyblock.hasTile.Length];
            WorldGen.Skyblock.hasWall = new bool[WorldGen.Skyblock.hasWall.Length];
            WorldGen.Skyblock.currentActiveTiles = 0;
            WorldGen.totalGood2 = WorldGen.totalEvil2 = WorldGen.totalBlood2 = WorldGen.totalSolid2 = 0;
            WorldGen.CountTiles(12);
            return (WorldGen.tileCounts, WorldGen.Skyblock.hasTile, WorldGen.Skyblock.hasWall,
                WorldGen.Skyblock.currentActiveTiles, (WorldGen.totalGood2, WorldGen.totalEvil2,
                    WorldGen.totalBlood2, WorldGen.totalSolid2));
        }
    }

    [Test]
    public void NativeLineOfSightMatchesReferenceGridWithoutPublishingCells()
    {
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.tileSolid[1], Main.tileSolid[2],
            Main.tileSolidTop[1], Main.tileSolidTop[2]);
        try
        {
            const int size = 128;
            Main.maxTilesX = Main.maxTilesY = size;
            Main.tileSolid[1] = Main.tileSolid[2] = true;
            Main.tileSolidTop[1] = false;
            Main.tileSolidTop[2] = true;
            var reference = new PagedNativeTileCollection(size, size);
            var packed = new PackedNativeTileCollection(size, size, nativeValuesOnly: true);
            for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++)
            {
                uint hash = unchecked((uint)x * 2654435761u ^ (uint)y * 2246822519u);
                if (hash % 97 == 0) continue;
                var tile = new Tile { type = (ushort)(hash % 2 + 1) };
                tile.active(hash % 31 == 0);
                tile.inActive(hash % 5 == 0);
                reference[x, y] = tile;
                packed.ClearCell(x, y);
                packed.TryApplyImageRun(x, y, 0, PackedTile.From(tile));
            }
            var random = new Random(20261201);
            int trueCount = 0;
            for (int i = 0; i < 4096; i++)
            {
                var from = new Vector2(random.Next(20, 108) * 16, random.Next(20, 108) * 16);
                var to = from + new Vector2(random.Next(-12, 13) * 16, random.Next(-12, 13) * 16);
                Main.tile = reference;
                bool expected = Collision.CanHitLine(from, 16, 32, to, 16, 32);
                Main.tile = packed;
                Assert.That(Collision.CanHitLine(from, 16, 32, to, 16, 32), Is.EqualTo(expected), $"Sight case {i}.");
                if (expected) trueCount++;
            }
            Assert.That(trueCount, Is.InRange(1, 4095));
            for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++)
                if (reference[x, y] is not null) Assert.That(packed.TryReadPrivate(x, y, out _), Is.True);
        }
        finally
        {
            (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.tileSolid[1], Main.tileSolid[2],
                Main.tileSolidTop[1], Main.tileSolidTop[2]) = saved;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeFairyLogScanMatchesReferenceGridWithoutPublishingUnrelatedCells(bool remix)
    {
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.worldSurface, Main.rockLayer, Main.remixWorld);
        bool oldFairyLog = NPC.Spawner.fairyLog;
        try
        {
            Main.maxTilesX = 220;
            Main.maxTilesY = 640;
            Main.worldSurface = 150;
            Main.rockLayer = 240;
            Main.remixWorld = remix;
            var reference = new PagedNativeTileCollection(220, 640);
            var packed = new PackedNativeTileCollection(220, 640, nativeValuesOnly: true);
            int start = remix ? 290 : 140;
            int end = remix ? 240 : 100;
            for (int x = 100; x < 120; x += 3)
            for (int y = start; y >= end; y -= 2)
            {
                var tile = new Tile { type = 488, frameX = 18, frameY = 18, liquid = (byte)(x == 106 ? 10 : 0) };
                tile.active(y == start && x is 103 or 106);
                reference[x, y] = tile;
                packed.ClearCell(x, y);
                Assert.That(packed.TryApplyImageRun(x, y, 0, PackedTile.From(tile)), Is.True);
            }
            Assert.That(Run(reference), Is.EqualTo(new[] { new Point(102, start - 1) }));
            Assert.That(Run(packed), Is.EqualTo(new[] { new Point(102, start - 1) }));
            for (int x = 100; x < 120; x += 3)
            for (int y = start; y >= end; y -= 2)
                if (x != 103 || y != start) Assert.That(packed.TryReadPrivate(x, y, out _), Is.True);
        }
        finally
        {
            (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.worldSurface, Main.rockLayer, Main.remixWorld) = saved;
            NPC.Spawner.fairyLog = oldFairyLog;
        }

        Point[] Run(TileGrid grid)
        {
            Main.tile = grid;
            var instance = new MysticLogFairiesEvent();
            instance.ScanWholeOverworldForLogs();
            Assert.That(NPC.Spawner.fairyLog, Is.True);
            return instance._stumpCoords.ToArray();
        }
    }
#endif

    [Test]
    public void NativeWiringLiquidSurfaceAndLightMaskMatchAcrossPageEdge()
    {
        const int width = 100, height = 128, x = 63, y = 64;
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.netMode, Main.dedServ, Main.tileSolid[1], Main.tileSolidTop[1]);
        try
        {
            Main.maxTilesX = width;
            Main.maxTilesY = height;
            Main.netMode = 0;
            Main.dedServ = true;
            Main.tileSolid[1] = true;
            Main.tileSolidTop[1] = false;
            var paged = new PagedNativeTileCollection(width, height);
            var packed = new PackedNativeTileCollection(width, height);
            for (int i = 0; i < width; i++)
            for (int j = 0; j < height; j++)
            {
                paged[i,j] = new Tile();
                packed.ClearCell(i,j);
            }
            var expected = Exercise(paged);
            var actual = Exercise(packed);
            Assert.That(expected.Placed && expected.Actuated && expected.Inactive && expected.Wired, Is.True);
            Assert.That(expected.WaterFound, Is.True);
            Assert.That(actual, Is.EqualTo(expected));
        }
        finally { (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.netMode, Main.dedServ, Main.tileSolid[1], Main.tileSolidTop[1]) = saved; }

        static (bool Placed, bool Actuated, bool Inactive, bool Wired, bool WaterFound, float WaterLine, LightMaskMode Mask) Exercise(TileGrid grid)
        {
            Main.tile = grid;
            var t = grid[x,y];
            t.type = 1;
            t.active(true);
            t.actuator(true);
            var scanner = new TileLightScanner();
            var mask = scanner.GetMaskMode(x,y);
            bool placed = WorldGen.PlaceWire(x,y);
            bool actuated = Wiring.Actuate(x,y);
            bool inactive = t.inActive();
            bool wired = t.wire();
            grid[x + 1,y].liquid = 190;
            bool water = Collision.GetWaterLine(x + 1,y,out float line);
            return (placed, actuated, inactive, wired, water, line, mask);
        }
    }
}
