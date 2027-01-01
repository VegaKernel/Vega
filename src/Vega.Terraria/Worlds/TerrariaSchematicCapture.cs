using System.Collections;
using static Vega.Contracts.Localization.VegaText;
using TerraRuntime.Schematics;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;

namespace Vega.Terraria.Worlds;

/// <summary>Copies the represented native data on the world thread. No live objects escape the capture.</summary>
public sealed class TerrariaSchematicCapture(IGameThreadDispatcher dispatcher) : ISchematicCaptureSource
{
    public static Vega.Contracts.Worlds.WorldSectionImage CreateSection(SchematicDocument document, SceneTileArea tiles) =>
        TerrariaSchematicObjects.ToSection(document, tiles);

    public SchematicDocument Capture(in SchematicBounds bounds, bool includeActors = true)
    {
        dispatcher.AssertGameThread();
        bounds.Validate();
        var region = new SceneBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        if (!TerrariaWorldTileService.ValidateBounds(region, out var error))
            throw new ArgumentException(error ?? GetText("Invalid schematic bounds."));
        var tiles = new SchematicTile[checked(bounds.Width * bounds.Height)];
        int index = 0;
        for (int y = region.Y; y < region.Bottom; y++)
        for (int x = region.X; x < region.Right; x++)
            tiles[index++] = ToSchematicTile(TerrariaWorldTileService.Snapshot(global::Terraria.Main.tile[x, y]));

        bool Contains(int x, int y) => x >= region.X && y >= region.Y && x < region.Right && y < region.Bottom;
        float left = region.X * 16f, top = region.Y * 16f, right = region.Right * 16f, bottom = region.Bottom * 16f;
        bool ContainsPixel(float x, float y) => x >= left && y >= top && x < right && y < bottom;
        SchematicChest[] chests = global::Terraria.Main.chest.Where(chest => chest is not null && Contains(chest.x, chest.y))
            .Select(chest => CaptureChest(chest, region)).ToArray();
        SchematicSign[] signs = global::Terraria.Main.sign.Where(sign => sign is not null && Contains(sign.x, sign.y))
            .Select(sign => new SchematicSign(sign.x - region.X, sign.y - region.Y, sign.text ?? "")).ToArray();
        SchematicNpc[] npcs = !includeActors ? [] : global::Terraria.Main.npc.Take(global::Terraria.Main.maxNPCs)
            .Where(npc => npc is { active: true } && npc.type > 0 && ContainsPixel(npc.position.X, npc.position.Y))
            .Select(npc =>
            {
                bool homeless = npc.homeless || !Contains(npc.homeTileX, npc.homeTileY);
                return new SchematicNpc(npc.type, npc.position.X - left, npc.position.Y - top,
                    npc.direction < 0 ? (sbyte)-1 : (sbyte)1, npc.spriteDirection < 0 ? (sbyte)-1 : (sbyte)1,
                    npc.GivenName, homeless, homeless ? 0 : npc.homeTileX - region.X, homeless ? 0 : npc.homeTileY - region.Y,
                    npc.life > 0 ? npc.life : null);
            }).ToArray();
        SchematicWorldItem[] items = !includeActors ? [] : global::Terraria.Main.item.Take(global::Terraria.Main.maxItems)
            .Where(item => item is { active: true } && item.type > 0 && item.stack > 0 && ContainsPixel(item.position.X, item.position.Y))
            .Select(item => new SchematicWorldItem(new(item.type, item.stack, item.prefix), item.position.X - left, item.position.Y - top)).ToArray();
        SchematicTileEntity[] entities = TileEntity.ByPosition.Values.Where(entity => Contains(entity.Position.X, entity.Position.Y))
            .Select(entity => CaptureEntity(entity, region)).ToArray();
        var document = new SchematicDocument
        {
            ContentVersion = global::Terraria.Main.curRelease, Width = region.Width, Height = region.Height,
            Tiles = tiles, Chests = chests, Signs = signs, Npcs = npcs, WorldItems = items, TileEntities = entities
        };
        ValidateObjects(document, region.X, region.Y);
        return document;
    }

    // The portable codec validates anchor coordinates, but only Terraria knows which
    // tiles must belong to each record. Never invent a missing inventory or trim one.
    internal static void ValidateObjects(SchematicDocument document, int originX = 0, int originY = 0)
    {
        int width = document.Width, height = document.Height;
        BitArray? covered = null;
        SchematicFormatException Incomplete(int x, int y) => new(GetText(
            $"The object at ({originX + x}, {originY + y}) is incomplete. Select the whole object or repair it before copying."));

        ref readonly SchematicTile Anchor(int x, int y)
        {
            if ((uint)x >= (uint)width || (uint)y >= (uint)height) throw Incomplete(x, y);
            return ref document.Tiles[y * width + x];
        }

        void Cover(int x, int y, ushort type, int w, int h, SchematicLogicSensorTileEntity? sensor = null)
        {
            ref readonly var anchor = ref Anchor(x, y);
            if (x > width - w || y > height - h) throw Incomplete(x, y);
            if (sensor is null
                ? !TerrariaSchematicObjects.ValidAnchorFrame(type, w, anchor.FrameX, anchor.FrameY)
                : sensor.LogicCheck is < 1 or > 7 || anchor.FrameX != (sensor.On ? 18 : 0) || anchor.FrameY != (sensor.LogicCheck - 1) * 18)
                throw Incomplete(x, y);
            covered ??= new BitArray(document.Tiles.Length);
            for (int dy = 0; dy < h; dy++)
            for (int dx = 0; dx < w; dx++)
            {
                int i = (y + dy) * width + x + dx;
                ref readonly var tile = ref document.Tiles[i];
                var rowType = TerrariaObjectRegistration.RowType(type, dy, document.Tiles[i - dx].Type);
                if (covered[i] || !tile.Flags.HasFlag(SchematicTileFlags.Active) || tile.Type != rowType ||
                    tile.FrameX != anchor.FrameX + 18 * dx || tile.FrameY != anchor.FrameY + 18 * dy)
                    throw Incomplete(x, y);
                covered[i] = true;
            }
        }

        foreach (var chest in document.Chests)
        {
            ushort type = Anchor(chest.X, chest.Y).Type;
            if (type is not (TileID.Containers or TileID.Containers2 or TileID.Dressers)) throw Incomplete(chest.X, chest.Y);
            Cover(chest.X, chest.Y, type, type == TileID.Dressers ? 3 : 2, 2);
        }
        foreach (var sign in document.Signs)
        {
            ushort type = Anchor(sign.X, sign.Y).Type;
            if (type >= TileID.Count || !global::Terraria.Main.tileSign[type]) throw Incomplete(sign.X, sign.Y);
            Cover(sign.X, sign.Y, type, 2, 2);
        }
        foreach (var entity in document.TileEntities)
        {
            var (type, w, h) = TerrariaSchematicObjects.EntityFootprint(entity);
            Cover(entity.X, entity.Y, type, w, h, entity as SchematicLogicSensorTileEntity);
        }
        // Resolve terrain types against Terraria's tile catalogs once per snapshot.
        Span<bool> terrain = stackalloc bool[TileID.Count];
        terrain.Clear();
        for (int i = 0; i < document.Tiles.Length; i++)
        {
            ref readonly var tile = ref document.Tiles[i];
            if (!tile.Flags.HasFlag(SchematicTileFlags.Active) || tile.Type >= terrain.Length || terrain[tile.Type] || covered?[i] == true) continue;
            if (TerrariaObjectRegistration.IsObject(tile.Type)) throw Incomplete(i % width, i / width);
            terrain[tile.Type] = true;
        }
    }

    private static SchematicChest CaptureChest(global::Terraria.Chest chest, SceneBounds bounds)
    {
        if (chest.maxItems is < SchematicLimits.DefaultChestCapacity or > SchematicLimits.MaxChestItems ||
            chest.maxItems > global::Terraria.Chest.AbsoluteMaxItemsWeCanEverReachInAChestForNow || chest.item.Length != chest.maxItems)
            throw new SchematicFormatException(GetText("Unsupported or inconsistent native chest capacity."));
        return new(chest.x - bounds.X, chest.y - bounds.Y, chest.name ?? "", chest.item.Select(Item).ToArray()) { Capacity = chest.maxItems };
    }

    private static SchematicTileEntity CaptureEntity(TileEntity entity, SceneBounds bounds)
    {
        int x = entity.Position.X - bounds.X, y = entity.Position.Y - bounds.Y;
        return entity switch
        {
            TETrainingDummy => new SchematicTrainingDummyTileEntity(x, y),
            TEItemFrame frame => new SchematicItemFrameTileEntity(x, y, Item(frame.item)),
            TEDeadCellsDisplayJar jar => new SchematicDisplayJar(x, y, Item(jar.item)),
            TEKiteAnchor kite => new SchematicLeashAnchor(x, y, true, kite.itemType),
            TECritterAnchor critter => new SchematicLeashAnchor(x, y, false, critter.itemType),
            TELogicSensor sensor => new SchematicLogicSensorTileEntity(x, y, (byte)sensor.logicCheck, sensor.On),
            TEDisplayDoll doll => new SchematicDisplayDollTileEntity(x, y, Items(doll._equip), Items(doll._dyes)),
            TEWeaponsRack rack => new SchematicWeaponsRackTileEntity(x, y, Item(rack.item)),
            TEHatRack rack => new SchematicHatRackTileEntity(x, y, Items(rack._items), Items(rack._dyes)),
            TEFoodPlatter platter => new SchematicFoodPlatterTileEntity(x, y, Item(platter.item)),
            TETeleportationPylon => new SchematicTeleportationPylonTileEntity(x, y),
            _ => throw new SchematicFormatException(GetText($"Tile entity {entity.GetType().Name} is not represented by .trschem v1."))
        };
    }

    private static SchematicItemStack[] Items(global::Terraria.Item[] items) => items.Select(Item).ToArray();
    private static SchematicItemStack Item(global::Terraria.Item? item) => item is { type: > 0, stack: > 0 }
        ? new(item.type, item.stack, item.prefix) : default;

    internal static SchematicTile ToSchematicTile(SceneTile tile)
    {
        bool half = tile.Flags.HasFlag(SceneTileFlags.HalfBlock);
        if (tile.Slope > 4 || half && tile.Slope != 0)
            throw new SchematicFormatException(GetText("This tile shape cannot be represented losslessly by .trschem v1."));
        SchematicTileFlags flags = (SchematicTileFlags)((ushort)tile.Flags & 31);
        if (tile.Flags.HasFlag(SceneTileFlags.Actuator)) flags |= SchematicTileFlags.Actuator;
        if (tile.Flags.HasFlag(SceneTileFlags.Inactive)) flags |= SchematicTileFlags.Inactive;
        if (tile.Flags.HasFlag(SceneTileFlags.FullbrightBlock)) flags |= SchematicTileFlags.FullbrightBlock;
        if (tile.Flags.HasFlag(SceneTileFlags.FullbrightWall)) flags |= SchematicTileFlags.FullbrightWall;
        if (tile.Flags.HasFlag(SceneTileFlags.InvisibleBlock)) flags |= SchematicTileFlags.InvisibleBlock;
        if (tile.Flags.HasFlag(SceneTileFlags.InvisibleWall)) flags |= SchematicTileFlags.InvisibleWall;
        return new(tile.TileType, tile.WallType, tile.FrameX, tile.FrameY, flags, tile.LiquidAmount, tile.TileColor,
            tile.WallColor, half ? (byte)1 : tile.Slope == 0 ? (byte)0 : (byte)(tile.Slope + 1), (SchematicLiquidKind)tile.LiquidKind);
    }
}
