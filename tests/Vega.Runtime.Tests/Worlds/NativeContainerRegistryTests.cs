using NUnit.Framework;
using Terraria.ID;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Main = Terraria.Main;
using Chest = Terraria.Chest;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture, NonParallelizable]
public sealed class NativeContainerRegistryTests
{
    [Test]
    public async Task DetachedDresserObservationRespectsContentsAndItsOwnThreeCellWidth()
    {
        var originalGrid = Main.tile;
        var originalChests = Main.chest;
        var originalCoordinates = Chest._chestsByCoords;
        int width = Main.maxTilesX, height = Main.maxTilesY;
        try
        {
            Main.maxTilesX = Main.maxTilesY = 16;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(16,16));
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++) Main.tile[x,y].ClearEverything();
            Main.chest = new Chest[originalChests.Length];
            Chest._chestsByCoords = [];
            var dresser = Chest.CreateWorldChest(0, 4, 4);
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < 3; x++)
            {
                var tile = Main.tile[4+x,4+y];
                tile.active(true);
                tile.type = TileID.Dressers;
                tile.frameX = (short)(2 * 54 + x * 18);
                tile.frameY = (short)(y * 18);
            }

            var backend = new TerrariaChestBackend(new InlineDispatcher(), WorldId.Primary);
            var snapshot = await backend.CaptureAsync(new(WorldId.Primary, 4, 4));
            Assert.That(snapshot!.TileType, Is.EqualTo(TileID.Dressers));
            Assert.That(snapshot.Style, Is.EqualTo(2));
            for (int y = 4; y < 6; y++)
            for (int x = 4; x < 7; x++)
            {
                Assert.That((await backend.FindAtAsync(WorldId.Primary,x,y))?.Identity, Is.EqualTo(new ChestIdentity(WorldId.Primary,4,4)));
                Assert.That(NativeContainerRegistry.PreserveDresser(x,y,TileID.Dressers), Is.False);
                Assert.That(NativeContainerRegistry.IsDresser(x, y), Is.True);
            }
            Assert.That(await backend.FindAtAsync(WorldId.Primary,7,4), Is.Null);
            Assert.That(NativeContainerRegistry.IsDresser(7, 4), Is.False);
            Assert.That(NativeContainerRegistry.IsDresser(-1, 4), Is.False);
            // Pure observation of a detached, ordinary occupied container. No
            // native tile mutations, support removal or destruction are invoked.
            dresser.item[0].SetDefaults(ItemID.Torch);
            dresser.item[0].stack = 1;
            Assert.That(NativeContainerRegistry.PreserveDresser(6,5,TileID.Dressers), Is.True);
            Assert.That(NativeContainerRegistry.PreserveDresser(6,5,TileID.WorkBenches), Is.False);
            dresser.item[0].TurnToAir();
            Assert.That(NativeContainerRegistry.PreserveDresser(6,5,TileID.Dressers), Is.False);
        }
        finally
        {
            NativeTileTestGrid.Set(originalGrid);
            Main.chest = originalChests;
            Chest._chestsByCoords = originalCoordinates;
            Main.maxTilesX = width;
            Main.maxTilesY = height;
        }
    }

    [Test]
    public async Task DetachedNativeContainerCannotAuthorizeAReplacementRegistration()
    {
        var originalChests = Main.chest;
        var originalCoordinates = Chest._chestsByCoords;
        try
        {
            Main.chest = new Chest[originalChests.Length];
            Chest._chestsByCoords = [];
            var identity = new ChestIdentity(WorldId.Primary, 6, 6);
            var backend = new TerrariaChestBackend(new InlineDispatcher(), WorldId.Primary);
            var first = Chest.CreateWorldChest(0, identity.X, identity.Y);
            var observation = await backend.CaptureAsync(identity);
            var detached = new TerrariaObjectRegistration(0, chest: first);
            Chest.RemoveChest(0);
            var replacement = Chest.CreateWorldChest(0, identity.X, identity.Y);
            var current = await backend.CaptureAsync(identity);
            Assert.That(current!.Revision, Is.GreaterThan(observation!.Revision));
            Assert.That(detached.Installed, Is.False);
            Assert.That(() => detached.Remove(), Throws.InvalidOperationException);
            Assert.That(Main.chest[0], Is.SameAs(replacement));
            Assert.That((await backend.ReplaceAsync(new(identity, observation.Revision, [], "stale"))).Status,
                Is.EqualTo(ChestMutationStatus.RevisionConflict));
        }
        finally
        {
            Main.chest = originalChests;
            Chest._chestsByCoords = originalCoordinates;
        }
    }

    private sealed class InlineDispatcher : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => step();
    }
}
