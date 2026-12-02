using NUnit.Framework;
using Terraria;
using Terraria.Graphics.Light;
using Vega.Terraria.Worlds;
using TileGrid = Terraria.TileMap;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class NativeTileMechanicsTests
{

    [Test]
    public void NativeSoaWiringLiquidSurfaceAndLightMaskArePreserved()
    {
        const int width = 100, height = 128, x = 63, y = 64;
        var saved = (Main.tile, Main.maxTilesX, Main.maxTilesY, Main.netMode, Main.dedServ, Main.tileSolid[1], Main.tileSolidTop[1]);
        bool oldBlockLight = Main.tileBlockLight[1];
        try
        {
            Main.maxTilesX = width;
            Main.maxTilesY = height;
            Main.netMode = 0;
            Main.dedServ = true;
            Main.tileSolid[1] = true;
            Main.tileSolidTop[1] = false;
            Main.tileBlockLight[1] = true;
            var actual = Exercise(NativeTileTestGrid.Create(width, height));
            Assert.That(actual.Placed && actual.Actuated && actual.Inactive && actual.Wired, Is.True);
            Assert.That(actual.WaterFound, Is.True);
            Assert.That(actual.Mask, Is.EqualTo(LightMaskMode.Solid));
        }
        finally
        {
            NativeTileTestGrid.Set(saved.Item1);
            Main.tileBlockLight[1] = oldBlockLight;
            (Main.maxTilesX, Main.maxTilesY, Main.netMode, Main.dedServ, Main.tileSolid[1], Main.tileSolidTop[1]) =
                (saved.Item2, saved.Item3, saved.Item4, saved.Item5, saved.Item6, saved.Item7);
        }

        static (bool Placed, bool Actuated, bool Inactive, bool Wired, bool WaterFound, float WaterLine, LightMaskMode Mask) Exercise(TileGrid grid)
        {
            NativeTileTestGrid.Set(grid);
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
