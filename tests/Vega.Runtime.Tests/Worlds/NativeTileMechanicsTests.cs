using NUnit.Framework;
using Terraria;
using Terraria.Graphics.Light;
using Vega.Terraria.Worlds;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class NativeTileMechanicsTests
{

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
            var reference = new global::TerrariaRuntime.DefaultCollection<ITile>(width, height);
            for (int i = 0; i < width; i++)
            for (int j = 0; j < height; j++)
            {
                paged[i,j] = new Tile();
                reference[i,j] = new Tile();
            }
            var expected = Exercise(reference);
            var actual = Exercise(paged);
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
