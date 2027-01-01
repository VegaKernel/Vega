using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Terraria.ID;
using TerraRuntime.Schematics;
using Vega.Contracts.Runtime;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

/// <summary>Native materialization, replacing moving entities in the destination while preserving registered objects.</summary>
public sealed class TerrariaSchematicPlacement(IGameThreadDispatcher dispatcher, WorldId worldId, IRuntimeLifecycle? lifecycle = null)
{
    internal Func<int, int, int, int> SpawnNpc { get; init; } = static (x, y, type) =>
        global::Terraria.NPC.NewNPC(new EntitySource_DebugCommand(), x, y, type);

    public WorldSchematicPlacementResult Place(SchematicDocument document, SceneTileArea tiles, SceneBounds bounds)
    {
        dispatcher.AssertGameThread();
        if (global::Terraria.Main.gameMenu || global::Terraria.Main.tile is null ||
            lifecycle is not null && (lifecycle.CurrentStage < RuntimeLifecycleStage.WorldReady ||
                lifecycle.CurrentStage >= RuntimeLifecycleStage.Stopping))
            return new(WorldSchematicPlacementStatus.Unavailable, Error: GetText($"Placement requires a ready world: {worldId}."));
        if (!TerrariaWorldTileService.ValidateBounds(bounds, out string? error) ||
            bounds.Width != document.Width || bounds.Height != document.Height || tiles.Width != bounds.Width || tiles.Height != bounds.Height ||
            tiles.Tiles.Any(static tile => !TerrariaWorldTileService.IsValid(tile)))
            return Invalid(error ?? GetText("Schematic tile bounds or native tile fields are invalid."));

        bool Overlaps(int x, int y, int width, int height) => x < bounds.Right && y < bounds.Bottom &&
            x + width > bounds.X && y + height > bounds.Y;
        // Do not orphan native object registrations. Tile-entity footprints can extend beyond
        // their anchor; a four-tile halo conservatively excludes neighboring registered objects.
        if (global::Terraria.Main.chest.Any(chest => chest is not null && Overlaps(chest.x, chest.y, 3, 2)) ||
            global::Terraria.Main.sign.Any(sign => sign is not null && Overlaps(sign.x, sign.y, 2, 2)) ||
            TileEntity.ByPosition.Values.Any(entity => Overlaps(entity.Position.X, entity.Position.Y, 4, 4)))
            return Invalid(GetText("Destination contains registered native objects; choose an area without them."));

        var displaced = new TerrariaSchematicActors(bounds);
        bool[] occupied = displaced.OccupiedNpcSlots();
        if (document.Npcs.Length > occupied.Count(static active => !active) ||
            document.Npcs.Any(npc => npc.NpcType <= 0 || npc.NpcType >= NPCID.Count))
            return Invalid(GetText("Insufficient native NPC slots or unsupported NPC type."));
        TerrariaSchematicObjects objects;
        try { objects = TerrariaSchematicObjects.Prepare(document, tiles, bounds, displaced: displaced); }
        catch (SchematicFormatException ex) { return Invalid(ex.Message); }
        // Preserve the complete native cell payload on failure, including unrepresented header bits.
        var native = global::Terraria.Main.tile;
        var before = new PackedTile[checked(bounds.Width * bounds.Height)];
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
        {
            if (!NativeTileAccess.TryGet(native, bounds.X + x, bounds.Y + y, out var tile))
                return Invalid(GetText("Schematic destination contains an uninitialized native tile."));
            before[y * bounds.Width + x] = PackedTile.From(tile);
        }
        var created = new List<(int Slot, int Generation)>(document.Npcs.Length);
        try
        {
            displaced.Displace();
            ApplyTiles(tiles, bounds);
            objects.Apply();
            PlaceNpcs(document, bounds, occupied, created);
        }
        catch (Exception ex)
        {
            // Ordinary placement packets are deferred until success. Restore owned slots and
            // tiles on failure; arbitrary native callbacks and plugin side effects are not transactional.
            foreach (var (slot, generation) in created)
                if (global::Terraria.Main.npc[slot] is { } npc && npc.generation == generation) npc.active = false;
            Exception? rollbackError = objects.Rollback();
            try { displaced.Rollback(); }
            catch (Exception restoreError) { rollbackError ??= restoreError; }
            try
            {
                for (int y = 0; y < bounds.Height; y++)
                for (int x = 0; x < bounds.Width; x++)
                    before[y * bounds.Width + x].CopyTo(native[bounds.X + x, bounds.Y + y]);
            }
            catch (Exception tileRestoreError) { rollbackError ??= tileRestoreError; }
            return new(WorldSchematicPlacementStatus.Failed, Error: rollbackError is null ? ex.Message :
                GetText($"{ex.Message} Rollback was incomplete: {rollbackError.Message}"));
        }
        try
        {
            if (global::Terraria.Main.netMode == 2)
            {
                TerrariaWorldTileService.SyncSection(bounds, []);
                foreach (var (slot, generation) in created)
                    if (global::Terraria.Main.npc[slot] is { active: true } npc && npc.generation == generation)
                        global::Terraria.NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, slot);
                objects.SynchronizeWorldItems();
                displaced.SynchronizeRemovals();
            }
        }
        catch (Exception ex)
        {
            // The world edit has committed. Do not report failure and invite a duplicate paste.
            return new(WorldSchematicPlacementStatus.Applied, created.Count, GetText($"Schematic placed, but client synchronization failed: {ex.Message}"))
                { NpcsRemoved = displaced.NpcCount, WorldItemsRemoved = displaced.ItemCount };
        }
        string? warning = objects.OmittedItemPrefixes == 0 ? null :
            GetText($"Placed items without incompatible prefixes: {objects.OmittedItemPrefixes}.");
        return new(WorldSchematicPlacementStatus.Applied, created.Count, warning)
            { NpcsRemoved = displaced.NpcCount, WorldItemsRemoved = displaced.ItemCount };
    }

    private void PlaceNpcs(SchematicDocument document, SceneBounds bounds, bool[] occupied, List<(int Slot, int Generation)> created)
    {
        int slots = occupied.Length;
        foreach (var record in document.Npcs)
        {
            float x = bounds.X * 16f + record.X, y = bounds.Y * 16f + record.Y;
            int slot = SpawnNpc((int)x, (int)y, record.NpcType);
            if ((uint)slot >= (uint)slots || occupied[slot] || global::Terraria.Main.npc[slot] is not { active: true } npc)
                throw new InvalidOperationException(GetText("Native NPC allocation failed."));
            occupied[slot] = true;
            created.Add((slot, npc.generation));
            if (npc.type != record.NpcType || record.LifeOverride is int life && life > npc.lifeMax)
                throw new InvalidOperationException(GetText("Native NPC type or health does not match the schematic."));
            npc.position = new(x, y);
            npc.direction = record.Direction;
            npc.spriteDirection = record.SpriteDirection;
            if (record.Name is not null) npc.GivenName = record.Name;
            npc.homeless = record.Homeless;
            npc.homeTileX = record.Homeless ? 0 : bounds.X + record.HomeX;
            npc.homeTileY = record.Homeless ? 0 : bounds.Y + record.HomeY;
            if (record.LifeOverride is int overrideLife) npc.life = overrideLife;
            npc.netUpdate = true;
        }
    }

    private static void ApplyTiles(SceneTileArea area, SceneBounds bounds)
    {
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
            TerrariaWorldTileService.Apply(global::Terraria.Main.tile[bounds.X + x, bounds.Y + y], area[x, y]);
    }

    private static WorldSchematicPlacementResult Invalid(string error) => new(WorldSchematicPlacementStatus.Invalid, Error: error);
}
