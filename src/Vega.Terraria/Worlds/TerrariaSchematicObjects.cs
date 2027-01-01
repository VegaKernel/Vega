using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using TerraRuntime.Schematics;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Item = global::Terraria.Item;
using Chest = global::Terraria.Chest;
using Sign = global::Terraria.Sign;
using Main = global::Terraria.Main;
using WorldItem = global::Terraria.WorldItem;

namespace Vega.Terraria.Worlds;

/// <summary>Prepare native object registrations before replacing tiles.</summary>
internal sealed class TerrariaSchematicObjects(SceneBounds bounds, Dictionary<(int, int), SceneBounds>? clipboardFootprints = null)
{
    private readonly List<(SchematicChest Record, Item[] Items, int Slot)> chests = [];
    private readonly List<SchematicSign> signs = [];
    private readonly List<(SchematicTileEntity Record, byte EntityType, Item[] Items, Item[] Dyes)> entities = [];
    private readonly List<(SchematicWorldItem Record, WorldItem Template)> worldItems = [];
    private readonly List<(int Slot, WorldItem Item)> placedWorldItems = [];
    private readonly List<Action> rollback = [];

    public static TerrariaSchematicObjects Prepare(SchematicDocument document, SceneTileArea tiles, SceneBounds bounds,
        Dictionary<(int, int), SceneBounds>? clipboardFootprints = null, TerrariaSchematicActors? displaced = null)
    {
        var result = new TerrariaSchematicObjects(bounds, clipboardFootprints);
        var covered = new bool[checked(bounds.Width * bounds.Height)];
        result.PrepareChests(document, tiles, covered);
        result.PrepareSigns(document, tiles, covered);
        result.PrepareEntities(document, tiles, covered);
        result.PrepareWorldItems(document, displaced);
        for (int i = 0; i < covered.Length; i++)
            if (!covered[i] && TerrariaObjectRegistration.IsObject(tiles.Tiles[i]))
                throw new SchematicFormatException(GetText("Schematic has a native object tile without its complete registration record."));
        return result;
    }

    // Critter anchors use five mounting positions along X and five creature styles along Y.
    internal static bool ValidAnchorFrame(ushort type, int width, int frameX, int frameY) =>
        frameX >= 0 && frameX % (18 * width) == 0 &&
        (type != TileID.TeleportationPylon || frameX / 54 < (int)TeleportPylonType.Count) &&
        (type == TileID.CritterAnchor ? frameX <= 72 && frameY is >= 0 and <= 72 && frameY % 18 == 0 : frameY == 0);

    // Only complete standard 18-pixel framed footprints are accepted, never an anchor
    // whose registration would overlap another object or leave a partial object outside the region.
    private void Cover(SceneTileArea tiles, bool[] covered, int x, int y, int width, int height, ushort type, bool standardFrame = true)
    {
        if (x < 0 || y < 0 || x > bounds.Width - width || y > bounds.Height - height)
            throw new SchematicFormatException(GetText("Registered object footprint exceeds its schematic region."));
        if (covered[y * bounds.Width + x])
            throw new SchematicFormatException(GetText("Registered object has overlapping, missing or mismatched native tiles."));
        clipboardFootprints?.Add((x, y), new(x, y, width, height));
        var anchor = tiles[x, y];
        if (standardFrame && !ValidAnchorFrame(type, width, anchor.FrameX, anchor.FrameY))
            throw new SchematicFormatException(GetText("Registered object anchor is not a supported native frame."));
        for (int dy = 0; dy < height; dy++)
        for (int dx = 0; dx < width; dx++)
        {
            int index = (y + dy) * bounds.Width + x + dx;
            var tile = tiles[x + dx, y + dy];
            var rowType = TerrariaObjectRegistration.RowType(type, dy, tiles[x, y + dy].TileType);
            if (covered[index] || !tile.Flags.HasFlag(SceneTileFlags.Active) || tile.TileType != rowType ||
                tile.FrameX != anchor.FrameX + 18 * dx || tile.FrameY != anchor.FrameY + 18 * dy)
                throw new SchematicFormatException(GetText("Registered object has overlapping, missing or mismatched native tiles."));
            covered[index] = true;
        }
    }

    private void PrepareChests(SchematicDocument document, SceneTileArea tiles, bool[] covered)
    {
        var freeChests = clipboardFootprints is not null ? [] : Enumerable.Range(0, Main.chest.Length).Where(i => Main.chest[i] is null)
            .Take(document.Chests.Length).ToArray();
        if (clipboardFootprints is null && (freeChests.Length != document.Chests.Length || document.Signs.Length > Main.sign.Count(sign => sign is null)))
            throw new SchematicFormatException(GetText("Insufficient native chest or sign slots."));
        for (int i = 0; i < document.Chests.Length; i++)
        {
            var record = document.Chests[i];
            if ((uint)record.X >= (uint)bounds.Width || (uint)record.Y >= (uint)bounds.Height)
                throw new SchematicFormatException(GetText("Chest anchor lies outside its schematic region."));
            ushort type = tiles[record.X, record.Y].TileType;
            if (type is not (TileID.Containers or TileID.Containers2 or TileID.Dressers) ||
                record.Name.Length > Chest.MaxNameLength || record.Capacity < Chest.DefaultMaxItems ||
                record.Capacity > Math.Min(SchematicLimits.MaxChestItems, Chest.AbsoluteMaxItemsWeCanEverReachInAChestForNow) || record.Items.Length > record.Capacity ||
                (clipboardFootprints is null && Chest.FindChest(bounds.X + record.X, bounds.Y + record.Y) >= 0))
                throw new SchematicFormatException(GetText("Unsupported native chest type, name, capacity or existing registration."));
            Cover(tiles, covered, record.X, record.Y, type == TileID.Dressers ? 3 : 2, 2, type);
            chests.Add((record, Items(record.Items), clipboardFootprints is null ? freeChests[i] : -1));
        }
    }

    private void PrepareSigns(SchematicDocument document, SceneTileArea tiles, bool[] covered)
    {
        foreach (var record in document.Signs)
        {
            if ((uint)record.X >= (uint)bounds.Width || (uint)record.Y >= (uint)bounds.Height)
                throw new SchematicFormatException(GetText("Sign anchor lies outside its schematic region."));
            ushort type = tiles[record.X, record.Y].TileType;
            if (!Main.tileSign[type]) throw new SchematicFormatException(GetText("Sign record requires a native sign tile."));
            Cover(tiles, covered, record.X, record.Y, 2, 2, type);
            signs.Add(record);
        }
    }

    internal static (ushort Type, int Width, int Height) EntityFootprint(SchematicTileEntity record) => record switch
    {
        SchematicTrainingDummyTileEntity => (TileID.TargetDummy, 2, 3),
        SchematicItemFrameTileEntity => (TileID.ItemFrame, 2, 2),
        SchematicLogicSensorTileEntity => (TileID.LogicSensor, 1, 1),
        SchematicDisplayDollTileEntity => (TileID.DisplayDoll, 2, 3),
        SchematicWeaponsRackTileEntity => (TileID.WeaponsRack2, 3, 3),
        SchematicHatRackTileEntity => (TileID.HatRack, 3, 4),
        SchematicFoodPlatterTileEntity => (TileID.FoodPlatter, 1, 1),
        SchematicTeleportationPylonTileEntity => (TileID.TeleportationPylon, 3, 4),
        SchematicDisplayJar => (TileID.DeadCellsDisplayJar, 1, 2),
        SchematicLeashAnchor { IsKite: true } => (TileID.KiteAnchor, 1, 1),
        SchematicLeashAnchor => (TileID.CritterAnchor, 1, 1),
        _ => throw new SchematicFormatException(GetText($"Native placement of {record.Kind} is not supported."))
    };

    private void PrepareEntities(SchematicDocument document, SceneTileArea tiles, bool[] covered)
    {
        foreach (var record in document.TileEntities)
        {
            if ((uint)record.X >= (uint)bounds.Width || (uint)record.Y >= (uint)bounds.Height)
                throw new SchematicFormatException(GetText("Tile entity anchor lies outside its schematic region."));
            var (type, width, height) = EntityFootprint(record);
            var (entityType, items, dyes) = record switch
            {
                SchematicTrainingDummyTileEntity => (TETrainingDummy.EntityTypeID, Array.Empty<Item>(), Array.Empty<Item>()),
                SchematicItemFrameTileEntity frame => (TEItemFrame.EntityTypeID, Items([frame.Item]), Array.Empty<Item>()),
                SchematicLogicSensorTileEntity => (TELogicSensor.EntityTypeID, Array.Empty<Item>(), Array.Empty<Item>()),
                SchematicDisplayDollTileEntity doll => (TEDisplayDoll.EntityTypeID, Items(doll.Items), Items(doll.Dyes)),
                SchematicWeaponsRackTileEntity rack => (TEWeaponsRack.EntityTypeID, Items([rack.Item]), Array.Empty<Item>()),
                SchematicHatRackTileEntity rack => (TEHatRack.EntityTypeID, Items(rack.Items), Items(rack.Dyes)),
                SchematicFoodPlatterTileEntity platter => (TEFoodPlatter.EntityTypeID, Items([platter.Item]), Array.Empty<Item>()),
                SchematicTeleportationPylonTileEntity => (TETeleportationPylon.EntityTypeID, Array.Empty<Item>(), Array.Empty<Item>()),
                SchematicDisplayJar jar => (TEDeadCellsDisplayJar.EntityTypeID, Items([jar.Item]), Array.Empty<Item>()),
                SchematicLeashAnchor { IsKite: true } => (TEKiteAnchor._myEntityID, Array.Empty<Item>(), Array.Empty<Item>()),
                SchematicLeashAnchor => (TECritterAnchor._myEntityID, Array.Empty<Item>(), Array.Empty<Item>()),
                _ => throw new SchematicFormatException(GetText($"Native placement of {record.Kind} is not supported."))
            };
            var anchor = tiles[record.X, record.Y];
            if (record is SchematicLeashAnchor { ItemType: > 0 } leash && (leash.ItemType >= ItemID.Count ||
                !(leash.IsKite ? new TEKiteAnchor().FitsItem(leash.ItemType) : new TECritterAnchor().FitsItem(leash.ItemType))))
                throw new SchematicFormatException(GetText("Item type is invalid for this native leash anchor."));
            if (record is SchematicLogicSensorTileEntity sensor &&
                (sensor.LogicCheck is < 1 or > 7 || anchor.FrameX != (sensor.On ? 18 : 0) || anchor.FrameY != (sensor.LogicCheck - 1) * 18))
                throw new SchematicFormatException(GetText("Logic sensor record and native frame state disagree."));
            Cover(tiles, covered, record.X, record.Y, width, height, type, standardFrame: record is not SchematicLogicSensorTileEntity);
            entities.Add((record, entityType, items, dyes));
        }
    }

    private void PrepareWorldItems(SchematicDocument document, TerrariaSchematicActors? displaced)
    {
        if (document.WorldItems.Length == 0) return;
        int itemSlots = Math.Min(Main.maxItems, Math.Min(Main.item.Length, Main.timeItemSlotCannotBeReusedFor.Length));
        if (document.WorldItems.Length > Enumerable.Range(0, itemSlots).Count(slot => IsFreeItemSlot(slot) || displaced?.CanReuseItemSlot(slot) == true))
            throw new SchematicFormatException(GetText("Insufficient vacant native world item slots."));
        foreach (var record in document.WorldItems)
        {
            var template = new WorldItem(Items([record.Item])[0]);
            float x = bounds.X * 16f + record.X, y = bounds.Y * 16f + record.Y;
            if (template.IsAir || !float.IsFinite(record.X) || !float.IsFinite(record.Y) || record.X < 0 || record.Y < 0 ||
                record.X >= bounds.Width * 16f || record.Y >= bounds.Height * 16f ||
                x + template.width > Main.maxTilesX * 16f || y + template.height > Main.maxTilesY * 16f)
                throw new SchematicFormatException(GetText("Dropped world item cannot be represented within the native world."));
            worldItems.Add((record, template));
        }
    }

    internal static WorldSectionImage ToSection(SchematicDocument document, SceneTileArea tiles)
    {
        if (document.Npcs.Length != 0 || document.WorldItems.Length != 0)
            throw new SchematicFormatException(GetText("Moving actors and dropped items requires native schematic placement."));
        if (tiles.Tiles.Any(tile => !TerrariaWorldTileService.IsValid(tile)))
            throw new SchematicFormatException(GetText("Clipboard contains unsupported native tile fields."));
        var footprints = new Dictionary<(int, int), SceneBounds>();
        var prepared = Prepare(document, tiles, new(0, 0, tiles.Width, tiles.Height), footprints);
        var objects = new List<WorldSectionObject>(footprints.Count);
        foreach (var (record, items, _) in prepared.chests)
        {
            var chest = new Chest(0, record.X, record.Y, false, record.Capacity) { name = record.Name };
            CopyItems(items, chest.item);
            objects.Add(new(footprints[(record.X, record.Y)], new TerrariaObjectRegistration(0, chest: chest).Encode()));
        }
        foreach (var record in prepared.signs)
        {
            var sign = new Sign { x = record.X, y = record.Y, text = record.Text };
            objects.Add(new(footprints[(record.X, record.Y)], new TerrariaObjectRegistration(0, sign: sign).Encode()));
        }
        foreach (var (record, type, items, dyes) in prepared.entities)
        {
            var entity = TileEntity.manager.GenerateInstance(type);
            entity.type = type;
            entity.Position = new(record.X, record.Y);
            SetEntityState(record, entity, items, dyes);
            objects.Add(new(footprints[(record.X, record.Y)], new TerrariaObjectRegistration(-1, entity: entity).Encode()));
        }
        return new(tiles, objects.AsReadOnly()) { OmittedItemPrefixes = prepared.OmittedItemPrefixes };
    }

    public void Apply()
    {
        ApplyChests();
        ApplySigns();
        ApplyEntities();
        foreach (var (record, template) in worldItems) PlaceWorldItem(record, template);
    }

    private void ApplyChests()
    {
        foreach (var (record, items, slot) in chests)
        {
            int x = bounds.X + record.X, y = bounds.Y + record.Y;
            if (Main.chest[slot] is not null || Chest.FindChest(x, y) >= 0)
                throw new InvalidOperationException(GetText("Native chest slot changed during placement."));
            var chest = Chest.CreateWorldChest(slot, x, y);
            rollback.Add(() => { if (ReferenceEquals(Main.chest[slot], chest)) Chest.RemoveChest(slot); });
            if (!ReferenceEquals(Main.chest[slot], chest) || Chest.FindChest(x, y) != slot)
                throw new InvalidOperationException(GetText("Native chest registration failed."));
            chest.name = record.Name;
            if (chest.maxItems != record.Capacity) chest.Resize(record.Capacity);
            if (chest.maxItems != record.Capacity || chest.item.Length != record.Capacity)
                throw new InvalidOperationException(GetText("Native chest capacity could not be restored."));
            CopyItems(items, chest.item);
        }
    }

    private void ApplySigns()
    {
        foreach (var record in signs)
        {
            int x = bounds.X + record.X, y = bounds.Y + record.Y;
            int slot = Sign.ReadSign(x, y, true);
            if ((uint)slot >= Main.sign.Length || Main.sign[slot] is not { } sign || sign.x != x || sign.y != y)
                throw new InvalidOperationException(GetText("Native sign registration failed."));
            rollback.Add(() => { if (ReferenceEquals(Main.sign[slot], sign)) Main.sign[slot] = null; });
            sign.text = record.Text;
        }
    }

    private void ApplyEntities()
    {
        foreach (var (record, entityType, items, dyes) in entities)
        {
            int x = bounds.X + record.X, y = bounds.Y + record.Y;
            var position = new Point16(x, y);
            if (TileEntity.ByPosition.ContainsKey(position) || !TileEntity.manager.CheckValidTile(entityType, x, y))
                throw new InvalidOperationException(GetText($"Native {record.Kind} tile entity cannot register on the applied footprint."));
            // Some native Place implementations run OnPlaced after adding to the dictionaries.
            // Track the exact new object even if that callback throws before returning its ID.
            int id;
            try { id = TileEntity.Place(x, y, entityType); }
            finally
            {
                if (TileEntity.ByPosition.TryGetValue(position, out var placed) && placed.type == entityType)
                    rollback.Add(() =>
                    {
                        if (TileEntity.ByPosition.TryGetValue(position, out var current) && ReferenceEquals(current, placed))
                            TileEntity.Kill(x, y, entityType);
                    });
            }
            if (!TileEntity.ByID.TryGetValue(id, out var entity) || entity.Position != position)
                throw new InvalidOperationException(GetText("Native tile entity registration failed."));
            if (record is SchematicLogicSensorTileEntity state && entity is TELogicSensor sensor)
            {
                if ((byte)sensor.logicCheck != state.LogicCheck) throw new InvalidOperationException(GetText("Native sensor type changed while placing."));
                Main.tile[x, y].frameX = state.On ? (short)18 : (short)0;
            }
            SetEntityState(record, entity, items, dyes);
        }
    }

    private static void SetEntityState(SchematicTileEntity record, TileEntity entity, Item[] items, Item[] dyes)
    {
        switch (record, entity)
        {
            case (SchematicTrainingDummyTileEntity, TETrainingDummy): break;
            case (SchematicItemFrameTileEntity, TEItemFrame frame): frame.item = items[0]; break;
            case (SchematicDisplayJar, TEDeadCellsDisplayJar jar): jar.item = items[0]; break;
            case (SchematicLeashAnchor anchor, TELeashedEntityAnchorWithItem leash): leash.itemType = anchor.ItemType; break;
            case (SchematicLogicSensorTileEntity state, TELogicSensor sensor):
                sensor.logicCheck = (TELogicSensor.LogicCheckType)state.LogicCheck;
                sensor.On = state.On;
                break;
            case (SchematicDisplayDollTileEntity, TEDisplayDoll doll): CopyItems(items, doll._equip); CopyItems(dyes, doll._dyes); break;
            case (SchematicWeaponsRackTileEntity, TEWeaponsRack rack): rack.item = items[0]; break;
            case (SchematicHatRackTileEntity, TEHatRack rack): CopyItems(items, rack._items); CopyItems(dyes, rack._dyes); break;
            case (SchematicFoodPlatterTileEntity, TEFoodPlatter platter): platter.item = items[0]; break;
            case (SchematicTeleportationPylonTileEntity, TETeleportationPylon): break;
            default: throw new InvalidOperationException(GetText("Native tile entity type does not match the schematic."));
        }
    }

    private static bool IsFreeItemSlot(int slot) => Main.item[slot] is { active: false } && Main.timeItemSlotCannotBeReusedFor[slot] == 0;

    private void PlaceWorldItem(SchematicWorldItem record, WorldItem template)
    {
        int slotCount = Math.Min(Main.maxItems, Math.Min(Main.item.Length, Main.timeItemSlotCannotBeReusedFor.Length));
        // Native NewItem can recycle an active slot when all slots are occupied. Recheck
        // admission and capture previous references before entering any native callbacks.
        if (!Enumerable.Range(0, slotCount).Any(IsFreeItemSlot)) throw new InvalidOperationException(GetText("Native world item capacity changed."));
        var before = (WorldItem[])Main.item.Clone();
        var beforeCooldowns = (int[])Main.timeItemSlotCannotBeReusedFor.Clone();
        float x = bounds.X * 16f + record.X, y = bounds.Y * 16f + record.Y;
        WorldItem? tracked = null;
        void Track(WorldItem placed)
        {
            int index = placed.whoAmI;
            if (ReferenceEquals(tracked, placed) || (uint)index >= (uint)before.Length || (uint)index >= (uint)beforeCooldowns.Length ||
                (uint)index >= (uint)Main.item.Length ||
                ReferenceEquals(before[index], placed) || !ReferenceEquals(Main.item[index], placed)) return;
            tracked = placed;
            WorldItem previous = before[index];
            int previousCooldown = beforeCooldowns[index];
            rollback.Add(() =>
            {
                if (!ReferenceEquals(Main.item[index], placed)) return;
                Main.item[index] = previous;
                Main.timeItemSlotCannotBeReusedFor[index] = previousCooldown;
            });
        }
        int slot = Item.NewItem(new EntitySource_DebugCommand(), new Microsoft.Xna.Framework.Vector2(x + template.width / 2f, y + template.height / 2f),
            record.Item.ItemType, record.Item.Stack, record.Item.Prefix, global::Terraria.NewItemOwnership.None,
            velocity: Microsoft.Xna.Framework.Vector2.Zero, modifier: Track, noBroadcast: true);
        if ((uint)slot < (uint)Main.item.Length) Track(Main.item[slot]);
        if ((uint)slot >= (uint)slotCount || before[slot] is not { active: false } || beforeCooldowns[slot] != 0 ||
            ReferenceEquals(before[slot], Main.item[slot]) || Main.item[slot] is not { active: true } item ||
            item.type != record.Item.ItemType || item.stack != record.Item.Stack || item.prefix != record.Item.Prefix)
            throw new InvalidOperationException(GetText("Native world item allocation changed the requested item or slot."));
        item.position = new(x, y);
        item.velocity = default;
        placedWorldItems.Add((slot, item));
    }

    public void SynchronizeWorldItems()
    {
        foreach (var (slot, item) in placedWorldItems)
            if (item.active && ReferenceEquals(Main.item[slot], item))
                global::Terraria.NetMessage.SendData(MessageID.SyncItem, -1, -1, null, slot);
    }

    public Exception? Rollback()
    {
        Exception? failure = null;
        for (int i = rollback.Count - 1; i >= 0; i--)
        {
            try { rollback[i](); }
            catch (Exception error) { failure ??= error; }
        }
        return failure;
    }

    internal int OmittedItemPrefixes { get; private set; }

    private Item[] Items(SchematicItemStack[] records)
    {
        var items = new Item[records.Length];
        for (int i = 0; i < records.Length; i++)
        {
            var record = records[i];
            var item = items[i] = new Item();
            if (record.IsEmpty) continue;
            if (record.ItemType <= 0 || record.ItemType >= ItemID.Count || record.Prefix >= PrefixID.Count)
                throw new SchematicFormatException(GetText("Unsupported native schematic item type or prefix."));
            item.SetDefaults(record.ItemType);
            if (item.type != record.ItemType || record.Stack <= 0 || record.Stack > item.maxStack)
                throw new SchematicFormatException(GetText("Schematic item cannot be represented by native defaults."));
            // Terraria rerolls a prefix at random if its stats cannot apply. Keep the
            // unmodified item instead, without changing the stored legacy stack.
            if (record.Prefix != 0)
            {
                if (!item.CanHavePrefixes() || !item.TryGetPrefixStatMultipliersForItem(record.Prefix,
                        out _, out _, out _, out _, out _, out _, out _, out _, out _, out _))
                    OmittedItemPrefixes++;
                else if (!item.Prefix(record.Prefix) || item.prefix != record.Prefix)
                    throw new SchematicFormatException(GetText("Schematic item cannot be represented by native defaults."));
            }
            item.stack = record.Stack;
        }
        return items;
    }

    private static void CopyItems(Item[] items, Item[] destination)
    {
        if (items.Length > destination.Length) throw new SchematicFormatException(GetText("Schematic inventory exceeds native slot capacity."));
        Array.Copy(items, destination, items.Length);
    }

}
