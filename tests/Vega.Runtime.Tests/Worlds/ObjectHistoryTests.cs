using NUnit.Framework;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.ObjectData;
using System.Text.Json;
using Vega.Contracts.Scenes;
using Vega.Contracts.Players;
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
    public async Task EditorCanPasteSamePylonStyleTwiceAndUndoIndependently()
    {
        var grid = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY, mode = Main.netMode;
        var file = Main.ActiveWorldFileData;
        var data = NativeTestAccess.TileData;
        var byId = TileEntity.ByID; var byPosition = TileEntity.ByPosition; var updates = TileEntity.UpdateEntities;
        var manager = TileEntity.manager; int next = TileEntity.TileEntitiesNextID;
        var system = Main.PylonSystem; byte id = TETeleportationPylon.EntityTypeID;
        try
        {
            Main.maxTilesX = Main.maxTilesY = 24;
            Main.netMode = 0;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(24, 24));
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            Main.PylonSystem = new global::Terraria.GameContent.TeleportPylonsSystem();
            TileEntity.ByID = []; TileEntity.ByPosition = []; TileEntity.UpdateEntities = [];
            TileEntity.manager = new TileEntitiesManager();
            TileEntity.manager.Register(new TETeleportationPylon());
            NativeTestAccess.TileData = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            NativeTestAccess.TileData[TileID.TeleportationPylon] = ObjectTemplate(new(0, 0, 3, 4));
            using var service = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary);

            var tiles = Enumerable.Range(0, 12).Select(i => new SceneTile(TileID.TeleportationPylon,
                FrameX: (short)(7 * 54 + i % 3 * 18), FrameY: (short)(i / 3 * 18), Flags: SceneTileFlags.Active)).ToArray();
            var doc = new TerraRuntime.Schematics.SchematicDocument
            {
                ContentVersion = Main.curRelease, Width = 3, Height = 4,
                Tiles = tiles.Select(TerrariaSchematicCapture.ToSchematicTile).ToArray(),
                TileEntities = [new TerraRuntime.Schematics.SchematicTeleportationPylonTileEntity(0, 0)]
            };
            var image = TerrariaSchematicObjects.ToSection(doc, new(3, 4, tiles));
            var left = (await service.CaptureSectionAsync(WorldId.Primary, new(3, 4, 3, 4)))!;
            var right = (await service.CaptureSectionAsync(WorldId.Primary, new(12, 4, 3, 4)))!;
            Assert.That((await service.ReplaceSectionAsServerAsync(left, image)).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            var second = await service.ReplaceSectionAsServerAsync(right, image);
            Assert.That(second.Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(Main.PylonSystem.Pylons.Select(p => (int)p.PositionInTiles.X), Is.EquivalentTo(new[] { 3, 12 }));
            Assert.That(TETeleportationPylon.PlacementPreviewHook_CheckIfCanPlace(18, 4, style: 7), Is.EqualTo(1));

            var undo = await service.ReplaceSectionAsServerAsync(second.After!, right.Image);
            Assert.That(undo.Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(Main.PylonSystem.Pylons.Single().PositionInTiles.X, Is.EqualTo(3));
            var bad = tiles.Select(t => t with { FrameX = (short)(t.FrameX + 54 * 20) }).ToArray();
            Assert.Throws<TerraRuntime.Schematics.SchematicFormatException>(() =>
                TerrariaSchematicObjects.ToSection(doc, new(3, 4, bad)));
            var redo = await service.ReplaceSectionAsServerAsync(undo.After!, second.After!.Image);
            Assert.That(redo.Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            var combined = (await service.CaptureSectionAsync(WorldId.Primary, new(3, 4, 12, 4)))!;
            Assert.That(combined.Image.Objects, Has.Count.EqualTo(2));
            var both = new TerrariaSchematicCapture(new InlineGameThread()).Capture(new(3, 4, 12, 4));
            Assert.That(TerrariaSchematicObjects.ToSection(both, combined.Image.Tiles).Objects, Has.Count.EqualTo(2));
        }
        finally
        {
            NativeTileTestGrid.Set(grid); Main.maxTilesX = width; Main.maxTilesY = height; Main.netMode = mode;
            Main.ActiveWorldFileData = file; NativeTestAccess.TileData = data;
            TileEntity.manager = manager; TileEntity.ByID = byId; TileEntity.ByPosition = byPosition;
            TileEntity.UpdateEntities = updates; TileEntity.TileEntitiesNextID = next;
            Main.PylonSystem = system; TETeleportationPylon.EntityTypeID = id;
        }
    }

    [Test]
    public async Task ObjectRepairHonorsCompleteFootprintsSessionsStoredDataAndOpenContainers()
    {
        var grid = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY, mode = Main.netMode;
        var chests = Main.chest; var coords = Chest._chestsByCoords; var signs = Main.sign;
        var byId = TileEntity.ByID; var byPosition = TileEntity.ByPosition; var updates = TileEntity.UpdateEntities;
        var manager = TileEntity.manager; int oldNext = TileEntity.TileEntitiesNextID;
        var data = NativeTestAccess.TileData; byte frameType = TEItemFrame.EntityTypeID;
        bool isSign = Main.tileSign[TileID.Signs], isChest = Main.tileContainer[TileID.Containers];
        const int slot = 224;
        var previous = Main.player[slot];
        try
        {
            Main.maxTilesX = Main.maxTilesY = 20;
            Main.netMode = 0;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(20,20));
            Main.chest = new Chest[chests.Length]; Chest._chestsByCoords = [];
            Main.sign = new Sign[signs.Length];
            Main.sign[11] = new Sign { x = 2, y = 10, text = string.Empty };
            TileEntity.ByID = []; TileEntity.ByPosition = []; TileEntity.UpdateEntities = [];
            TileEntity.manager = new TileEntitiesManager();
            TileEntity.manager.Register(new TEItemFrame());
            Main.tileSign[TileID.Signs] = Main.tileContainer[TileID.Containers] = true;
            NativeTestAccess.TileData = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            var area = new SceneBounds(2, 2, 10, 3);
            foreach (var (left, type) in new[] { (2, TileID.Signs), (5, TileID.Containers), (9, TileID.ItemFrame) })
            {
                NativeTestAccess.TileData[type] = ObjectTemplate(new(left, 2, 2, 2));
                for (int y = 0; y < 2; y++)
                for (int x = 0; x < 2; x++)
                    TerrariaWorldTileService.Apply(Main.tile[left+x,2+y],
                        new SceneTile(type, FrameX: (short)(x*18), FrameY: (short)(y*18), Flags: SceneTileFlags.Active));
            }
            using var service = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary);
            var editor = new PlayerSnapshot(new(slot), "editor", false, 100, 100, 20, 20, default, false, 0)
                { SessionId = PlayerSessionId.New(), WorldId = WorldId.Primary };
            const WorldObjectRepairMode activate = WorldObjectRepairMode.RegisterMissing;
            const WorldObjectRepairMode cleanup = WorldObjectRepairMode.RemoveEmptyOrphans;
            Assert.That((await service.RepairObjectsAsync(editor, area, activate)).ErrorCode, Is.EqualTo("world.sections.build_denied"));
            service.ConfigureSectionEditing((actor, region) => actor == editor && area == region);
            Assert.That((await service.RepairObjectsAsync(editor with { SessionId = PlayerSessionId.New() }, area, activate)).Status,
                Is.EqualTo(WorldTileMutationStatus.Invalid));
            Assert.That((await service.RepairObjectsAsServerAsync(new(2, 2, 1, 2), activate)).Changed, Is.Zero);
            // The first two objects have been installed by the time the invalid entity type is reached.
            byte validType = TEItemFrame.EntityTypeID;
            TEItemFrame.EntityTypeID = byte.MaxValue;
            Assert.That((await service.RepairObjectsAsync(editor, area, activate)).Status, Is.EqualTo(WorldTileMutationStatus.Failed));
            Assert.That(Main.sign[0], Is.Null);
            Assert.That(Chest.FindChest(5, 2), Is.EqualTo(-1));
            TEItemFrame.EntityTypeID = validType;
            Main.tile[6,3].active(false);
            Assert.That(TerrariaWorldTileService.RestoreMissingContainersOnLoad().Changed, Is.Zero);
            Main.tile[6,3].active(true);
            Assert.That(TerrariaWorldTileService.RestoreMissingContainersOnLoad().Changed, Is.EqualTo(1));
            Assert.That(await service.CaptureSectionAsync(WorldId.Primary, new(5,2,2,2)), Is.Not.Null);
            Assert.That((await service.RepairObjectsAsync(editor, area, activate, WorldObjectKind.Sign)).Changed, Is.EqualTo(1));
            Assert.That((await service.RepairObjectsAsync(editor, area, activate)).Changed, Is.EqualTo(1));
            Assert.That((await service.RepairObjectsAsync(editor, area, activate)).Changed, Is.Zero);
            var captured = (await service.CaptureSectionAsync(WorldId.Primary, area))!;
            Assert.That(captured.Image.Objects.Select(o => o.IsEmptyContainerOrSign), Is.EqualTo(new[] { true, true, false }));
            var sign = Main.sign[0];
            var chest = Main.chest[Chest.FindChest(5,2)];
            var frame = (TEItemFrame)TileEntity.ByPosition[new(9,2)];
            sign.text = " ";
            chest.Resize(80);
            chest.item[79].SetDefaults(ItemID.Torch);
            Assert.That(TerrariaWorldTileService.RestoreMissingContainersOnLoad().Changed, Is.Zero);
            Assert.That(Main.chest[Chest.FindChest(5,2)], Is.SameAs(chest));
            Assert.That(chest.item[79].type, Is.EqualTo(ItemID.Torch));
            frame.item.SetDefaults(ItemID.Torch);
            for (int y = area.Y; y < area.Bottom; y++)
            for (int x = area.X; x < area.Right; x++) Main.tile[x,y].active(false);
            Assert.That((await service.RepairObjectsAsync(editor, area, cleanup)).Skipped, Is.EqualTo(3));
            Assert.That(chest.item[79].type, Is.EqualTo(ItemID.Torch));
            Assert.That(Main.sign[0], Is.SameAs(sign));
            Assert.That(TileEntity.ByPosition[new(9,2)], Is.SameAs(frame));
            chest.item[79] = new();
            chest.name = "saved name";
            Assert.That((await service.RepairObjectsAsync(editor, area, cleanup)).Changed, Is.Zero);
            chest.name = sign.text = string.Empty;
            Main.player[slot] = new global::Terraria.Player { active = true, chest = chest.index, sign = -1 };
            Assert.That((await service.RepairObjectsAsync(editor, area, cleanup)).Changed, Is.EqualTo(1));
            Assert.That(Main.chest[chest.index], Is.SameAs(chest));
            Assert.That(Main.sign[0], Is.Null);
            Main.player[slot].chest = -1;
            frame.item.TurnToAir();
            Assert.That((await service.RepairObjectsAsServerAsync(area, cleanup)).Changed, Is.EqualTo(2));
            Assert.That(Chest.FindChest(5,2), Is.EqualTo(-1));
            Assert.That(TileEntity.ByPosition, Is.Empty);
            Assert.That(Main.sign[11], Is.Not.Null);
        }
        finally
        {
            NativeTileTestGrid.Set(grid); Main.maxTilesX = width; Main.maxTilesY = height; Main.netMode = mode;
            Main.chest = chests; Chest._chestsByCoords = coords; Main.sign = signs; Main.player[slot] = previous;
            Main.tileSign[TileID.Signs] = isSign; Main.tileContainer[TileID.Containers] = isChest;
            TileEntity.manager = manager; TileEntity.ByID = byId; TileEntity.ByPosition = byPosition;
            TileEntity.UpdateEntities = updates; TileEntity.TileEntitiesNextID = oldNext;
            TEItemFrame.EntityTypeID = frameType; NativeTestAccess.TileData = data;
        }
    }

    [Test]
    public async Task NativeChestRegenerationCreatesRegistrationAndContentsAndFindsAllFourCells()
    {
        var grid = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY, mode = Main.netMode;
        var chests = Main.chest; var coords = Chest._chestsByCoords;
        var data = NativeTestAccess.TileData;
        bool solid = Main.tileSolid[TileID.Stone], container = Main.tileContainer[TileID.Containers];
        try
        {
            Main.maxTilesX = Main.maxTilesY = 40;
            Main.netMode = 0;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(40,40));
            for (int y = 0; y < 40; y++)
            for (int x = 0; x < 40; x++) Main.tile[x,y].ClearEverything();
            Main.chest = new Chest[chests.Length]; Chest._chestsByCoords = [];
            Main.tileContainer[TileID.Containers] = true;
            Main.tileSolid[TileID.Stone] = true;
            NativeTestAccess.TileData = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            var template = ObjectTemplate(new(10,10,2,2));
            template.Origin = new Point16(0,1);
            NativeTestAccess.TileData[TileID.Containers] = template;
            for (int x = 10; x < 12; x++)
            {
                Main.tile[x,12].active(true); Main.tile[x,12].type = TileID.Stone;
            }
            var backend = new TerrariaChestBackend(new InlineGameThread(), WorldId.Primary);
            var request = new ChestPlacementRequest(10, 10, Name: "Rewards", Items: [new(3, ItemID.Torch, 12, 0)]);
            var placed = await backend.PlaceAsync(WorldId.Primary, request);
            Assert.That(placed.Status, Is.EqualTo(ChestMutationStatus.Applied), placed.ErrorCode);
            Assert.That(placed.After!.Items[3], Is.EqualTo(request.Items![0]));
            Assert.That(placed.After.TileType, Is.EqualTo(request.TileType));
            Assert.That(placed.After.Style, Is.EqualTo(request.Style));
            var identity = placed.After.Identity;
            for (int y = 10; y < 12; y++)
            for (int x = 10; x < 12; x++)
                Assert.That((await backend.FindAtAsync(WorldId.Primary, x, y))?.Identity, Is.EqualTo(identity));
            Assert.That(await backend.FindAtAsync(new("other"), 10, 10), Is.Null);
            Assert.That((await backend.SearchAsync(WorldId.Primary, new("reward", new(9,9,4,4), ItemID.Torch)))!.Matches.Single().Identity, Is.EqualTo(identity));
            Assert.That((await backend.SearchAsync(WorldId.Primary, new(ItemType: ItemID.CopperShortsword)))!.Matches, Is.Empty);
            Assert.That((await backend.PlaceAsync(WorldId.Primary, request)).IsSuccess, Is.False);
            Assert.That((await backend.CaptureAsync(identity))!.Items[3], Is.EqualTo(request.Items[0]));
            var restocked = await backend.ReplaceAsync(new(identity, placed.After.Revision, [new(0, ItemID.Torch, 20, 0)], "regen"));
            Assert.That(restocked.Status, Is.EqualTo(ChestMutationStatus.Applied));
            Assert.That(restocked.After!.Items[0].Stack, Is.EqualTo(20));
            Assert.That(restocked.After.Items[3].ItemType, Is.Zero);
            Assert.That(restocked.After.TileType, Is.EqualTo(request.TileType));
            Assert.That(restocked.After.Style, Is.EqualTo(request.Style));
            Assert.That((await backend.ReplaceAsync(new(identity, placed.After.Revision, [], "stale"))).Status, Is.EqualTo(ChestMutationStatus.RevisionConflict));
            Chest.RemoveChest(Chest.FindChest(10,10));
            for (int y = 10; y < 12; y++)
            for (int x = 10; x < 12; x++) Main.tile[x,y].active(false);
            var saved = placed.After;
            var restored = await backend.PlaceAsync(WorldId.Primary, new(identity.X, identity.Y, saved.TileType!.Value,
                saved.Style!.Value, saved.Name, saved.Items));
            Assert.That(restored.Status, Is.EqualTo(ChestMutationStatus.Applied), restored.ErrorCode);
            Assert.That(restored.After!.Revision, Is.GreaterThan(restocked.After.Revision));
            Assert.That(restored.After.Items[3], Is.EqualTo(request.Items[0]));
            Assert.That(restored.After.Name, Is.EqualTo(saved.Name));
            Assert.That(restored.After.TileType, Is.EqualTo(saved.TileType));
            Assert.That(restored.After.Style, Is.EqualTo(saved.Style));
            for (int y = 10; y < 12; y++)
            for (int x = 10; x < 12; x++) Main.tile[x,y].frameX += 36;
            var restyled = await backend.CaptureAsync(identity);
            Assert.That(restyled!.Style, Is.EqualTo(1));
            Assert.That(restyled.Revision, Is.GreaterThan(restored.After.Revision));
            Assert.That((await backend.ReplaceAsync(new(identity, restored.After.Revision, [], "stale"))).Status,
                Is.EqualTo(ChestMutationStatus.RevisionConflict));
        }
        finally
        {
            NativeTileTestGrid.Set(grid); Main.maxTilesX = width; Main.maxTilesY = height; Main.netMode = mode;
            Main.chest = chests; Chest._chestsByCoords = coords; NativeTestAccess.TileData = data;
            Main.tileSolid[TileID.Stone] = solid; Main.tileContainer[TileID.Containers] = container;
        }
    }

    [Test]
    public void HistoricalEntityDataRejectsLiveDummyNpcAndDoesNotSerializeLeashedEntityReferences()
    {
        var oldManager = TileEntity.manager;
        try
        {
            var dummy = new TETrainingDummy { type = 0, npc = 37, ID = 42 };
            var kite = new TEKiteAnchor { type = 1, itemType = ItemID.KiteBunny, ID = 43 };
            TileEntity.manager = NativeTestAccess.CreateEntityManager(2, new() { [0] = dummy, [1] = kite });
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
        var data = NativeTestAccess.TileData;
        bool isSign = Main.tileSign[type], isChest = Main.tileContainer[type];
        try
        {
            Main.maxTilesX = Main.maxTilesY = 12;
            Main.netMode = 0;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(12,12));
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            var bounds = new SceneBounds(4,4,type == TileID.WeaponsRack2 ? 3 : 2, type is TileID.DisplayDoll or TileID.WeaponsRack2 ? 3 : 2);
            for (int y = 4; y < bounds.Bottom; y++)
            for (int x = 4; x < bounds.Right; x++)
            {
                var tile = Main.tile[x,y];
                tile.active(true); tile.type = type; tile.frameX = (short)((x - 4) * 18); tile.frameY = (short)((y - 4) * 18);
            }
            Main.chest = new Chest[chests.Length]; Chest._chestsByCoords = [];
            Main.sign = new Sign[signs.Length];
            TileEntity.ByID = []; TileEntity.ByPosition = []; TileEntity.UpdateEntities = [];
            TileEntity.manager = new TileEntitiesManager();
            TileEntity.manager.Register(new TEItemFrame());
            TileEntity.manager.Register(new TEDisplayDoll());
            TileEntity.manager.Register(new TEWeaponsRack());
            NativeTestAccess.TileData = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            NativeTestAccess.TileData[type] = ObjectTemplate(bounds);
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
            await VerifyLiveSectionClipboard(service, bounds);
            if (type == TileID.Signs) VerifySignRemovalDelivery(bounds, change);
            else Assert.That(TerrariaObjectHistory.Replay(bounds, change.Before, change.After).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(TerrariaObjectRegistration.Find(4,4), Is.Null);
        }
        finally
        {
            NativeTileTestGrid.Set(grid); Main.maxTilesX = width; Main.maxTilesY = height; Main.netMode = mode;
            Main.chest = chests; Chest._chestsByCoords = coords; Main.sign = signs;
            Main.tileSign[type] = isSign; Main.tileContainer[type] = isChest;
            TileEntity.manager = manager; TileEntity.ByID = byId; TileEntity.ByPosition = byPosition;
            TileEntity.UpdateEntities = updates; TileEntity.TileEntitiesNextID = oldNext;
            TEItemFrame.EntityTypeID = frameType; TEDisplayDoll.EntityTypeID = dollType; TEWeaponsRack.EntityTypeID = rackType;
            NativeTestAccess.TileData = data; Main.ActiveWorldFileData = file;
        }
    }
    private static async Task VerifyLiveSectionClipboard(TerrariaWorldTileService service, SceneBounds source)
    {
        const int slot = 227;
        var oldClient = global::Terraria.Netplay.Clients[slot];
        var oldPlayer = Main.player[slot];
        var editor = new PlayerSnapshot(new(slot), "editor", false, 100, 100, 20, 20, new(16, 128), false, 0)
            { SessionId = PlayerSessionId.New(), WorldId = WorldId.Primary };
        var client = new global::Terraria.RemoteClient { Id = slot, TileSections = new bool[1,1] };
        var socket = new global::Terraria.Net.Sockets.TcpSocket();
        var packets = new List<int>();
        void Observe(object? sender, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before) return;
            if (e.RemoteClient == slot) packets.Add(e.MsgType);
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
        }
        int oldMode = Main.netMode;
        try
        {
            Main.netMode = 2;
            Main.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, chest = -1, sign = -1 };
            global::Terraria.Netplay.Clients[slot] = client;
            client.Activate(socket);
            client.TileSections[0,0] = true;
            global::TerrariaRuntime.Hooks.NetMessage.SendData += Observe;
            var clipboard = (await service.CaptureSectionAsync(WorldId.Primary, source))!;
            var width = source.Width;
            var destination = new SceneBounds(1, 8, width * 2, source.Height);
            for (int y = destination.Y; y < destination.Bottom; y++)
            for (int x = destination.X; x < destination.Right; x++) Main.tile[x,y].ClearEverything();
            var empty = (await service.CaptureSectionAsync(WorldId.Primary, destination))!;
            var obj = clipboard.Image.Objects.Single();
            var image = new WorldSectionImage(SceneTileArea.Create(destination.Width, destination.Height, clipboard.Image.Tiles,
                (output, tiles) =>
                {
                    for (int i = 0; i < output.Length; i++) output[i] = tiles[i % width, i / destination.Width];
                }), [obj, obj with { Bounds = obj.Bounds with { X = width } }]);
            service.ConfigureSectionEditing((candidate, area) => candidate == editor && area == destination);
            Assert.That((await service.ReplaceSectionAsync(editor with { SessionId = PlayerSessionId.New() }, empty, image)).ErrorCode, Is.EqualTo("world.sections.build_denied"));
            var paste = await service.ReplaceSectionAsync(editor, empty, image);
            Assert.That(paste.Status, Is.EqualTo(WorldTileMutationStatus.Applied), paste.ErrorCode);
            Assert.That(packets, Does.Contain((int)MessageID.TileSection));
            Assert.That(paste.After!.Image.Objects, Is.EqualTo(image.Objects));
            Assert.That((await service.ReplaceSectionAsync(editor, empty, image)).Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
            var corrupt = image with { Objects = [obj, image.Objects[1] with { Registration = "invalid" }] };
            packets.Clear();
            Assert.That((await service.ReplaceSectionAsync(editor, paste.After, corrupt)).Status, Is.EqualTo(WorldTileMutationStatus.Failed));
            Assert.That(packets, Is.Empty, "An incomplete edit must not reach clients.");
            Assert.That((await service.ReplaceSectionAsync(editor, paste.After, empty.Image)).Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(TerrariaObjectRegistration.Find(destination.X, destination.Y), Is.Null);
            Assert.That(TerrariaObjectRegistration.Find(destination.X + width, destination.Y), Is.Null);
        }
        finally
        {
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Observe;
            Main.netMode = oldMode;
            Main.player[slot] = oldPlayer;
            global::Terraria.Netplay.Clients[slot] = oldClient;
            ((global::Terraria.Net.Sockets.ISocket)socket).Close();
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
        NativeTestAccess.SetupBaseObject(template);
        template.Width = bounds.Width;
        template.Height = bounds.Height;
        template.CoordinateWidth = 16;
        template.CoordinateHeights = Enumerable.Repeat(16, bounds.Height).ToArray();
        template.CoordinatePadding = 2;
        NativeTestAccess.Calculate(template);
        return template;
    }

    internal static void WithObservedSign(Action<Sign> readAndEdit)
    {
        var oldSign = Main.sign[0];
        var oldFile = Main.ActiveWorldFileData;
        var oldData = NativeTestAccess.TileData;
        bool oldIsSign = Main.tileSign[TileID.Signs];
        var bounds = new SceneBounds(4,4,2,2);
        var oldTiles = TerrariaWorldTileService.CaptureArea(Main.tile,bounds).Area;
        try
        {
            Main.ActiveWorldFileData = new global::Terraria.IO.WorldFileData { UniqueId = Guid.NewGuid() };
            NativeTestAccess.TileData = Enumerable.Repeat<TileObjectData>(null!, TileID.Count).ToList();
            NativeTestAccess.TileData[TileID.Signs] = ObjectTemplate(bounds);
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
            Main.tileSign[TileID.Signs] = oldIsSign; NativeTestAccess.TileData = oldData;
        }
    }
}
