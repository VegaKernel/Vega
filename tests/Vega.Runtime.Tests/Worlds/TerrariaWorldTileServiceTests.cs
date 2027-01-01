using NUnit.Framework;
using System.Reflection;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using TerraRuntime.Schematics;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Modules.Scenes;
using Vega.Terraria.Worlds;
using Main = global::Terraria.Main;
using Tile = global::Terraria.Tile;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture]
public sealed class TerrariaWorldTileServiceTests
{
    [Test, NonParallelizable]
    public void MaterialCatalogPublishesDetachedIndexedDefinitionsOnceAtReadiness()
    {
        var samples = ContentSamples.ItemsByType;
        bool solid = global::Terraria.Main.tileSolid[TileID.Stone];
        bool important = global::Terraria.Main.tileFrameImportant[TileID.Platforms];
        try
        {
            global::Terraria.Main.tileSolid[TileID.Stone] = true;
            global::Terraria.Main.tileFrameImportant[TileID.Platforms] = true;
            ContentSamples.ItemsByType = new()
            {
                [ItemID.StoneBlock] = new() { createTile = TileID.Stone, placeStyle = 3 },
                [ItemID.DirtBlock] = new() { createTile = TileID.Dirt },
                [ItemID.StoneWall] = new() { createWall = WallID.Stone },
                [ItemID.RedPaint] = new() { paint = 1 },
                [ItemID.CopperShortsword] = new()
            };
            var lifecycle = new global::Vega.Operations.RuntimeLifecycleTracker(System.Diagnostics.Stopwatch.GetTimestamp());
            using var service = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary, lifecycle);
            Assert.That(service.Materials.IsAvailable, Is.False);
            for (var stage = Contracts.Runtime.RuntimeLifecycleStage.Bootstrap; stage <= Contracts.Runtime.RuntimeLifecycleStage.WorldReady; stage++)
                lifecycle.Advance(stage);
            var catalog = service.Materials;
            Assert.That(catalog.ContentVersion, Is.EqualTo(global::Terraria.Main.curRelease));
            Assert.That(catalog.PaintColorCount, Is.EqualTo(global::Terraria.Main.numTileColors + 1));
            Assert.That(catalog.Items.Count, Is.EqualTo(4));
            Assert.That(catalog.Items.Single(i => i.Id == ItemID.DirtBlock).TileType, Is.Zero);
            Assert.That(catalog.Items.Single(i => i.Id == ItemID.RedPaint).Paint, Is.EqualTo(1));
            Assert.That(catalog.Items.Single(i => i.Id == ItemID.StoneWall).WallType, Is.EqualTo(WallID.Stone));
            Assert.That(catalog.Walls[WallID.Stone].Name, Is.EqualTo(nameof(WallID.Stone)));
            Assert.That(catalog.Tiles[TileID.Platforms].FrameImportant, Is.True);
            ContentSamples.ItemsByType[ItemID.StoneBlock].placeStyle++;
            global::Terraria.Main.tileSolid[TileID.Stone] = false;
            Assert.That(catalog.Items.Single(i => i.Id == ItemID.StoneBlock).Style, Is.EqualTo(3));
            Assert.That(catalog.Tiles[TileID.Stone].Solid, Is.True);
            Assert.That(service.Materials, Is.SameAs(catalog));
            lifecycle.Advance(Contracts.Runtime.RuntimeLifecycleStage.Stopping);
            Assert.That(service.Materials.IsAvailable, Is.False);
        }
        finally
        {
            ContentSamples.ItemsByType = samples;
            global::Terraria.Main.tileSolid[TileID.Stone] = solid;
            global::Terraria.Main.tileFrameImportant[TileID.Platforms] = important;
        }
    }

    [Test, NonParallelizable]
    public async Task StyledPlacementChecksEditorFootprintAndConflictsBeforeCallingTerraria()
    {
        var oldGrid = global::Terraria.Main.tile;
        var oldSize = (global::Terraria.Main.maxTilesX, global::Terraria.Main.maxTilesY, global::Terraria.Main.netMode);
        var oldData = NativeTestAccess.TileData;
        var oldPlayers = global::Terraria.Main.player;
        var oldNpcs = global::Terraria.Main.npc;
        bool oldDedicated = global::Terraria.Main.dedServ;
        bool oldImportant = global::Terraria.Main.tileFrameImportant[TileID.Platforms];
        try
        {
            const int size = 270;
            var grid = NativeTileTestGrid.Create(size, size);
            for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++) grid[x,y].ClearEverything();
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = global::Terraria.Main.maxTilesY = size;
            global::Terraria.Main.netMode = 0;
            global::Terraria.Main.dedServ = true;
            global::Terraria.Main.player = Enumerable.Repeat(new global::Terraria.Player(), oldPlayers.Length).ToArray();
            global::Terraria.Main.npc = Enumerable.Repeat(new global::Terraria.NPC(), oldNpcs.Length).ToArray();
            NativeTestAccess.TileData = Enumerable.Repeat<global::Terraria.ObjectData.TileObjectData>(null!, TileID.Count).ToList();
            global::Terraria.Main.tileFrameImportant[TileID.Platforms] = true;
            using var service = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary);
            var editor = new PlayerSnapshot(new(1), "editor", false, 100, 100, 20, 20, new(352, 352), false, 0)
                { SessionId = PlayerSessionId.New(), WorldId = WorldId.Primary };
            var bounds = new SceneBounds(21, 21, 3, 3);
            var area = (await service.CaptureAsync(WorldId.Primary, bounds))!;
            var denied = await service.PlaceStyledTileAsync(editor, area, TileID.Platforms, 0);
            Assert.That(denied.ErrorCode, Is.EqualTo("world.sections.build_denied"));
            service.ConfigureSectionEditing((actor, affected) => actor == editor && affected == bounds);
            grid[21,22].active(true);
            grid[21,22].type = TileID.Stone;
            var conflict = await service.PlaceStyledTileAsync(editor, area, TileID.Platforms, 0);
            Assert.That(conflict.Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
            var current = (await service.CaptureAsync(WorldId.Primary, bounds))!;
            Assert.That((await service.PlaceStyledTileAsync(editor, current, TileID.Containers, 0)).Status, Is.EqualTo(WorldTileMutationStatus.Invalid));
            var applied = await service.PlaceStyledTileAsync(editor, current, TileID.Platforms, 0);
            Assert.That(applied.Status, Is.EqualTo(WorldTileMutationStatus.Applied), applied.ErrorCode);
            Assert.That(grid[22,22].type, Is.EqualTo(TileID.Platforms));
            Assert.That(applied.After!.Tiles[1,1].Flags.HasFlag(SceneTileFlags.Active), Is.True);
            await CheckBatchPlacement(service, editor);
        }
        finally
        {
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.player = oldPlayers;
            global::Terraria.Main.npc = oldNpcs;
            global::Terraria.Main.dedServ = oldDedicated;
            NativeTestAccess.TileData = oldData;
            global::Terraria.Main.tileFrameImportant[TileID.Platforms] = oldImportant;
            (global::Terraria.Main.maxTilesX, global::Terraria.Main.maxTilesY, global::Terraria.Main.netMode) = oldSize;
        }
    }

    private static async Task CheckBatchPlacement(TerrariaWorldTileService service, PlayerSnapshot editor)
    {
        var bounds = new SceneBounds(6, 6, 256, 256);
        Assert.That(await service.CaptureSectionAsync(WorldId.Primary, bounds with { Width = 257 }), Is.Null);
        var before = (await service.CaptureSectionAsync(WorldId.Primary, bounds))!;
        Assert.That(before, Is.Not.Null);
        var cells = before.Image.Tiles.Tiles.ToArray();
        cells[0] = new(TileID.Stone, Flags: SceneTileFlags.Active);
        var next = before.Image with { Tiles = new(256, 256, cells) };
        WorldTilePlacement[] placements = [new(100, 100, TileID.Platforms), new(101, 100, TileID.Platforms)];
        Assert.Throws<ArgumentNullException>(() => { _ = service.ReplaceSectionAsync(null!, before, next); });
        Assert.That((await service.ReplaceSectionAsync(editor, before, next, placements: placements)).ErrorCode,
            Is.EqualTo("world.sections.build_denied"));
        service.ConfigureSectionEditing((actor, affected) => actor == editor && affected == bounds);
        Assert.That((await service.ReplaceSectionAsync(editor, before, next, new(true), placements)).Status,
            Is.EqualTo(WorldTileMutationStatus.Cancelled));
        foreach (var invalid in new WorldTilePlacement[][]
                 { [placements[0], placements[0]], [new(0, 1, TileID.Platforms)], [new(1, 1, TileID.Containers)],
                     new WorldTilePlacement[WorldTileOperationLimits.MaximumStyledPlacements + 1] })
            Assert.That((await service.ReplaceSectionAsync(editor, before, next, placements: invalid)).Status,
                Is.EqualTo(WorldTileMutationStatus.Invalid));

        // Installation of the invalid object fails AFTER both native placements and the ordinary tile write.
        var bad = next with { Objects = [new(new(35, 35, 2, 2), "invalid")] };
        var failed = await service.ReplaceSectionAsync(editor, before, bad, placements: placements);
        Assert.That(failed.Status, Is.EqualTo(WorldTileMutationStatus.Failed));
        Assert.That((await service.CaptureSectionAsync(WorldId.Primary, bounds))!.Revision, Is.EqualTo(before.Revision));
        var result = await service.ReplaceSectionAsync(editor, before, next, placements: placements);
        Assert.That(result.Status, Is.EqualTo(WorldTileMutationStatus.Applied), result.ErrorCode);
        var after = result.After!;
        Assert.That(after.Image.Tiles[0, 0], Is.EqualTo(cells[0]));
        foreach (var p in placements)
            Assert.That(after.Image.Tiles[p.X, p.Y].TileType, Is.EqualTo(TileID.Platforms));
        Assert.That((await service.ReplaceSectionAsServerAsync(before, next)).Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
        var undone = await service.ReplaceSectionAsync(editor, after, before.Image);
        Assert.That(undone.After!.Image.Tiles.Tiles, Is.EqualTo(before.Image.Tiles.Tiles));
        service.ConfigureSectionEditing((_, _) => false);
        var redo = await service.ReplaceSectionAsServerAsync(undone.After, next, placements: placements);
        Assert.That(redo.Status, Is.EqualTo(WorldTileMutationStatus.Applied), redo.ErrorCode);
        Assert.That(redo.After!.Image.Tiles.Tiles, Is.EqualTo(after.Image.Tiles.Tiles));
    }

    [Test]
    public void SectionPacketsSkipUntouchedChunksAndKeepObjectOnlyUpdatesAcrossNetworkBoundaries()
    {
        var bounds = new SceneBounds(6, 6, 256, 256);
        var before = new WorldSectionImage(SceneTileArea.Fill(256, 256, SceneTile.Air), []);
        var cells = before.Tiles.Tiles.ToArray();
        var stone = new SceneTile(TileID.Stone, Flags: SceneTileFlags.Active);
        cells[0] = cells[^1] = stone;
        var after = new WorldSectionImage(new(256, 256, cells), []);
        var sparse = TerrariaWorldTileService.SectionPackets(bounds, before, after);
        Assert.That(sparse, Has.Count.EqualTo(2));
        Assert.That(sparse[0].Contains(6, 6) && sparse[1].Contains(261, 261), Is.True);
        Assert.That(TerrariaWorldTileService.SectionPackets(bounds, before, before), Is.Empty);
        var full = TerrariaWorldTileService.SectionPackets(bounds, null, null);
        var filled = new WorldSectionImage(SceneTileArea.Fill(256, 256, stone), []);
        var dense = TerrariaWorldTileService.SectionPackets(bounds, before, filled);
        Assert.That(dense.Count, Is.LessThan(full.Count));
        Assert.That(dense.Sum(part => part.Width * part.Height), Is.EqualTo(65536));
        Assert.That(dense.All(part => part.Width <= 32 && part.Height <= 32 &&
            part.X / global::Terraria.Main.sectionWidth == (part.Right - 1) / global::Terraria.Main.sectionWidth &&
            part.Y / global::Terraria.Main.sectionHeight == (part.Bottom - 1) / global::Terraria.Main.sectionHeight), Is.True);
        Assert.That(full.Sum(part => part.Width * part.Height), Is.EqualTo(65536));
        Assert.That(full.All(part => part.Width <= 16 && part.Height <= 16 &&
            part.X / global::Terraria.Main.sectionWidth == (part.Right - 1) / global::Terraria.Main.sectionWidth &&
            part.Y / global::Terraria.Main.sectionHeight == (part.Bottom - 1) / global::Terraria.Main.sectionHeight), Is.True);
        var objects = before with { Objects = [new(new(0, 0, 2, 2), "registration")] };
        Assert.That(TerrariaWorldTileService.SectionPackets(bounds, before, objects), Is.EqualTo(full));
        Assert.That(TerrariaWorldTileService.SectionPackets(bounds, objects, before), Is.EqualTo(full));
    }

    [TestCase("arena", false, false)]
    [TestCase("primary", true, false)]
    [TestCase("arena", true, false)]
    [TestCase("primary", true, true)]
    [NonParallelizable]
    public async Task PlacementRestoresNativeObjectRegistrationsAndRoundTripsTypedEntities(string worldName, bool online, bool syncFailure)
    {
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY, oldMode = global::Terraria.Main.netMode;
        bool oldMenu = global::Terraria.Main.gameMenu, oldDedicated = global::Terraria.Main.dedServ;
        var oldChest = global::Terraria.Main.chest;
        var oldChestCoords = global::Terraria.Chest._chestsByCoords;
        var oldSigns = global::Terraria.Main.sign;
        var oldNpc = global::Terraria.Main.npc[0];
        var oldNpc1 = global::Terraria.Main.npc[1];
        var oldNpc2 = global::Terraria.Main.npc[2];
        const int loadedSlot = 227, unloadedSlot = 228;
        var oldClients = global::Terraria.Netplay.Clients;
        var oldLoadedPlayer = global::Terraria.Main.player[loadedSlot];
        var oldUnloadedPlayer = global::Terraria.Main.player[unloadedSlot];
        var loadedSocket = new global::Terraria.Net.Sockets.TcpSocket();
        var unloadedSocket = new global::Terraria.Net.Sockets.TcpSocket();
        var packets = new List<(int Type, int Recipient)>();
        var actorSync = new List<(int Type, int Slot)>();
        bool throwOnItemSync = false;
        void Observe(object? sender, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event != global::TerrariaRuntime.HookEvent.Before) return;
            if (args.MsgType is MessageID.TileSection or MessageID.SyncNPC or MessageID.SyncItem)
                packets.Add((args.MsgType, args.RemoteClient));
            if (args.MsgType is MessageID.SyncNPC or MessageID.SyncItem)
                actorSync.Add((args.MsgType, args.Number));
            args.Result = global::TerrariaRuntime.HookResult.Cancel;
            if (throwOnItemSync && args.MsgType == MessageID.SyncItem)
                throw new InvalidOperationException("test sync failure");
        }
        var oldItems = global::Terraria.Main.item;
        var oldItemCooldowns = global::Terraria.Main.timeItemSlotCannotBeReusedFor;
        var oldPylons = global::Terraria.Main.PylonSystem;
        var oldRandom = global::Terraria.Main.rand;
        bool oldSignType = global::Terraria.Main.tileSign[TileID.Signs];
        bool oldContainerType = global::Terraria.Main.tileContainer[TileID.Containers];
        int oldWorldVersion = NativeTestAccess.WorldVersion;
        var oldManager = TileEntity.manager;
        var oldById = TileEntity.ByID;
        var oldByPosition = TileEntity.ByPosition;
        var oldUpdates = TileEntity.UpdateEntities;
        int oldNextId = TileEntity.TileEntitiesNextID;
        var updateStart = typeof(TileEntity).GetField("_UpdateStart", BindingFlags.Static | BindingFlags.NonPublic)!;
        var updateEnd = typeof(TileEntity).GetField("_UpdateEnd", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? oldStart = updateStart.GetValue(null), oldEnd = updateEnd.GetValue(null);
        byte oldDummy = TETrainingDummy.EntityTypeID, oldFrame = TEItemFrame.EntityTypeID, oldDoll = TEDisplayDoll.EntityTypeID,
            oldWeapon = TEWeaponsRack.EntityTypeID, oldHat = TEHatRack.EntityTypeID, oldPlatter = TEFoodPlatter.EntityTypeID,
            oldSensor = TELogicSensor.EntityTypeID, oldPylon = TETeleportationPylon.EntityTypeID;
        try
        {
            global::Terraria.Main.gameMenu = false;
            global::Terraria.Main.netMode = online ? 2 : 0;
            global::Terraria.Main.dedServ = true;
            global::Terraria.Main.maxTilesX = 32;
            global::Terraria.Main.maxTilesY = 24;
            NativeTileTestGrid.Set(CreateGrid(32, 24));
            global::Terraria.Main.chest = new global::Terraria.Chest[oldChest.Length];
            global::Terraria.Chest._chestsByCoords = [];
            global::Terraria.Main.sign = new global::Terraria.Sign[oldSigns.Length];
            global::Terraria.Main.tileSign[TileID.Signs] = true;
            global::Terraria.Main.tileContainer[TileID.Containers] = true;
            var displacedNpc = global::Terraria.Main.npc[0] = NativeTestAccess.WithGeneration(new global::Terraria.NPC
            { active = true, type = NPCID.Zombie, width = 18, height = 40, life = 61, position = new(80, 80) }, (byte)(4));
            var outsideNpc = global::Terraria.Main.npc[1] = NativeTestAccess.WithGeneration(new global::Terraria.NPC
            { active = true, type = NPCID.Zombie, width = 18, height = 40, position = new(440, 80) }, (byte)(3));
            var spareDisplacedNpc = global::Terraria.Main.npc[2] = NativeTestAccess.WithGeneration(new global::Terraria.NPC
            { active = true, type = NPCID.Zombie, width = 18, height = 40, position = new(100, 80) }, (byte)(3));
            if (online)
            {
                // Native NetManager.Broadcast iterates the full real server
                // client table. Use inactive native clients for unused slots,
                // not an artificial cancellation hook or null entries.
                global::Terraria.Netplay.Clients = Enumerable.Range(0, oldClients.Length)
                    .Select(i => new global::Terraria.RemoteClient { Id = i }).ToArray();
                var loaded = new global::Terraria.RemoteClient { Id = loadedSlot, TileSections = new bool[1, 1] };
                var unloaded = new global::Terraria.RemoteClient { Id = unloadedSlot, TileSections = new bool[1, 1] };
                global::Terraria.Netplay.Clients[loadedSlot] = loaded;
                global::Terraria.Netplay.Clients[unloadedSlot] = unloaded;
                loaded.Activate(loadedSocket);
                unloaded.Activate(unloadedSocket);
                loaded.TileSections[0, 0] = true;
                global::Terraria.Main.player[loadedSlot] = new global::Terraria.Player { active = true, whoAmI = loadedSlot, chest = -1, sign = -1 };
                global::Terraria.Main.player[unloadedSlot] = new global::Terraria.Player { active = true, whoAmI = unloadedSlot, chest = -1, sign = -1 };
                global::TerrariaRuntime.Hooks.NetMessage.SendData += Observe;
            }
            global::Terraria.Main.item = Enumerable.Range(0, oldItems.Length).Select(i => new global::Terraria.WorldItem { whoAmI = i }).ToArray();
            global::Terraria.Main.timeItemSlotCannotBeReusedFor = new int[oldItemCooldowns.Length];
            global::Terraria.WorldItem ItemAt(int slot, float x)
            {
                var value = new global::Terraria.Item(); value.SetDefaults(ItemID.Torch); value.stack = 9;
                return global::Terraria.Main.item[slot] = new global::Terraria.WorldItem(value)
                { whoAmI = slot, position = new(x, 80) };
            }
            var displacedItem = ItemAt(0, 80);
            var protectedItem = ItemAt(1, 100);
            var outsideItem = ItemAt(2, 440);
            global::Terraria.Main.timeItemSlotCannotBeReusedFor[1] = 5;
            global::Terraria.Main.PylonSystem = new TeleportPylonsSystem();
            global::Terraria.Main.rand = new global::Terraria.Utilities.UnifiedRandom(123);
            var initialItems = global::Terraria.Main.item.ToArray();
            TileEntity.manager = new TileEntitiesManager();
            TileEntity.ByID = [];
            TileEntity.ByPosition = [];
            TileEntity.UpdateEntities = [];
            TileEntity.TileEntitiesNextID = 0;
            TileEntity.manager.Register(new TETrainingDummy());
            TileEntity.manager.Register(new TEItemFrame());
            TileEntity.manager.Register(new TEDisplayDoll());
            TileEntity.manager.Register(new TEWeaponsRack());
            TileEntity.manager.Register(new TEHatRack());
            TileEntity.manager.Register(new TEFoodPlatter());
            TileEntity.manager.Register(new TELogicSensor());
            TileEntity.manager.Register(new TETeleportationPylon());

            var bounds = new SceneBounds(4, 4, 20, 12);
            var source = new SceneTile[bounds.Width * bounds.Height];
            void AddObject(int x, int y, int width, int height, ushort type)
            {
                for (int dy = 0; dy < height; dy++)
                for (int dx = 0; dx < width; dx++)
                    source[(y + dy) * bounds.Width + x + dx] = new SceneTile(type, FrameX: (short)(dx * 18), FrameY: (short)(dy * 18), Flags: SceneTileFlags.Active);
            }
            AddObject(0, 0, 2, 2, TileID.Containers);
            AddObject(3, 0, 2, 2, TileID.Signs);
            AddObject(6, 0, 2, 2, TileID.ItemFrame);
            AddObject(9, 0, 3, 3, TileID.WeaponsRack2);
            AddObject(13, 0, 3, 4, TileID.HatRack);
            AddObject(17, 0, 1, 1, TileID.FoodPlatter);
            AddObject(0, 5, 2, 3, TileID.TargetDummy);
            AddObject(3, 5, 2, 3, TileID.DisplayDoll);
            AddObject(8, 5, 3, 4, TileID.TeleportationPylon);
            source[5 * bounds.Width + 12] = new SceneTile(TileID.LogicSensor, FrameX: 18, FrameY: 18, Flags: SceneTileFlags.Active);
            var area = new SceneTileArea(bounds.Width, bounds.Height, source);
            var items = new SchematicItemStack[80];
            items[0] = new(ItemID.Torch, 4);
            var sword = new SchematicItemStack(ItemID.CopperShortsword, 1, PrefixID.Large);
            items[^1] = sword;
            SchematicDocument Document(bool omitFrame = false, bool duplicatePylon = false, bool badSensor = false) => new()
            {
                ContentVersion = 279, Width = bounds.Width, Height = bounds.Height,
                Tiles = source.Select(TerrariaSchematicCapture.ToSchematicTile).ToArray(),
                Chests = [new(0, 0, "Loot", items) { Capacity = 80 }], Signs = [new(3, 0, "Arena sign")],
                TileEntities = new SchematicTileEntity[]
                {
                    new SchematicItemFrameTileEntity(6, 0, sword), new SchematicWeaponsRackTileEntity(9, 0, sword),
                    new SchematicHatRackTileEntity(13, 0, [new(ItemID.CopperHelmet, 1)], []),
                    new SchematicFoodPlatterTileEntity(17, 0, new(ItemID.Apple, 1)),
                    new SchematicTrainingDummyTileEntity(0, 5),
                    new SchematicDisplayDollTileEntity(3, 5, [new(ItemID.CopperHelmet, 1)], []),
                    new SchematicTeleportationPylonTileEntity(8, 5), new SchematicLogicSensorTileEntity(12, 5, 2, !badSensor)
                }.Where(entity => !omitFrame || entity is not SchematicItemFrameTileEntity)
                    .Concat(duplicatePylon ? [new SchematicTeleportationPylonTileEntity(8, 5)] : []).ToArray(),
                Npcs = [new(22, 160, 120, -1, 1, "Guide", false, 8, 8, 75)], WorldItems = [new(new(ItemID.Torch, 3), 240, 128)]
            };
            bool failNpc = true;
            var worldId = new WorldId(worldName);
            var dispatcher = new InlineGameThread();
            var placement = new TerrariaSchematicPlacement(dispatcher, worldId)
            {
                SpawnNpc = (_, _, type) =>
                {
                    if (failNpc) return global::Terraria.Main.maxNPCs;
                    global::Terraria.Main.npc[0] = NativeTestAccess.WithGeneration(new global::Terraria.NPC
                    { active = true, type = type, lifeMax = 100, life = 100, width = 18, height = 40 }, (byte)(5));
                    return 0;
                }
            };
            global::Terraria.Main.tile[bounds.X, bounds.Y].bTileHeader2 = 0xA6;
            var originalNative = PackedTile.From(global::Terraria.Main.tile[bounds.X, bounds.Y]);
            var original = TerrariaWorldTileService.CaptureArea(global::Terraria.Main.tile, bounds).Area;
            using var worldTiles = new TerrariaWorldTileService(dispatcher, worldId);
            var editor = new PlayerSnapshot(new(loadedSlot), "editor", false, 100, 100, 20, 20, default, false, 0)
            { WorldId = worldId, SessionId = PlayerSessionId.New() };
            bool authorized = false;
            worldTiles.ConfigureSectionEditing((candidate, area) => authorized && candidate == editor && area == bounds);
            var schematics = new SchematicSnapshotService(worldId, new TerrariaSchematicCapture(dispatcher), dispatcher,
                placement.Place, authorizePlacement: worldTiles.CanEditSection);
            var legacy = new SchematicDocument
            {
                ContentVersion = Main.curRelease, Width = 2, Height = 2,
                Tiles = new[] { source[0], source[1], source[bounds.Width], source[bounds.Width + 1] }
                    .Select(TerrariaSchematicCapture.ToSchematicTile).ToArray(),
                Chests = [new(0, 0, "Legacy", [new(ItemID.Torch, 4, PrefixID.Legendary), sword])]
            };
            var projected = TerrariaSchematicCapture.CreateSection(legacy,
                SchematicSceneProjection.CreateMaterialization(legacy, 0, 0).Tiles);
            Assert.That(projected.OmittedItemPrefixes, Is.EqualTo(1));
            Assert.That(legacy.Chests[0].Items[0].Prefix, Is.EqualTo(PrefixID.Legendary));
            legacy.Chests[0].Items[0] = new(ItemID.Torch, 4);
            var canonical = TerrariaSchematicCapture.CreateSection(legacy,
                SchematicSceneProjection.CreateMaterialization(legacy, 0, 0).Tiles);
            Assert.That(projected.Objects.Single().Registration, Is.EqualTo(canonical.Objects.Single().Registration));
            byte[] encoded = SchematicBinary.Serialize(Document());
            if (online)
            {
                Assert.That((await schematics.PlaceAsync(worldId, editor, encoded, bounds.X, bounds.Y)).Status,
                    Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
                authorized = true;
                Assert.That((await schematics.PlaceAsync(worldId, editor with { SessionId = PlayerSessionId.New() }, encoded, bounds.X, bounds.Y)).Status,
                    Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
                Assert.That(PackedTile.From(global::Terraria.Main.tile[bounds.X, bounds.Y]), Is.EqualTo(originalNative));
                Assert.That(packets, Is.Empty);
            }
            async Task<WorldSchematicPlacementResult> Paste() => online
                ? await schematics.PlaceAsync(worldId, editor, encoded, bounds.X, bounds.Y)
                : placement.Place(Document(), area, bounds);
            Assert.That(placement.Place(Document(omitFrame: true), area, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
            Assert.That(placement.Place(Document(duplicatePylon: true), area, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
            Assert.That(placement.Place(Document(badSensor: true), area, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
            Assert.That(TerrariaWorldTileService.CaptureArea(global::Terraria.Main.tile, bounds).Area.Tiles, Is.EqualTo(original.Tiles));
            var failure = await Paste();
            Assert.That(failure.Status, Is.EqualTo(WorldSchematicPlacementStatus.Failed), failure.Error);
            Assert.That(failure.Error, Does.Contain("NPC allocation"));
            Assert.That(global::Terraria.Chest.FindChest(bounds.X, bounds.Y), Is.EqualTo(-1));
            Assert.That(global::Terraria.Main.sign.All(sign => sign is null), Is.True);
            Assert.That(TileEntity.ByPosition, Is.Empty);
            Assert.That(TileEntity.ByID, Is.Empty);
            Assert.That(TileEntity.UpdateEntities, Is.Empty);
            Assert.That(global::Terraria.Main.PylonSystem.HasPylonOfType(TeleportPylonType.SurfacePurity), Is.False);
            Assert.That(global::Terraria.Main.item, Is.EqualTo(initialItems));
            Assert.That(global::Terraria.Main.timeItemSlotCannotBeReusedFor[1], Is.EqualTo(5));
            Assert.That(displacedItem.active && protectedItem.active && outsideItem.active, Is.True);
            Assert.That(displacedNpc.active && spareDisplacedNpc.active && outsideNpc.active, Is.True);
            Assert.That(global::Terraria.Main.npc[0], Is.SameAs(displacedNpc));
            Assert.That(displacedNpc.life, Is.EqualTo(61));
            Assert.That(TerrariaWorldTileService.CaptureArea(global::Terraria.Main.tile, bounds).Area.Tiles, Is.EqualTo(original.Tiles));
            Assert.That(PackedTile.From(global::Terraria.Main.tile[bounds.X, bounds.Y]), Is.EqualTo(originalNative));
            Assert.That(packets, Is.Empty, "A failed placement must not publish ordinary tile, NPC or item updates.");

            failNpc = false;
            throwOnItemSync = syncFailure;
            var placed = await Paste();
            Assert.That(placed.Status, Is.EqualTo(WorldSchematicPlacementStatus.Applied), placed.Error);
            Assert.That(placed.NpcsPlaced, Is.EqualTo(1));
            Assert.That(placed.NpcsRemoved, Is.EqualTo(2));
            Assert.That(placed.WorldItemsRemoved, Is.EqualTo(2));
            Assert.That(displacedNpc.active || spareDisplacedNpc.active, Is.False);
            Assert.That(global::Terraria.Main.item[0], Is.Not.SameAs(displacedItem));
            Assert.That(global::Terraria.Main.item[1], Is.Not.SameAs(protectedItem));
            Assert.That(global::Terraria.Main.npc[1], Is.SameAs(outsideNpc));
            Assert.That(global::Terraria.Main.item[2], Is.SameAs(outsideItem));
            Assert.That(outsideNpc.active && outsideItem.active, Is.True);
            Assert.That(global::Terraria.Main.item[1].active, Is.False);
            Assert.That(global::Terraria.Main.timeItemSlotCannotBeReusedFor[1], Is.EqualTo(5));
            if (syncFailure) Assert.That(placed.Error, Does.Contain("synchronization failed"));
            else Assert.That(placed.Error, Is.Null);
            if (online)
            {
                Assert.That(packets, Does.Contain(((int)MessageID.TileSection, loadedSlot)));
                Assert.That(packets, Does.Not.Contain(((int)MessageID.TileSection, unloadedSlot)));
                Assert.That(packets, Does.Contain(((int)MessageID.SyncNPC, -1)));
                Assert.That(packets, Does.Contain(((int)MessageID.SyncItem, -1)));
                if (!syncFailure)
                {
                    Assert.That(actorSync, Does.Contain(((int)MessageID.SyncNPC, 2)));
                    Assert.That(actorSync, Does.Contain(((int)MessageID.SyncItem, 1)));
                }
            }
            else Assert.That(packets, Is.Empty);
            Assert.That(global::Terraria.Chest.FindChest(bounds.X, bounds.Y), Is.GreaterThanOrEqualTo(0));
            Assert.That(global::Terraria.Sign.ReadSign(bounds.X + 3, bounds.Y, false), Is.GreaterThanOrEqualTo(0));
            Assert.That(TileEntity.ByID.Count, Is.EqualTo(8));
            Assert.That(global::Terraria.Main.PylonSystem.HasPylonOfType(TeleportPylonType.SurfacePurity), Is.True);
            var capture = new TerrariaSchematicCapture(new InlineGameThread());
            // Neither half of the item frame is independently portable.
            foreach (int column in new[] { 6, 7 })
                Assert.Throws<SchematicFormatException>(() => capture.Capture(new(bounds.X + column, bounds.Y, 1, 2)));
            var captured = capture.Capture(new SchematicBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            captured = SchematicBinary.Deserialize(SchematicBinary.Serialize(captured));
            Assert.That(captured.Chests.Single().Name, Is.EqualTo("Loot"));
            Assert.That(captured.Chests.Single().Capacity, Is.EqualTo(80));
            Assert.That(captured.Chests.Single().Items, Is.EqualTo(items));
            Assert.That(captured.Signs.Single().Text, Is.EqualTo("Arena sign"));
            Assert.That(captured.TileEntities.OfType<SchematicItemFrameTileEntity>().Single().Item, Is.EqualTo(sword));
            Assert.That(captured.TileEntities.OfType<SchematicWeaponsRackTileEntity>().Single().Item, Is.EqualTo(sword));
            Assert.That(captured.TileEntities.OfType<SchematicHatRackTileEntity>().Single().Items[0].ItemType, Is.EqualTo(ItemID.CopperHelmet));
            Assert.That(captured.TileEntities.OfType<SchematicFoodPlatterTileEntity>().Single().Item.ItemType, Is.EqualTo(ItemID.Apple));
            Assert.That(captured.TileEntities.OfType<SchematicDisplayDollTileEntity>().Single().Items[0].ItemType, Is.EqualTo(ItemID.CopperHelmet));
            Assert.That(captured.TileEntities.OfType<SchematicTrainingDummyTileEntity>().Count(), Is.EqualTo(1));
            Assert.That(captured.TileEntities.OfType<SchematicTeleportationPylonTileEntity>().Single(), Is.EqualTo(new SchematicTeleportationPylonTileEntity(8, 5)));
            Assert.That(captured.TileEntities.OfType<SchematicLogicSensorTileEntity>().Single(), Is.EqualTo(new SchematicLogicSensorTileEntity(12, 5, 2, true)));
            Assert.That(captured.WorldItems.Single(), Is.EqualTo(new SchematicWorldItem(new(ItemID.Torch, 3), 240, 128)));
            Assert.That(captured.Npcs.Single(), Is.EqualTo(Document().Npcs.Single()));
            Assert.That(placement.Place(Document(), area, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
            int expandedChest = global::Terraria.Chest.FindChest(bounds.X, bounds.Y);
            var native = global::Terraria.Main.chest[expandedChest];
            native.Resize(SchematicLimits.MaxChestItems);
            native.item[^1].SetDefaults(ItemID.Torch);
            native.item[^1].stack = 17;
            var max = new TerrariaSchematicCapture(new InlineGameThread()).Capture(new SchematicBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            max = SchematicBinary.Deserialize(SchematicBinary.Serialize(max));
            Assert.That(max.Chests.Single().Capacity, Is.EqualTo(SchematicLimits.MaxChestItems));
            Assert.That(max.Chests.Single().Items[^1], Is.EqualTo(new SchematicItemStack(ItemID.Torch, 17)));
            // The actual native .wld chest writer/reader runs the same section used by
            // automatic sandbox template save/reload. Preserve the last expanded slot.
            using var chestSection = new MemoryStream();
            using var chestWriter = new BinaryWriter(chestSection, System.Text.Encoding.UTF8, leaveOpen: true);
            global::Terraria.IO.WorldFile.SaveChests(chestWriter);
            chestWriter.Flush();
            global::Terraria.Chest.RemoveChest(expandedChest);
            NativeTestAccess.WorldVersion = 326; // native per-chest capacity since 294
            chestSection.Position = 0;
            using var chestReader = new BinaryReader(chestSection, System.Text.Encoding.UTF8, leaveOpen: true);
            global::Terraria.IO.WorldFile.LoadChests(chestReader);
            Assert.That(chestSection.Position, Is.EqualTo(chestSection.Length));
            expandedChest = global::Terraria.Chest.FindChest(bounds.X, bounds.Y);
            Assert.That(expandedChest, Is.GreaterThanOrEqualTo(0));
            var reloaded = new TerrariaSchematicCapture(new InlineGameThread()).Capture(new SchematicBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            Assert.That(reloaded.Chests.Single().Capacity, Is.EqualTo(SchematicLimits.MaxChestItems));
            Assert.That(reloaded.Chests.Single().Items, Is.EqualTo(max.Chests.Single().Items));
            Assert.That(reloaded.Chests.Single().Name, Is.EqualTo("Loot"));
            global::Terraria.Main.chest[expandedChest].Resize(SchematicLimits.MaxChestItems + 1);
            Assert.That(() => new TerrariaSchematicCapture(new InlineGameThread()).Capture(new SchematicBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height)),
                Throws.TypeOf<SchematicFormatException>().With.Message.Contains("capacity"));
        }
        finally
        {
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Observe;
            global::Terraria.Netplay.Clients = oldClients;
            global::Terraria.Main.player[loadedSlot] = oldLoadedPlayer;
            global::Terraria.Main.player[unloadedSlot] = oldUnloadedPlayer;
            ((global::Terraria.Net.Sockets.ISocket)loadedSocket).Close();
            ((global::Terraria.Net.Sockets.ISocket)unloadedSocket).Close();
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth;
            global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.netMode = oldMode;
            global::Terraria.Main.gameMenu = oldMenu;
            global::Terraria.Main.dedServ = oldDedicated;
            global::Terraria.Main.chest = oldChest;
            global::Terraria.Chest._chestsByCoords = oldChestCoords;
            global::Terraria.Main.sign = oldSigns;
            global::Terraria.Main.npc[0] = oldNpc;
            global::Terraria.Main.npc[1] = oldNpc1;
            global::Terraria.Main.npc[2] = oldNpc2;
            global::Terraria.Main.item = oldItems;
            global::Terraria.Main.timeItemSlotCannotBeReusedFor = oldItemCooldowns;
            global::Terraria.Main.PylonSystem = oldPylons;
            global::Terraria.Main.rand = oldRandom;
            global::Terraria.Main.tileSign[TileID.Signs] = oldSignType;
            global::Terraria.Main.tileContainer[TileID.Containers] = oldContainerType;
            NativeTestAccess.WorldVersion = oldWorldVersion;
            TileEntity.manager = oldManager;
            TileEntity.ByID = oldById;
            TileEntity.ByPosition = oldByPosition;
            TileEntity.UpdateEntities = oldUpdates;
            TileEntity.TileEntitiesNextID = oldNextId;
            updateStart.SetValue(null, oldStart);
            updateEnd.SetValue(null, oldEnd);
            TETrainingDummy.EntityTypeID = oldDummy;
            TEItemFrame.EntityTypeID = oldFrame;
            TEDisplayDoll.EntityTypeID = oldDoll;
            TEWeaponsRack.EntityTypeID = oldWeapon;
            TEHatRack.EntityTypeID = oldHat;
            TEFoodPlatter.EntityTypeID = oldPlatter;
            TELogicSensor.EntityTypeID = oldSensor;
            TETeleportationPylon.EntityTypeID = oldPylon;
        }
    }

    [Test]
    [NonParallelizable]
    public void SandboxPlacementRestoresNpcFieldsAndRollsBackOwnedTilesOnAllocationFailure()
    {
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        bool oldMenu = global::Terraria.Main.gameMenu;
        var previousNpc0 = global::Terraria.Main.npc[0];
        var previousNpc1 = global::Terraria.Main.npc[1];
        try
        {
            global::Terraria.Main.gameMenu = false;
            global::Terraria.Main.maxTilesX = global::Terraria.Main.maxTilesY = 8;
            var grid = CreateGrid(8, 8);
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.npc[0] = new global::Terraria.NPC();
            global::Terraria.Main.npc[1] = new global::Terraria.NPC();
            var bounds = new SceneBounds(2, 2, 2, 2);
            var original = TerrariaWorldTileService.CaptureArea(grid, bounds).Area;
            var replacement = SceneTileArea.Fill(2, 2, new SceneTile(1, Flags: SceneTileFlags.Active));
            var npc = new SchematicNpc(22, 8, 12, -1, 1, "Guide", false, 1, 1, 75);
            SchematicDocument Document(params SchematicNpc[] npcs) => new() { ContentVersion = 279, Width = 2, Height = 2, Tiles = new SchematicTile[4], Npcs = npcs };
            int Spawn(int x, int y, int type)
            {
                global::Terraria.Main.npc[0] = NativeTestAccess.WithGeneration(new global::Terraria.NPC { active = true, type = type, lifeMax = 100 }, (byte)(5));
                return 0;
            }
            var primary = new TerrariaSchematicPlacement(new InlineGameThread(), WorldId.Primary) { SpawnNpc = Spawn };
            global::Terraria.Main.gameMenu = true;
            Assert.That(primary.Place(Document(npc), replacement, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Unavailable));
            global::Terraria.Main.gameMenu = false;
            int attempts = 0;
            var failure = new TerrariaSchematicPlacement(new InlineGameThread(), new WorldId("arena"))
            { SpawnNpc = (x, y, type) => attempts++ == 0 ? Spawn(x, y, type) : global::Terraria.Main.maxNPCs };
            Assert.That(failure.Place(Document(npc, npc), replacement, bounds).Status, Is.EqualTo(WorldSchematicPlacementStatus.Failed));
            Assert.That(global::Terraria.Main.npc[0].active, Is.False);
            Assert.That(TerrariaWorldTileService.CaptureArea(grid, bounds).Area.Tiles, Is.EqualTo(original.Tiles));
            var target = new TerrariaSchematicPlacement(new InlineGameThread(), new WorldId("arena")) { SpawnNpc = Spawn };
            Assert.That(target.Place(Document(npc), SceneTileArea.Fill(2, 2, new SceneTile(21, Flags: SceneTileFlags.Active)), bounds).Status,
                Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
            Assert.That(target.Place(Document(npc), replacement, bounds), Is.EqualTo(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Applied, 1)));
            var placed = global::Terraria.Main.npc[0];
            Assert.That(placed.position.X, Is.EqualTo(40));
            Assert.That(placed.position.Y, Is.EqualTo(44));
            Assert.That(placed.GivenName, Is.EqualTo("Guide"));
            Assert.That(placed.homeTileX, Is.EqualTo(3));
            Assert.That(placed.homeTileY, Is.EqualTo(3));
            Assert.That(placed.direction, Is.EqualTo(-1));
            Assert.That(placed.life, Is.EqualTo(75));
            Assert.That(TerrariaWorldTileService.CaptureArea(grid, bounds).Area.Tiles, Is.EqualTo(replacement.Tiles));
        }
        finally
        {
            global::Terraria.Main.npc[0] = previousNpc0;
            global::Terraria.Main.npc[1] = previousNpc1;
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth;
            global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.gameMenu = oldMenu;
        }
    }

    [Test, NonParallelizable]
    public void LegacySignRepairPreservesTextAndRefusesConflictingRecords()
    {
        var grid = Main.tile;
        var signs = Main.sign;
        var size = (Main.maxTilesX, Main.maxTilesY);
        try
        {
            Main.maxTilesX = Main.maxTilesY = 8;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(8, 8));
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
            {
                var tile = Main.tile[x + 3, y + 4];
                tile.active(true);
                tile.type = y == 0 ? TileID.AnnouncementBox : TileID.Signs;
                tile.frameX = (short)(144 + 18 * x);
                tile.frameY = (short)(18 * y);
            }
            Main.sign = [new() { x = 3, y = 4, text = "other" }, new() { x = 3, y = 5, text = "rules" },
                new() { x = 4, y = 5, text = "" }];
            Assert.That(TerrariaWorldTileService.RestoreLegacySignsOnLoad(), Is.Zero);
            Assert.That(Main.sign[0].text, Is.EqualTo("other"));
            Main.sign[0].text = "";
            Assert.That(TerrariaWorldTileService.RestoreLegacySignsOnLoad(), Is.EqualTo(1));
            var sign = Main.sign.Single(s => s is not null);
            Assert.That((sign.x, sign.y, sign.text), Is.EqualTo((3, 4, "rules")));
            Assert.That(TerrariaWorldTileService.RestoreLegacySignsOnLoad(), Is.Zero);
        }
        finally
        {
            NativeTileTestGrid.Set(grid);
            Main.sign = signs;
            (Main.maxTilesX, Main.maxTilesY) = size;
        }
    }

    [Test, NonParallelizable]
    public void AnnouncementBoxCanHaveAnIntactLowerSignRow()
    {
        bool old = Main.tileSign[TileID.AnnouncementBox];
        try
        {
            Main.tileSign[TileID.AnnouncementBox] = true;
            SchematicTile Part(ushort type, short x, short y) => new(type, 0, x, y, SchematicTileFlags.Active, 0, 0, 0, 0, 0);
            var doc = new SchematicDocument
            {
                ContentVersion = Main.curRelease, Width = 2, Height = 2,
                Tiles = [Part(TileID.AnnouncementBox, 144, 0), Part(TileID.AnnouncementBox, 162, 0),
                    Part(TileID.Signs, 144, 18), Part(TileID.Signs, 162, 18)],
                Signs = [new(0, 0, "rules")]
            };
            WorldSectionImage Read() => TerrariaSchematicCapture.CreateSection(doc, SchematicSceneProjection.CreateMaterialization(doc, 0, 0).Tiles);
            TerrariaSchematicCapture.ValidateObjects(doc);
            var image = Read();
            Assert.That(image.Objects, Has.Count.EqualTo(1));
            Assert.That(image.Tiles[1, 1].TileType, Is.EqualTo(TileID.Signs));
            doc.Tiles[3] = Part(TileID.AnnouncementBox, 162, 18);
            Assert.Throws<SchematicFormatException>(() => TerrariaSchematicCapture.ValidateObjects(doc));
            Assert.Throws<SchematicFormatException>(() => Read());
        }
        finally { Main.tileSign[TileID.AnnouncementBox] = old; }
    }

    [TestCase(TileID.ArrowSign)]
    [TestCase(TileID.PaintedArrowSign)]
    [NonParallelizable]
    public void RotatedArrowsKeepTheirDirectionWithoutARegisteredTextSign(ushort type)
    {
        SchematicTile Arrow(short x, short y) => new(type, 0, x, y, SchematicTileFlags.Active, 0, 0, 0, 0, 0);
        var doc = new SchematicDocument
        {
            ContentVersion = Main.curRelease, Width = 2, Height = 2,
            Tiles = [Arrow(0, 216), Arrow(18, 216), Arrow(0, 234), Arrow(18, 234)]
        };
        TerrariaSchematicCapture.ValidateObjects(doc);
        var image = TerrariaSchematicCapture.CreateSection(doc, SchematicSceneProjection.CreateMaterialization(doc, 0, 0).Tiles);
        Assert.That(image.Objects, Is.Empty);
        Assert.That(image.Tiles[1, 1].FrameY, Is.EqualTo(234));
    }

    [Test, NonParallelizable]
    public void CritterAnchorStylesAreValidatedOnBothCaptureAndPlacement()
    {
        var doc = new SchematicDocument
        {
            ContentVersion = Main.curRelease, Width = 1, Height = 1,
            Tiles = [new(TileID.CritterAnchor, 0, 0, 0, SchematicTileFlags.Active, 0, 0, 0, 0, 0)],
            TileEntities = [new SchematicLeashAnchor(0, 0, false, 0)]
        };
        void Prepare()
        {
            var (tiles, bounds) = SchematicSceneProjection.CreateMaterialization(doc, 0, 0);
            TerrariaSchematicObjects.Prepare(doc, tiles, bounds);
        }
        for (short x = 0; x <= 72; x += 18)
        for (short y = 0; y <= 72; y += 18)
        {
            doc.Tiles[0] = doc.Tiles[0] with { FrameX = x, FrameY = y };
            TerrariaSchematicCapture.ValidateObjects(doc);
            Prepare();
        }
        foreach (var (x, y) in new[] { (0, -18), (0, 71), (0, 90), (90, 0), (1, 0) })
        {
            doc.Tiles[0] = doc.Tiles[0] with { FrameX = (short)x, FrameY = (short)y };
            Assert.Throws<SchematicFormatException>(() => TerrariaSchematicCapture.ValidateObjects(doc));
            Assert.Throws<SchematicFormatException>(Prepare);
        }
    }

    [TestCase(TileID.Containers, 2)]
    [TestCase(TileID.Containers2, 2)]
    [TestCase(TileID.Dressers, 3)]
    [TestCase(TileID.Signs, 2)]
    [NonParallelizable]
    public async Task SchematicCaptureRejectsCutOrDamagedObjectsBeforeEncoding(ushort type, int width)
    {
        var grid = Main.tile;
        var chests = Main.chest;
        var signs = Main.sign;
        var (oldWidth, oldHeight, wasSign) = (Main.maxTilesX, Main.maxTilesY, Main.tileSign[type]);
        try
        {
            Main.maxTilesX = Main.maxTilesY = 10;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(10, 10));
            bool sign = type == TileID.Signs;
            Main.tileSign[type] = sign;
            var chest = new global::Terraria.Chest(0, 3, 4, false, 40) { name = "Loot" };
            chest.item[0] = new global::Terraria.Item { type = ItemID.Torch, stack = 9 };
            Main.chest = sign ? [] : [chest];
            Main.sign = sign ? [new() { x = 3, y = 4, text = "Welcome" }] : [];
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < width; x++)
            {
                var tile = Main.tile[3 + x, 4 + y];
                tile.active(true);
                tile.type = type;
                tile.frameX = (short)(18 * (width + x));
                tile.frameY = (short)(18 * y);
                tile.wall = 1;
                tile.wire(true);
                tile.liquid = 27;
            }
            var thread = new InlineGameThread();
            var service = new SchematicSnapshotService(WorldId.Primary, new TerrariaSchematicCapture(thread), thread);
            async Task Reject(SceneBounds selection)
            {
                var result = await service.CaptureAsync(WorldId.Primary, selection);
                Assert.That(result.Status, Is.EqualTo(WorldSchematicCaptureStatus.Invalid));
                Assert.That(result.Data.IsEmpty, Is.True);
                Assert.That(result.Error, Does.Contain($"({selection.X}, {selection.Y})"));
            }
            await Reject(new(3, 4, width - 1, 2));
            await Reject(new(4, 4, width - 1, 2));
            await Reject(new(3, 4, width, 1));
            await Reject(new(3, 5, width, 1));

            var full = new SceneBounds(3, 4, width, 2);
            var captured = await service.CaptureAsync(WorldId.Primary, full);
            Assert.That(captured.Status, Is.EqualTo(WorldSchematicCaptureStatus.Captured), captured.Error);
            var doc = SchematicBinary.Deserialize(captured.Data.Span);
            Assert.That((doc.Width, doc.Height), Is.EqualTo((width, 2)));
            Assert.That(doc.Tiles.All(tile => tile.Wall == 1 && tile.LiquidAmount == 27 && tile.Flags.HasFlag(SchematicTileFlags.WireRed)), Is.True);
            if (sign) Assert.That(doc.Signs.Single().Text, Is.EqualTo("Welcome"));
            else Assert.That(doc.Chests.Single().Items[0], Is.EqualTo(new SchematicItemStack(ItemID.Torch, 9)));
            var section = TerrariaSchematicCapture.CreateSection(doc, SchematicSceneProjection.CreateMaterialization(doc, 0, 0).Tiles);
            Assert.That(section.Objects, Has.Count.EqualTo(1));

            var bottom = Main.tile[3, 5];
            bottom.frameY = 0;
            await Reject(full);
            bottom.frameY = 18;
            if (sign) Assert.That(Main.sign.Single().text, Is.EqualTo("Welcome"));
            else Assert.That(Main.chest.Single().item[0].stack, Is.EqualTo(9));
            if (sign) Main.sign = [Main.sign[0], Main.sign[0]];
            else Main.chest = [chest, chest];
            await Reject(full);
            Main.chest = [];
            Main.sign = [];
            await Reject(full);
        }
        finally
        {
            Main.chest = chests;
            Main.sign = signs;
            (Main.maxTilesX, Main.maxTilesY, Main.tileSign[type]) = (oldWidth, oldHeight, wasSign);
            NativeTileTestGrid.Set(grid);
        }
    }

    [Test]
    [NonParallelizable]
    public void SchematicCaptureDetachesNativeRegionAndNpcMetadata()
    {
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        var oldNpc = global::Terraria.Main.npc[0];
        try
        {
            var grid = CreateGrid(5, 4);
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = 5;
            global::Terraria.Main.maxTilesY = 4;
            var npc = new global::Terraria.NPC
            {
                active = true, type = 22, position = new(32, 32), direction = -1, spriteDirection = 1,
                GivenName = "Test Guide", homeless = false, homeTileX = 2, homeTileY = 2, life = 100
            };
            global::Terraria.Main.npc[0] = npc;
            var capture = new TerrariaSchematicCapture(new InlineGameThread());
            var document = capture.Capture(new SchematicBounds(1, 1, 3, 3));
            var captured = document.Npcs.Single(n => n.Name == "Test Guide");
            Assert.That(captured, Is.EqualTo(new SchematicNpc(22, 16, 16, -1, 1, "Test Guide", false, 1, 1, 100)));
            Assert.That(document.Tiles[0].Type, Is.EqualTo(grid[1, 1].type));
            npc.GivenName = "Changed";
            grid[1, 1].type = 999;
            var roundtrip = SchematicBinary.Deserialize(SchematicBinary.Serialize(document));
            Assert.That(roundtrip.Npcs.Single(n => n.Name == "Test Guide"), Is.EqualTo(captured));
            Assert.That(roundtrip.Tiles[0].Type, Is.Not.EqualTo(999));
        }
        finally
        {
            global::Terraria.Main.npc[0] = oldNpc;
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth;
            global::Terraria.Main.maxTilesY = oldHeight;
        }
    }

    [Test]
    public void OwnedAreaFactoryAndPublicConstructorDoNotExposeMutableInput()
    {
        SceneTile[] source = [new(1), new(2), new(3), new(4)];
        SceneTileArea created = SceneTileArea.Create(2, 2, source,
            static (destination, input) => input.AsSpan().CopyTo(destination));
        var copied = new SceneTileArea(2, 2, source);
        source[0] = new SceneTile(99);
        Assert.That(created[0, 0].TileType, Is.EqualTo(1));
        Assert.That(created[1, 1].TileType, Is.EqualTo(4));
        Assert.That(copied[0, 0].TileType, Is.EqualTo(1));
        Assert.That(() => ((IList<SceneTile>)created.Tiles)[0] = new SceneTile(99), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void CombinedCaptureRetainsLegacyRowMajorFingerprintAndNativeFields()
    {
        var native = CreateGrid(5, 4);
        var bounds = new SceneBounds(1, 1, 3, 2);
        var (area, fingerprint) = TerrariaWorldTileService.CaptureArea(native, bounds);
        var legacy = new HashCode();
        legacy.Add(bounds.Width);
        legacy.Add(bounds.Height);
        foreach (SceneTile tile in area.Tiles) legacy.Add(tile);
        Assert.That(fingerprint, Is.EqualTo((long)legacy.ToHashCode()));

        for (int y = 0; y < bounds.Height; y++)
            for (int x = 0; x < bounds.Width; x++)
            {
                Tile original = native[bounds.X + x, bounds.Y + y];
                SceneTile captured = area[x, y];
                Assert.That(captured.TileType, Is.EqualTo(original.type));
                Assert.That(captured.WallType, Is.EqualTo(original.wall));
                Assert.That(captured.FrameX, Is.EqualTo(original.frameX));
                Assert.That(captured.FrameY, Is.EqualTo(original.frameY));
                Assert.That(captured.LiquidAmount, Is.EqualTo(original.liquid));
                Assert.That(captured.LiquidKind, Is.EqualTo(original.liquidType()));
                Assert.That(captured.TileColor, Is.EqualTo(original.color()));
                Assert.That(captured.WallColor, Is.EqualTo(original.wallColor()));
                Assert.That(captured.Slope, Is.EqualTo(original.slope()));
                Assert.That(captured.Flags.HasFlag(SceneTileFlags.Active), Is.EqualTo(original.active()));
                Assert.That(captured.Flags.HasFlag(SceneTileFlags.WireRed), Is.EqualTo(original.wire()));
                Assert.That(captured.Flags.HasFlag(SceneTileFlags.FullbrightBlock), Is.EqualTo(original.fullbrightBlock()));
            }
    }

    [Test]
    [NonParallelizable]
    public async Task CapturedAreaIsDetachedAndRevisionsStillGuardReplacement()
    {
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        int oldMode = global::Terraria.Main.netMode;
        var native = CreateGrid(4, 4);
        try
        {
            NativeTileTestGrid.Set(native);
            global::Terraria.Main.maxTilesX = 4;
            global::Terraria.Main.maxTilesY = 4;
            global::Terraria.Main.netMode = 0;
            var tiles = new TerrariaWorldTileService(new InlineGameThread(), WorldId.Primary);
            var bounds = new SceneBounds(1, 1, 2, 2);
            var original = (await tiles.CaptureAsync(WorldId.Primary, bounds))!;
            var unchanged = (await tiles.CaptureAsync(WorldId.Primary, bounds))!;
            Assert.That(unchanged.Revision, Is.EqualTo(original.Revision));
            ushort firstType = original.Tiles[0, 0].TileType;
            native[1, 1].type = (ushort)(firstType + 1);
            var changed = (await tiles.CaptureAsync(WorldId.Primary, bounds))!;
            Assert.That(changed.Revision, Is.EqualTo(original.Revision + 1));
            Assert.That(original.Tiles[0, 0].TileType, Is.EqualTo(firstType));

            SceneTileArea replacement = SceneTileArea.Fill(2, 2, new SceneTile(1, Flags: SceneTileFlags.Active));
            var conflict = await tiles.ReplaceAsync(new WorldTileMutationRequest(WorldId.Primary, bounds,
                original.Revision, replacement, "test"));
            Assert.That(conflict.Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
            Assert.That(conflict.Before!.Revision, Is.EqualTo(changed.Revision));
            Assert.That(native[1, 1].type, Is.EqualTo(firstType + 1));

            var applied = await tiles.ReplaceAsync(new WorldTileMutationRequest(WorldId.Primary, bounds,
                changed.Revision, replacement, "test"));
            Assert.That(applied.Status, Is.EqualTo(WorldTileMutationStatus.Applied));
            Assert.That(applied.Before!.Revision, Is.EqualTo(changed.Revision));
            Assert.That(applied.After!.Revision, Is.EqualTo(changed.Revision + 1));
            Assert.That(applied.After.Tiles.Tiles, Is.EqualTo(replacement.Tiles));
            Assert.That(original.Tiles[0, 0].TileType, Is.EqualTo(firstType));
        }
        finally
        {
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth;
            global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.netMode = oldMode;
        }
    }

    private static global::Terraria.TileMap CreateGrid(int width, int height)
    {
        var native = NativeTileTestGrid.Create(width, height);
        for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                var tile = native[x, y];
                tile.type = (ushort)(2 + x + y * width); tile.wall = 1;
                tile.frameX = (short)(18 * x); tile.frameY = (short)(18 * y); tile.liquid = (byte)(x + y);
                tile.active((x + y) % 2 == 0);
                tile.wire(x % 2 == 0);
                tile.fullbrightBlock(y % 2 == 0);
                tile.liquidType(y % 4);
                tile.color((byte)x);
                tile.wallColor((byte)y);
                tile.slope((byte)(x % 4));
            }
        return native;
    }

    private sealed class InlineGameThread : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => step();
    }
}
