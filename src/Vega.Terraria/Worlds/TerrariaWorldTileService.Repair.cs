using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Chest = Terraria.Chest;
using Main = Terraria.Main;
using Sign = Terraria.Sign;
using Kind = Vega.Contracts.Worlds.WorldObjectKind;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldTileService
{
    public ValueTask<WorldObjectRepairResult> RepairObjectsAsync(PlayerSnapshot editor, SceneBounds bounds,
        WorldObjectRepairMode mode, Kind kind = Kind.All, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        return RepairAsync(editor, bounds, mode, kind, token);
    }

    public ValueTask<WorldObjectRepairResult> RepairObjectsAsServerAsync(SceneBounds bounds, WorldObjectRepairMode mode,
        Kind kind = Kind.All, CancellationToken token = default) => RepairAsync(null, bounds, mode, kind, token);

    private ValueTask<WorldObjectRepairResult> RepairAsync(PlayerSnapshot? editor, SceneBounds bounds,
        WorldObjectRepairMode mode, Kind kind, CancellationToken token) =>
        DispatchAsync("world.objects.repair", () =>
        {
            dispatcher.AssertGameThread();
            if (editingSection) return new WorldObjectRepairResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.busy");
            if (!Enum.IsDefined(mode) || !Enum.IsDefined(kind) || !TryObserveWorld() || !ValidateBounds(bounds, out _) ||
                (long)bounds.Width * bounds.Height > WorldTileOperationLimits.MaximumJournalArea)
                return new WorldObjectRepairResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.invalid_area");
            editingSection = true;
            try
            {
                if (editor is not null && !CanEditSection(editor, bounds))
                    return new WorldObjectRepairResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.build_denied");
                return RepairRegistrations(bounds, mode, kind);
            }
            finally { editingSection = false; }
        }, token, new WorldObjectRepairResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"),
            new WorldObjectRepairResult(WorldTileMutationStatus.Cancelled));

    // Called synchronously after WLD/cache load and before network admission. No clients
    // need a tile broadcast and no editor history may refer to this world instance yet.
    internal static WorldObjectRepairResult RestoreMissingContainersOnLoad() =>
        RepairRegistrations(new(0, 0, Main.maxTilesX, Main.maxTilesY),
            WorldObjectRepairMode.RegisterMissing, Kind.Chest, onLoad: true);

    // Some legacy announcement boxes store the text on the lower sign row and
    // empty registrations on other cells. Terraria reads only the top left.
    internal static int RestoreLegacySignsOnLoad()
    {
        var groups = new Dictionary<(int X, int Y), List<int>>();
        for (int i = 0; i < Main.sign.Length; i++)
        {
            if (Main.sign[i] is not { } s || (uint)s.x >= Main.maxTilesX || (uint)s.y >= Main.maxTilesY ||
                !NativeTileAccess.TryGet(Main.tile, s.x, s.y, out var tile) || !tile.active() ||
                tile.type is not (TileID.Signs or TileID.AnnouncementBox) ||
                tile.frameX < 0 || tile.frameY is not (0 or 18)) continue;
            int x = s.x - tile.frameX / 18 % 2, y = s.y - tile.frameY / 18;
            if (x < 0 || y < 0 || x + 1 >= Main.maxTilesX || y + 1 >= Main.maxTilesY ||
                !NativeTileAccess.TryGet(Main.tile, x, y, out var anchor) || anchor.type != TileID.AnnouncementBox ||
                anchor.frameX < 0 || anchor.frameX % 36 != 0 ||
                !Part(x, y, TileID.AnnouncementBox, anchor.frameX, 0) ||
                !Part(x + 1, y, TileID.AnnouncementBox, anchor.frameX + 18, 0) ||
                !Part(x, y + 1, TileID.Signs, anchor.frameX, 18) ||
                !Part(x + 1, y + 1, TileID.Signs, anchor.frameX + 18, 18)) continue;
            if (!groups.TryGetValue((x, y), out var slots)) groups[(x, y)] = slots = [];
            slots.Add(i);
        }
        int changed = 0;
        foreach (var ((x, y), slots) in groups)
        {
            var texts = slots.Select(i => Main.sign[i].text).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToArray();
            if (texts.Length > 1) continue;
            var first = Main.sign[slots[0]];
            if (slots.Count == 1 && first.x == x && first.y == y) continue;
            first.x = x;
            first.y = y;
            first.text = texts.FirstOrDefault() ?? "";
            foreach (int slot in slots.Skip(1)) Main.sign[slot] = null!;
            changed++;
        }
        return changed;

        static bool Part(int x, int y, ushort type, int fx, int fy) =>
            NativeTileAccess.TryGet(Main.tile, x, y, out var tile) && tile.active() &&
            tile.type == type && tile.frameX == fx && tile.frameY == fy;
    }

    private static WorldObjectRepairResult RepairRegistrations(SceneBounds area, WorldObjectRepairMode mode, Kind kind,
        bool onLoad = false)
    {
        bool create = mode == WorldObjectRepairMode.RegisterMissing;
        var changes = new List<(SceneBounds Bounds, ushort Type, TerrariaObjectRegistration Object)>();
        int skipped = 0;
        try
        {
            var anchors = IndexRegistrations(area);
            if (create)
            {
                int chestSlot = 0, signSlot = 0;
                // TileMap stores adjacent Y coordinates contiguously.
                var grid = Main.tile;
                for (int x = area.X; x < area.Right; x++)
                for (int y = area.Y; y < area.Bottom; y++)
                {
                    if (!NativeTileAccess.TryGet(grid, x, y, out var tile) ||
                        (kind == Kind.Chest && tile.type is not (TileID.Containers or TileID.Containers2 or TileID.Dressers)) ||
                        !tile.active() || RepairKind(tile.type) is not { } candidate || kind != Kind.All && candidate != kind ||
                        anchors.ContainsKey((x, y))) continue;
                    if (!TerrariaObjectHistory.TryFootprint(x, y, out var footprint)) { skipped++; continue; }
                    if (footprint.X != x || footprint.Y != y) continue;
                    if (footprint != ObjectBounds(x, y, tile.type) || !area.Contains(footprint.Right - 1, footprint.Bottom - 1) ||
                        !TerrariaObjectHistory.ValidFootprint(footprint, true) || !SafeFootprint(footprint, anchors, true) ||
                        EmptyRegistration(candidate, x, y, ref chestSlot, ref signSlot) is not { } registration)
                    { skipped++; continue; }
                    changes.Add((footprint, tile.type, registration));
                    registration.Install();
                }
            }
            else
            {
                foreach (var ((x, y), (type, registration)) in anchors)
                {
                    if (RepairKind(type) is not { } candidate || kind != Kind.All && candidate != kind || Main.tile[x, y].active()) continue;
                    var footprint = ObjectBounds(x, y, type);
                    if (!area.Contains(footprint.Right - 1, footprint.Bottom - 1) ||
                        registration is not { Installed: true, IsBusy: false, IsEmptyOrphan: true } ||
                        !SafeFootprint(footprint, anchors, false))
                    { skipped++; continue; }
                    changes.Add((footprint, type, registration));
                    registration.Remove();
                }
            }
        }
        catch (Exception)
        {
            for (int i = changes.Count - 1; i >= 0; i--)
            {
                var registration = changes[i].Object;
                if (create && registration.Installed) registration.Remove();
                if (!create && !registration.Installed) registration.RestoreOrphan();
            }
            return new(WorldTileMutationStatus.Failed, ErrorCode: "world.objects.apply_failed");
        }
        if (!onLoad && changes.Count > 0 && Main.netMode == 2)
        {
            int left = area.Right, top = area.Bottom, right = area.X, bottom = area.Y;
            foreach (var (bounds, _, _) in changes)
            {
                left = Math.Min(left, bounds.X);
                top = Math.Min(top, bounds.Y);
                right = Math.Max(right, bounds.Right);
                bottom = Math.Max(bottom, bounds.Bottom);
            }
            try { SyncSection(new(left, top, right - left, bottom - top), create ? [] : changes); }
            catch (Exception) { return new(WorldTileMutationStatus.Applied, changes.Count, skipped, "world.sections.broadcast_failed"); }
        }
        return new(WorldTileMutationStatus.Applied, changes.Count, skipped);
    }

    // Read each slot registry once. Duplicate anchors and inconsistent indexes cannot be repaired safely.
    private static Dictionary<(int X, int Y), (ushort Type, TerrariaObjectRegistration? Object)> IndexRegistrations(SceneBounds area)
    {
        var result = new Dictionary<(int, int), (ushort, TerrariaObjectRegistration?)>();
        void Add(int x, int y, ushort type, TerrariaObjectRegistration registration)
        {
            if (!result.TryAdd((x, y), (type, registration))) result[(x, y)] = (type, null);
        }
        for (int i = 0; i < Main.chest.Length; i++)
        {
            if (Main.chest[i] is not { } chest || !area.Contains(chest.x, chest.y)) continue;
            // An orphaned container may have been a dresser. Reserve the wider footprint if the tile type was lost.
            ushort type = Main.tile[chest.x, chest.y].type;
            Add(chest.x, chest.y, type is TileID.Containers or TileID.Containers2 ? type : TileID.Dressers, new(i, chest: chest));
        }
        for (int i = 0; i < Main.sign.Length; i++)
            if (Main.sign[i] is { } sign && area.Contains(sign.x, sign.y))
                Add(sign.x, sign.y, TileID.Signs, new(i, sign: sign));
        foreach (var (id, entity) in TileEntity.ByID)
        {
            var p = entity.Position;
            if (!area.Contains(p.X, p.Y)) continue;
            ushort type = entity switch
            {
                TEItemFrame => TileID.ItemFrame, TELogicSensor => TileID.LogicSensor,
                TETrainingDummy => TileID.TargetDummy, TEWeaponsRack => TileID.WeaponsRack2,
                TETeleportationPylon => TileID.TeleportationPylon, TEDisplayDoll => TileID.DisplayDoll,
                TEHatRack => TileID.HatRack, TEFoodPlatter => TileID.FoodPlatter, _ => 0
            };
            Add(p.X, p.Y, id == entity.ID ? type : (ushort)0, new(id, entity: entity));
        }
        return result;
    }

    private static bool SafeFootprint(SceneBounds area,
        Dictionary<(int X, int Y), (ushort Type, TerrariaObjectRegistration? Object)> anchors, bool create)
    {
        var origin = Main.tile[area.X, area.Y];
        if (create && (origin.frameX % (18 * area.Width) != 0 || origin.frameY % (18 * area.Height) != 0))
            return false;
        for (int y = area.Y; y < area.Bottom; y++)
        for (int x = area.X; x < area.Right; x++)
        {
            if (!create && x == area.X && y == area.Y) continue;
            if (anchors.ContainsKey((x, y)) || Chest._chestsByCoords.ContainsKey(new(x, y)) ||
                TileEntity.ByPosition.ContainsKey(new(x, y))) return false;
            var cell = Main.tile[x, y];
            if (!create && cell.active()) return false;
            if (create && (cell.frameX < 0 || cell.frameY < 0 ||
                cell.frameX != origin.frameX + 18 * (x - area.X) || cell.frameY != origin.frameY + 18 * (y - area.Y))) return false;
        }
        return true;
    }

    private static Kind? RepairKind(ushort type) => type switch
    {
        TileID.Signs or TileID.Tombstones or TileID.AnnouncementBox => Kind.Sign,
        TileID.Containers or TileID.Containers2 or TileID.Dressers => Kind.Chest,
        TileID.ItemFrame => Kind.ItemFrame, TileID.LogicSensor => Kind.LogicSensor,
        TileID.TargetDummy => Kind.TargetDummy, TileID.WeaponsRack2 => Kind.WeaponRack,
        TileID.TeleportationPylon => Kind.Pylon, TileID.DisplayDoll => Kind.DisplayDoll,
        TileID.HatRack => Kind.HatRack, TileID.FoodPlatter => Kind.FoodPlatter, _ => null
    };

    private static SceneBounds ObjectBounds(int x, int y, ushort type) => type switch
    {
        TileID.LogicSensor or TileID.FoodPlatter => new(x, y, 1, 1),
        TileID.Dressers => new(x, y, 3, 2),
        TileID.TargetDummy or TileID.DisplayDoll => new(x, y, 2, 3),
        TileID.WeaponsRack2 => new(x, y, 3, 3),
        TileID.TeleportationPylon or TileID.HatRack => new(x, y, 3, 4),
        _ => new(x, y, 2, 2)
    };

    private static TerrariaObjectRegistration? EmptyRegistration(Kind kind, int x, int y, ref int chestSlot, ref int signSlot)
    {
        if (kind == Kind.Chest)
        {
            while (chestSlot < Main.chest.Length && (Main.chest[chestSlot] is not null || IsOpen(chestSlot, true))) chestSlot++;
            if (chestSlot == Main.chest.Length) return null;
            var chest = new Chest(chestSlot, x, y, false, Chest.DefaultMaxItems);
            chest.FillWithEmptyInstances();
            return new(chestSlot++, chest: chest);
        }
        if (kind == Kind.Sign)
        {
            while (signSlot < Main.sign.Length && (Main.sign[signSlot] is not null || IsOpen(signSlot, false))) signSlot++;
            if (signSlot == Main.sign.Length) return null;
            return new(signSlot++, sign: new Sign { x = x, y = y, text = string.Empty });
        }
        byte type = kind switch
        {
            Kind.ItemFrame => TEItemFrame.EntityTypeID, Kind.LogicSensor => TELogicSensor.EntityTypeID,
            Kind.TargetDummy => TETrainingDummy.EntityTypeID, Kind.WeaponRack => TEWeaponsRack.EntityTypeID,
            Kind.Pylon => TETeleportationPylon.EntityTypeID, Kind.DisplayDoll => TEDisplayDoll.EntityTypeID,
            Kind.HatRack => TEHatRack.EntityTypeID, Kind.FoodPlatter => TEFoodPlatter.EntityTypeID,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (TileEntity.ByID.ContainsKey(TileEntity.TileEntitiesNextID)) return null;
        var entity = TileEntity.manager.GenerateInstance(type);
        entity.type = type;
        entity.Position = new(x, y);
        var tile = Main.tile[x, y];
        if (!entity.IsTileValidForEntity(x, y)) return null;
        if (entity is TELogicSensor sensor)
        {
            if (tile.frameX is not (0 or 18) || tile.frameY % 18 != 0 || tile.frameY / 18 > 6) return null;
            sensor.logicCheck = (TELogicSensor.LogicCheckType)(tile.frameY / 18 + 1);
            sensor.On = tile.frameX == 18;
        }
        if (entity is TETeleportationPylon pylon && (tile.frameX / 54 >= (int)TeleportPylonType.Count ||
            !pylon.TryGetPylonType(out var style) || TileEntity.ByPosition.Values.OfType<TETeleportationPylon>()
                .Any(p => p.TryGetPylonType(out var existing) && style == existing))) return null;
        return new(-1, entity: entity);
    }

    private static bool IsOpen(int slot, bool chest)
    {
        foreach (var player in Main.player)
            if (player is { active: true } && (chest ? player.chest : player.sign) == slot) return true;
        return false;
    }
}
