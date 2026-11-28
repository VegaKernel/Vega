using NUnit.Framework;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.ObjectData;
using System.Text.Json;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Main = Terraria.Main;
using Chest = Terraria.Chest;
using Sign = Terraria.Sign;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture, NonParallelizable]
public sealed class ObjectHistoryTests
{
    [Test]
    public void HistoricalEntityDataRejectsLiveDummyNpcAndDoesNotSerializeLeashedEntityReferences()
    {
        var oldManager = TileEntity.manager;
        try
        {
            var dummy = new TETrainingDummy { type = 0, npc = 37, ID = 42 };
            var kite = new TEKiteAnchor { type = 1, itemType = ItemID.KiteBunny, ID = 43 };
            TileEntity.manager = new TileEntitiesManager { _nextEntityID = 2, _types = { [0] = dummy, [1] = kite } };
            var bounds = new SceneBounds(4,4,2,3);
            var occupied = new TerrariaObjectRegistration(-1, entity: dummy);
            Assert.That(occupied.IsBusy, Is.True);
            Assert.Throws<InvalidDataException>(() => TerrariaObjectRegistration.Decode(occupied.Encode(), bounds, TileID.TargetDummy, null));
            dummy.npc = -1;
            Assert.That(TerrariaObjectRegistration.Decode(occupied.Encode(), bounds, TileID.TargetDummy, null).Encode(), Is.EqualTo(occupied.Encode()));
            var tether = new TerrariaObjectRegistration(-1, entity: kite);
            string withoutLiveReference = tether.Encode();
            kite.leashedEntity = new global::Terraria.GameContent.LeashedEntities.FireflyLeashedCritter { active = true };
            Assert.That(tether.IsBusy, Is.True);
            Assert.That(tether.Encode(), Is.EqualTo(withoutLiveReference));
            Assert.That(TerrariaObjectRegistration.Decode(tether.Encode(), bounds, TileID.KiteAnchor, null).Encode(), Is.EqualTo(withoutLiveReference));
        }
        finally { TileEntity.manager = oldManager; }
    }

    [TestCase(TileID.Containers)]
    [TestCase(TileID.Signs)]
    [TestCase(TileID.ItemFrame)]
    [TestCase(TileID.DisplayDoll)]
    [TestCase(TileID.WeaponsRack2)]
    public async Task UndoDestroyedObjectRestoresRegistrationAndRejectsConcurrentChange(ushort type)
    {
        var grid = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY, mode = Main.netMode;
        var chests = Main.chest; var coords = Chest._chestsByCoords; var signs = Main.sign;
        var byId = TileEntity.ByID; var byPosition = TileEntity.ByPosition; var updates = TileEntity.UpdateEntities;
        var manager = TileEntity.manager;
        int oldNext = TileEntity.TileEntitiesNextID;
        byte frameType = TEItemFrame.EntityTypeID, dollType = TEDisplayDoll.EntityTypeID, rackType = TEWeaponsRack.EntityTypeID;
        var file = Main.ActiveWorldFileData;
        var data = TileObjectData._data;
        bool isSign = Main.tileSign[type], isChest = Main.tileContainer[type];
        try
        {
            Main.maxTilesX = Main.maxTilesY = 12;
            Main.netMode = 0;
            Main.tile = new global::TerrariaRuntime.DefaultCollection<global::Terraria.ITile>(12,12);
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            var bounds = new SceneBounds(4,4,type == TileID.WeaponsRack2 ? 3 : 2, type is TileID.DisplayDoll or TileID.WeaponsRack2 ? 3 : 2);
            for (int y = 4; y < bounds.Bottom; y++)
            for (int x = 4; x < bounds.Right; x++)
            {
                var tile = Main.tile[x,y] = new global::Terraria.Tile();
                tile.active(true); tile.type = type; tile.frameX = (short)((x - 4) * 18); tile.frameY = (short)((y - 4) * 18);
            }
            Main.chest = new Chest[chests.Length]; Chest._chestsByCoords = [];
            Main.sign = new Sign[signs.Length];
            TileEntity.ByID = []; TileEntity.ByPosition = []; TileEntity.UpdateEntities = [];
            TileEntity.manager = new TileEntitiesManager();
            TileEntity.manager.Register(new TEItemFrame());
            TileEntity.manager.Register(new TEDisplayDoll());
            TileEntity.manager.Register(new TEWeaponsRack());
            TileObjectData._data = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            TileObjectData._data[type] = ObjectTemplate(bounds);
            Main.tileSign[type] = type == TileID.Signs;
            Main.tileContainer[type] = type == TileID.Containers;
            if (type == TileID.Containers)
            {
                var chest = Chest.CreateWorldChest(7,4,4);
                chest.name = "History";
                chest.Resize(80);
                chest.item[79].SetDefaults(ItemID.Torch);
                chest.item[79].stack = 12;
            }
            else if (type == TileID.Signs) Main.sign[11] = new Sign { x = 4, y = 4, text = "History" };
            else
            {
                TileEntity entity;
                if (type == TileID.DisplayDoll)
                {
                    var doll = new TEDisplayDoll { type = TEDisplayDoll.EntityTypeID };
                    doll._equip[0].SetDefaults(ItemID.CopperHelmet);
                    doll._dyes[0].SetDefaults(ItemID.RedDye);
                    entity = doll;
                }
                else if (type == TileID.WeaponsRack2)
                {
                    var rack = new TEWeaponsRack { type = TEWeaponsRack.EntityTypeID };
                    rack.item.SetDefaults(ItemID.CopperShortsword);
                    entity = rack;
                }
                else
                {
                    var frame = new TEItemFrame { type = TEItemFrame.EntityTypeID };
                    frame.item.SetDefaults(ItemID.Torch);
                    entity = frame;
                }
                entity.Position = new Point16(4,4); entity.ID = 9;
                TileEntity.Add(entity);
            }
            var nativeTiles = TerrariaWorldTileService.CaptureArea(Main.tile, bounds).Area;
            Assert.That(TileObjectData.TryGetTileBounds(4, 4, out var rectangle), Is.True);
            Assert.That((rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height), Is.EqualTo((4, 4, bounds.Width, bounds.Height)));
            TerrariaObjectHistory? registered = null;
            for (int y = 0; y < bounds.Height; y++)
            for (int x = 0; x < bounds.Width; x++)
                TerrariaObjectHistory.ObserveCell(ref registered, bounds, 4+x, 4+y, nativeTiles[x,y]);
            var reg = TerrariaObjectRegistration.Find(4,4)!;
            var encoded = reg.Encode();
            if (type == TileID.Signs)
            {
                Main.sign[11].text = "changed";
                TerrariaObjectHistory? updated = null;
                TerrariaObjectHistory.ObserveCell(ref updated, bounds, 4, 4, nativeTiles[0,0]);
                var textOnly = TerrariaObjectHistory.Changes(WorldId.Primary, Main.ActiveWorldFileData.UniqueId, bounds,
                    nativeTiles.Tiles.ToArray(), registered, updated).Single();
                Assert.That(textOnly.Before.Tiles.Tiles, Is.EqualTo(textOnly.After.Tiles.Tiles));
                Assert.That(textOnly.Before.Registration, Is.Not.EqualTo(textOnly.After.Registration));
                Main.sign[11].text = "History";
            }
            reg.Remove();
            for (int y = 4; y < bounds.Bottom; y++)
            for (int x = 4; x < bounds.Right; x++) TerrariaWorldTileService.Apply(Main.tile[x,y], SceneTile.Air);
            var change = TerrariaObjectHistory.Changes(WorldId.Primary, Main.ActiveWorldFileData.UniqueId, bounds, nativeTiles.Tiles.ToArray(), registered, null).Single();
            change = JsonSerializer.Deserialize<WorldObjectEdit>(JsonSerializer.Serialize(change))!;
            Assert.That(change.Before.Registration, Is.EqualTo(encoded));
            Assert.That(change.After.Registration, Is.Null);
            using var service = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary);
            Assert.That((await service.ReplayObjectAsync(change with {WorldFileId = Guid.NewGuid()}, true)).Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
            Assert.That((await service.ReplayObjectAsync(change, true)).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(TerrariaObjectRegistration.Find(4,4)!.Encode(), Is.EqualTo(encoded));
            if (type == TileID.Containers)
            {
                var restored = Main.chest[Chest.FindChest(4,4)];
                Assert.That(restored.item[79].stack, Is.EqualTo(12));
                restored.item[79].stack++;
                Assert.That(TerrariaObjectHistory.Replay(bounds, change.Before, change.After).Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
                restored.item[79].stack--;
            }
            if (type == TileID.Signs) VerifySignRemovalDelivery(bounds, change);
            else Assert.That(TerrariaObjectHistory.Replay(bounds, change.Before, change.After).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(TerrariaObjectRegistration.Find(4,4), Is.Null);
        }
        finally
        {
            Main.tile = grid; Main.maxTilesX = width; Main.maxTilesY = height; Main.netMode = mode;
            Main.chest = chests; Chest._chestsByCoords = coords; Main.sign = signs;
            Main.tileSign[type] = isSign; Main.tileContainer[type] = isChest;
            TileEntity.manager = manager; TileEntity.ByID = byId; TileEntity.ByPosition = byPosition;
            TileEntity.UpdateEntities = updates; TileEntity.TileEntitiesNextID = oldNext;
            TEItemFrame.EntityTypeID = frameType; TEDisplayDoll.EntityTypeID = dollType; TEWeaponsRack.EntityTypeID = rackType;
            TileObjectData._data = data; Main.ActiveWorldFileData = file;
        }
    }
    private sealed class InlineGameThread : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    private static void VerifySignRemovalDelivery(SceneBounds bounds, WorldObjectEdit change)
    {
        const int slot = 228;
        var oldClient = global::Terraria.Netplay.Clients[slot];
        var oldPlayer = Main.player[slot];
        var client = new global::Terraria.RemoteClient { Id = slot, TileSections = new bool[1,1] };
        var socket = new global::Terraria.Net.Sockets.TcpSocket();
        var calls = new List<(int Type, int Slot, int X, int Y, int W, int H)>();
        void Capture(object? sender, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before) return;
            calls.Add((e.MsgType, e.RemoteClient, e.Number, (int)e.Number2, (int)e.Number3, (int)e.Number4));
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
        }
        try
        {
            Main.netMode = 2;
            Main.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot };
            global::Terraria.Netplay.Clients[slot] = client;
            client.Activate(socket);
            client.TileSections[0,0] = true;
            global::TerrariaRuntime.Hooks.NetMessage.SendData += Capture;
            Assert.That(TerrariaObjectHistory.Replay(bounds, change.Before, change.After), Is.EqualTo(new WorldObjectReplayResult(WorldTileMutationStatus.Applied)));
            Assert.That(calls.Select(c => c.Type), Is.EqualTo(new int[] { MessageID.TileManipulation, MessageID.TileSection }));
            Assert.That(calls[1], Is.EqualTo(((int)MessageID.TileSection, slot, bounds.X, bounds.Y, bounds.Width, bounds.Height)));
            calls.Clear();
            client.TileSections[0,0] = false;
            Assert.That(TerrariaObjectHistory.Replay(bounds, change.After, change.Before).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(TerrariaObjectHistory.Replay(bounds, change.Before, change.After).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(calls, Is.Empty);
        }
        finally
        {
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Capture;
            global::Terraria.Netplay.Clients[slot] = oldClient; Main.player[slot] = oldPlayer; Main.netMode = 0;
            ((global::Terraria.Net.Sockets.ISocket)socket).Close();
        }
    }

    private static TileObjectData ObjectTemplate(SceneBounds bounds)
    {
        var template = new TileObjectData(null);
        template.SetupBaseObject();
        template.Width = bounds.Width;
        template.Height = bounds.Height;
        template.CoordinateWidth = 16;
        template.CoordinateHeights = Enumerable.Repeat(16, bounds.Height).ToArray();
        template.CoordinatePadding = 2;
        template.Calculate();
        return template;
    }

    internal static void WithObservedSign(Action<Sign> readAndEdit)
    {
        var oldSign = Main.sign[0];
        var oldFile = Main.ActiveWorldFileData;
        var oldData = TileObjectData._data;
        bool oldIsSign = Main.tileSign[TileID.Signs];
        var bounds = new SceneBounds(4,4,2,2);
        var oldTiles = TerrariaWorldTileService.CaptureArea(Main.tile,bounds).Area;
        try
        {
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            TileObjectData._data = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            TileObjectData._data[TileID.Signs] = ObjectTemplate(bounds);
            Main.tileSign[TileID.Signs] = true;
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
                TerrariaWorldTileService.Apply(Main.tile[4+x,4+y], new SceneTile(TileID.Signs, FrameX:(short)(x*18), FrameY:(short)(y*18), Flags:SceneTileFlags.Active));
            var sign = Main.sign[0] = new Sign {x=4,y=4,text="before"};
            readAndEdit(sign);
        }
        finally
        {
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++) TerrariaWorldTileService.Apply(Main.tile[4+x,4+y], oldTiles[x,y]);
            Main.sign[0] = oldSign; Main.ActiveWorldFileData = oldFile;
            Main.tileSign[TileID.Signs] = oldIsSign; TileObjectData._data = oldData;
        }
    }
}
