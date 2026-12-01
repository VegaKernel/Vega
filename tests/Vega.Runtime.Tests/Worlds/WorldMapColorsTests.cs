using Microsoft.Xna.Framework;
using NUnit.Framework;
using Terraria.ID;
using Terraria.Map;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Main = Terraria.Main;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture, NonParallelizable]
public sealed class WorldMapColorsTests
{
    [OneTimeSetUp]
    public void LoadNativeMapDependency() => TerrariaWorldMapColors.EnsureMapLibraryLoaded();

    [Test]
    public async Task CooperativeRgbCaptureUsesNativePaletteWithoutAllocatingMapAndRejectsChangedWorld()
    {
        var oldGrid = Main.tile; var oldFile = Main.ActiveWorldFileData; var oldMap = Main.Map;
        int oldWidth = Main.maxTilesX, oldHeight = Main.maxTilesY;
        double oldSurface = Main.worldSurface, oldRock = Main.rockLayer;
        bool oldMenu = Main.gameMenu;
        var oldArea = MapHelper.sceneArea; float oldSnow = MapHelper.sceneSnowiness;
        try
        {
            Main.gameMenu = false; Main.maxTilesX = Main.maxTilesY = 128;
            Main.worldSurface = 30; Main.rockLayer = 60;
            Main.Map = null;
            Main.tile = new global::TerrariaRuntime.DefaultCollection<global::Terraria.ITile>(128,128);
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            for (int y = 0; y < 128; y++)
            for (int x = 0; x < 128; x++)
            {
                var tile = Main.tile[x,y] = new global::Terraria.Tile();
                if ((x+y)%2 == 0) { tile.active(true); tile.type=TileID.Stone; }
            }
            var dispatcher = new Scheduler();
            var service = new TerrariaWorldMapColors(dispatcher, WorldId.Primary);
            var bounds = new SceneBounds(1, 1, 100, 100);
            var task = service.CaptureAsync(WorldId.Primary, bounds).AsTask();
            Assert.That(dispatcher.Step!(), Is.False, "A large area must yield between slices.");
            Assert.That(task.IsCompleted, Is.False);
            Assert.That(MapHelper.sceneArea, Is.EqualTo(oldArea));
            Assert.That(MapHelper.sceneSnowiness, Is.EqualTo(oldSnow));
            while (!dispatcher.Step!()) { }
            var result = (await task)!;
            Assert.That(result.WorldFileId, Is.EqualTo(Main.ActiveWorldFileData.UniqueId));
            Assert.That(result.Rgb24.Length, Is.EqualTo(30000));
            var expected = MapHelper.GetMapTileXnaColor(MapHelper.CreateMapTile(1,1,255), 1,1);
            Assert.That(result.Rgb24.Span[..3].ToArray(), Is.EqualTo(new[] { expected.R,expected.G,expected.B }));
            Assert.That(Main.Map, Is.Null);
            Assert.That(await service.CaptureAsync(new("other"), bounds), Is.Null);
            Assert.That(await service.CaptureAsync(WorldId.Primary, new(0,0,1000,1000)), Is.Null);
            task = service.CaptureAsync(WorldId.Primary, bounds).AsTask();
            Assert.That(dispatcher.Step!(), Is.False);
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            Assert.That(dispatcher.Step!(), Is.True);
            Assert.That(await task, Is.Null);
            using var cancellation = new CancellationTokenSource();
            task = service.CaptureAsync(WorldId.Primary, bounds, cancellation.Token).AsTask();
            Assert.That(dispatcher.Step!(), Is.False);
            cancellation.Cancel();
            Assert.That(dispatcher.Step!(), Is.True);
            Assert.That(task.IsCompleted, Is.True);
            Assert.That(task.IsCanceled || task.Result is null, Is.True);
        }
        finally
        {
            Main.tile = oldGrid; Main.ActiveWorldFileData = oldFile; Main.Map = oldMap;
            Main.maxTilesX = oldWidth; Main.maxTilesY = oldHeight; Main.gameMenu = oldMenu;
            Main.worldSurface = oldSurface; Main.rockLayer = oldRock;
            MapHelper.sceneArea = oldArea; MapHelper.sceneSnowiness = oldSnow;
        }
    }

    private sealed class Scheduler : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) => throw new NotSupportedException();
        public Func<bool>? Step { get; private set; }
        public bool TrySchedule(string name, Func<bool> step) { Step = step; return true; }
    }
}
