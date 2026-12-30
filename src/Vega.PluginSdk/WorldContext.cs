using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Curated access to the world hosted by the current Vega process.</summary>
public interface IPluginWorld
{
    /// <summary>Subscriptions to World notifications and policies.</summary>
    IPluginWorldEvents Events { get; }

    /// <summary>Gets the identifier of the world hosted by this process.</summary>
    WorldId Current { get; }
    /// <summary>Copies active projectiles into caller storage on the game thread. Returns the total number active,
    /// even when the destination is too small. Only the first min(total, destination.Length) entries are written.
    /// Use from a world event or Tasks.Post. No live Terraria references are retained.</summary>
    int CopyProjectiles(Span<WorldProjectileSnapshot> destination);
    /// <summary>Spawn one server projectile on the game thread. Position and velocity use pixels.</summary>
    bool SpawnProjectile(int type, PlayerPosition position, WorldVelocity velocity, int damage = 0, float knockback = 0);
    /// <summary>Drop a validated item at a pixel position on the game thread.</summary>
    bool DropItem(PlayerPosition position, int type, int stack = 1, int prefix = 0, Vega.Contracts.Items.CustomWorldItemStats? stats = null);
    /// <summary>Invalidate the intersecting tile sections for the exact session. Call on the game thread.</summary>
    bool ResetSections(PluginPlayer player, SceneBounds area);
    /// <summary>Reads and changes the hosted world's environment.</summary>
    IPluginWorldEnvironment Environment { get; }
    /// <summary>Read-only tile, wall, item and paint definitions. Use Tasks.WhenReady at startup.
    /// Reads after readiness share the same snapshot and require no game-thread dispatch.</summary>
    WorldMaterialCatalog Materials { get; }
    /// <summary>Captures and edits tiles in the hosted world.</summary>
    IPluginWorldTiles Tiles { get; }
    /// <summary>Samples the native map palette cooperatively, without exposing mutable Terraria tiles.</summary>
    IPluginWorldMap Map { get; }
    /// <summary>Reads and conditionally edits native world chests.</summary>
    IPluginWorldChests Chests { get; }
    /// <summary>Creates and controls NPCs in the hosted world.</summary>
    IPluginWorldNpcs Npcs { get; }
    /// <summary>Creates plugin-owned native server players, without a network client.</summary>
    IPluginWorldBots Bots { get; }
    /// <summary>Creates plugin-owned scenes and manages their visibility.</summary>
    IPluginWorldScenes Scenes { get; }
    /// <summary>Captures and places world schematics through the host.</summary>
    IPluginWorldSchematics Schematics { get; }
    /// <summary>Creates virtual tile providers and visibility layers for this world.</summary>
    IPluginFakeProvider FakeProvider { get; }
    /// <summary>Reads protected regions and requests audited region changes.</summary>
    IPluginRegions Regions { get; }
}

/// <summary>Bounded, cooperative export of world map pixels. Encode images outside the game thread.</summary>
public interface IPluginWorldMap
{
    /// <summary>Captures up to 65,536 tiles in RGB24 row-major order, sampling across game ticks. Null if unavailable or the world changes. Multiple pages are a live view, not an atomic snapshot.</summary>
    ValueTask<WorldMapColorSnapshot?> CaptureAsync(SceneBounds bounds, CancellationToken cancellationToken = default);
}

/// <summary>Detached region snapshots and audited optimistic mutations in the hosted world only.</summary>
public interface IPluginRegions
{
    /// <summary>Subscriptions to Region notifications and policies.</summary>
    IPluginRegionEvents Events { get; }

    /// <summary>Create a plugin-owned set of local enemy, spawn, framing and item rules.</summary>
    IRegionEnvironment CreateEnvironment();

    /// <summary>Reports whether region access is available for this world.</summary>
    bool IsAvailable { get; }
    /// <summary>Lists detached snapshots of regions in the hosted world.</summary>
    IReadOnlyList<RegionSnapshot> Snapshot();
    /// <summary>Returns the region with this exact name in the hosted world, ignoring case and surrounding whitespace, or null.</summary>
    RegionSnapshot? FindByName(string name);
    /// <summary>Returns a detached snapshot by stable region ID in the hosted world, or null if absent.</summary>
    RegionSnapshot? FindById(int id);
    /// <summary>Returns the highest-precedence region containing the specified tile, if any.</summary>
    RegionSnapshot? FindTop(int tileX, int tileY);
    /// <summary>Returns detached regions covering the tile, ordered by highest priority, smallest area and then lowest ID.</summary>
    IReadOnlyList<RegionSnapshot> FindContaining(int tileX, int tileY);
    /// <summary>Checks this session's build permission, world, spawn and region protection at one tile.
    /// This preview runs no plugin callbacks. Player-authorized edits check again and can still be vetoed.</summary>
    ValueTask<bool> CanBuildAsync(PluginPlayer player, int tileX, int tileY, CancellationToken cancellationToken = default) =>
        CanBuildAsync(player, new SceneBounds(tileX, tileY, 1, 1), cancellationToken);
    /// <summary>Checks built-in build permission and protection across the entire tile rectangle for this exact session.
    /// Returns false for stale sessions, invalid bounds or unavailable authorization. This preview runs no plugin callbacks.
    /// Use a player-authorized edit such as <see cref="IPluginWorldTiles.ReplaceSectionAsync"/> to recheck at commit.</summary>
    ValueTask<bool> CanBuildAsync(PluginPlayer player, SceneBounds bounds, CancellationToken cancellationToken = default);
    /// <summary>Creates a protected region using current-world bounds. The host supplies the audit actor.</summary>
    ValueTask<RegionMutationResult> CreateAsync(string name, int x, int y, int width, int height, int priority = 0,
        string? owner = null, CancellationToken cancellationToken = default);
    /// <summary>Creates a region only on vacant land. The database checks for overlap in the same transaction.
    /// Sharing an edge is allowed. An intersection returns region.overlap.</summary>
    ValueTask<RegionMutationResult> CreateExclusiveAsync(string name, int x, int y, int width, int height, int priority = 0,
        string? owner = null, CancellationToken cancellationToken = default);
    /// <summary>Pass the observed region including its stable ID and revision. Obtain a fresh snapshot on conflict.</summary>
    ValueTask<RegionMutationResult> UpdateAsync(RegionSnapshot expected, RegionUpdate update, CancellationToken cancellationToken = default);
    /// <summary>Renames the region if its identity and revision still match the observed snapshot.</summary>
    ValueTask<RegionMutationResult> RenameAsync(RegionSnapshot expected, string newName, CancellationToken cancellationToken = default);
    /// <summary>Grants or removes region access for the given subject using the observed revision.</summary>
    ValueTask<RegionMutationResult> SetAccessAsync(RegionSnapshot expected, RegionAccessKind kind, string subject, bool enabled,
        CancellationToken cancellationToken = default);
    /// <summary>Deletes the region if it still matches the observed snapshot.</summary>
    ValueTask<RegionMutationResult> DeleteAsync(RegionSnapshot expected, CancellationToken cancellationToken = default);
}

/// <summary>Reads and updates the hosted world's time, weather and native events.</summary>
public interface IPluginWorldEnvironment
{
    /// <summary>Saved world bestiary count. Null for unknown credit IDs or an unavailable world.</summary>
    ValueTask<int?> GetBestiaryKillCountAsync(int npcNetId, CancellationToken cancellationToken = default);
    /// <summary>Captures the current world environment on the game thread.</summary>
    ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests the specified changes to the world environment.</summary>
    ValueTask<WorldEnvironmentMutationResult> PatchAsync(
        WorldEnvironmentPatch patch,
        CancellationToken cancellationToken = default);
}

/// <summary>Captures world tile areas and applies conditional tile edits.</summary>
public interface IPluginWorldTiles
{
    /// <summary>Subscriptions to Tile notifications and policies.</summary>
    IPluginTileEvents Events { get; }

    /// <summary>Repair object registrations in at most 16,384 tiles after rechecking this player's session,
    /// build rights and tile policies. Skips partial, occupied and ambiguous objects. No tiles are rewritten.</summary>
    ValueTask<WorldObjectRepairResult> RepairObjectsAsync(PlayerSnapshot editor, SceneBounds bounds,
        WorldObjectRepairMode mode, WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default);
    /// <summary>Repair registrations as the trusted server without a player policy check.
    /// For player commands always use <see cref="RepairObjectsAsync"/>.</summary>
    ValueTask<WorldObjectRepairResult> RepairObjectsAsServerAsync(SceneBounds bounds, WorldObjectRepairMode mode,
        WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default);

    /// <summary>Place a platform, vine or minecart track at the empty center of an exact 3x3 snapshot, including native framing.</summary>
    ValueTask<WorldTileMutationResult> PlaceStyledTileAsync(PlayerSnapshot editor, WorldTileAreaSnapshot expected,
        int tileType, int style = 0, CancellationToken token = default);
    /// <summary>Capture tiles and complete native object registrations for a bounded live clipboard.</summary>
    ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(SceneBounds bounds, CancellationToken token = default);
    /// <summary>Checks the editor session, permissions and exact destination before one atomic edit.
    /// Optional placements use local coordinates, empty centers and a one-cell framing border inside the image.
    /// The receipt includes the final native frames. Use ReverseSectionAsync to undo the entire edit.</summary>
    ValueTask<WorldSectionEditResult> ReplaceSectionAsync(PlayerSnapshot editor, WorldSectionSnapshot expected, WorldSectionImage replacement,
        CancellationToken token = default, IReadOnlyList<WorldTilePlacement>? placements = null);
    /// <summary>Applies an exact section edit under the plugin's own authority. Only for trusted server operations.
    /// No player permission or tile policy runs. Never use as a fallback for failed or disconnected player commands.</summary>
    ValueTask<WorldSectionEditResult> ReplaceSectionAsServerAsync(WorldSectionSnapshot expected, WorldSectionImage replacement,
        CancellationToken token = default, IReadOnlyList<WorldTilePlacement>? placements = null);

    /// <summary>Atomically undo or redo recorded ordinary cells after testing their contents and persistent world identity.
    /// Cells in the rectangle outside the change list retain their current values.</summary>
    ValueTask<WorldTileMutationResult> ReplayTilesAsync(WorldTileJournalEdit edit, bool undo,
        CancellationToken cancellationToken = default);

    /// <summary>Restores a complete observed native object if its current registration and footprint
    /// still match. Choose undo for After to Before, or false for redo. Valid across loads of the same file.</summary>
    ValueTask<WorldObjectReplayResult> ReplayObjectAsync(WorldObjectEdit edit, bool undo, CancellationToken token = default);

    /// <summary>Captures a detached tile snapshot for the given world rectangle when available.</summary>
    ValueTask<WorldTileAreaSnapshot?> CaptureAsync(
        SceneBounds bounds,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the observed tile area only if the expected snapshot is still current.</summary>
    ValueTask<WorldTileMutationResult> ReplaceAsync(
        WorldTileAreaSnapshot expected,
        SceneTileArea replacement,
        CancellationToken cancellationToken = default);

    /// <summary>Inverts a successful edit only if its exact after-snapshot is still current. Invert the resulting
    /// receipt again for redo. No implicit history is retained by the host.</summary>
    ValueTask<WorldTileMutationResult> UndoAsync(WorldTileMutationResult edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (!edit.IsSuccess || edit.Before is not { } before || edit.After is not { } after ||
            before.WorldId != after.WorldId || before.Bounds != after.Bounds || before.WorldInstanceId != after.WorldInstanceId)
            return ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.invalid_receipt"));
        return ReplaceAsync(after, before.Tiles, cancellationToken);
    }
}

/// <summary>Reads and conditionally edits native chests in the hosted world.</summary>
public interface IPluginWorldChests
{
    /// <summary>Opt the hosted world into shared loot for this activation. In non-SSC worlds,
    /// players can take client-side copies from the same unlocked, accessible chest concurrently.
    /// Source edits and nearby stacking are refused. With SSC, shared access is refused.
    /// Use only on dedicated giveaway worlds. This does not grant build or inventory permissions.</summary>
    void EnableSharedLoot();
    /// <summary>Finds a registered canonical chest covering the specified tile, without copying its items.</summary>
    ValueTask<ChestSearchMatch?> FindAtAsync(int x, int y, CancellationToken cancellationToken = default);
    /// <summary>Searches canonical chests by name, area or contained item type. Results are bounded and detached.</summary>
    ValueTask<ChestSearchPage?> SearchAsync(ChestSearchQuery query, CancellationToken cancellationToken = default);
    /// <summary>Creates and initializes a native chest at a free top-left tile location using vanilla placement rules. Intended for trusted server/plugin operations.</summary>
    ValueTask<ChestMutationResult> PlaceAsync(ChestPlacementRequest request, CancellationToken cancellationToken = default);
    /// <summary>Captures contents, name, tile type and style together at the container's top-left tile.
    /// A registration with no recognized tile frame has null type and style.</summary>
    ValueTask<ChestSnapshot?> CaptureAsync(
        int x,
        int y,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the observed chest's contents and optionally its name if the snapshot still matches.</summary>
    ValueTask<ChestMutationResult> ReplaceAsync(
        ChestSnapshot expected,
        IReadOnlyList<ChestItemSnapshot> items,
        string? name = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Creates native NPCs and manages plugin-owned NPC actors.</summary>
public interface IPluginWorldNpcs
{
    /// <summary>Subscriptions to Npc notifications and policies.</summary>
    IPluginNpcEvents Events { get; }

    /// <summary>Finds native NPC types by numeric ID or name, returning matching detached catalog entries.</summary>
    ValueTask<IReadOnlyList<NpcTypeDefinition>> FindTypesAsync(string query, CancellationToken cancellationToken = default);
    /// <summary>Reads Terraria's recent recorded boss damage attempts for this hosted world.</summary>
    ValueTask<BossDamageHistorySnapshot?> GetBossDamageHistoryAsync(CancellationToken cancellationToken = default);
    /// <summary>Creates a plugin-owned NPC actor using the supplied definition and spawn position.</summary>
    ValueTask<PluginNpcActorResult> CreateActorAsync(NpcActorDefinition definition, PlayerPosition position,
        CancellationToken cancellationToken = default);
    /// <summary>Lists snapshots of NPCs in the hosted world.</summary>
    ValueTask<IReadOnlyList<NpcSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the NPC identified by the observed handle if it still exists.</summary>
    ValueTask<NpcSnapshot?> CaptureAsync(
        NpcHandle handle,
        CancellationToken cancellationToken = default);

    /// <summary>Requests a native NPC spawn at the supplied position. An optional target must be the exact observed player session.</summary>
    ValueTask<NpcOperationResult> SpawnAsync(
        int type,
        PlayerPosition position,
        PluginPlayer? target = null,
        CancellationToken cancellationToken = default);

    /// <summary>Spawn an NPC with explicit health or difficulty. Bosses cannot be customized.</summary>
    ValueTask<NpcOperationResult> SpawnAsync(
        int type,
        PlayerPosition position,
        NpcSpawnStats stats,
        CancellationToken cancellationToken = default);

    /// <summary>Moves the NPC identified by the handle to the requested position.</summary>
    ValueTask<NpcOperationResult> TeleportAsync(
        NpcHandle expected,
        PlayerPosition position,
        CancellationToken cancellationToken = default);

    /// <summary>Requests removal of the NPC identified by the handle.</summary>
    ValueTask<NpcOperationResult> DespawnAsync(
        NpcHandle expected,
        CancellationToken cancellationToken = default);
}

/// <summary>Owns and projects scenes for observers in the hosted world.</summary>
public interface IPluginWorldScenes
{
    /// <summary>Create a session-bound presentation for individual clients' time, weather and backgrounds.
    /// Retain it for this activation. Vega restores native visuals on plugin unload.</summary>
    IWorldScenePresentation CreatePresentation();

    /// <summary>Creates a plugin-owned scene which is automatically detached on plugin unload.</summary>
    ISceneLease Create(string name);
}

/// <summary>Captures and places schematic data in the hosted world.</summary>
public interface IPluginWorldSchematics
{
    /// <summary>Converts a legacy WorldEdit 3.0 or 4.0 clipboard to a detached .trschem file on a worker.
    /// Keep the input unchanged until completion. Invalid or unsupported input is rejected.</summary>
    ValueTask<byte[]> ImportWorldEditAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    /// <summary>Decode a .trschem or WorldEdit 3/4 clipboard into the detached image accepted by Tiles.ReplaceSectionAsync.</summary>
    ValueTask<WorldSectionImage> ReadClipboardAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    /// <summary>Captures current world data and encodes the portable schematic format outside the game thread.</summary>
    ValueTask<WorldSchematicCaptureResult> CaptureAsync(SceneBounds bounds, CancellationToken cancellationToken = default);
    /// <summary>Capture a reusable .trschem template with tiles and registered objects,
    /// excluding NPCs and loose items even if they are inside the area during capture.</summary>
    ValueTask<WorldSchematicCaptureResult> CaptureStaticAsync(SceneBounds bounds, CancellationToken cancellationToken = default);
    /// <summary>Materializes supported records, replacing NPCs and dropped items that overlap the destination. Registered native objects must not overlap it. This trusted operation does not authorize a player edit.</summary>
    ValueTask<WorldSchematicPlacementResult> PlaceAsync(ReadOnlyMemory<byte> data, int x, int y, CancellationToken cancellationToken = default);
    /// <summary>Checks the editor's current session, build protection, regions and world-edit policies before native placement. Existing NPCs and dropped items overlapping the destination are replaced; failures restore the displaced entities.</summary>
    ValueTask<WorldSchematicPlacementResult> PlaceAsync(PlayerSnapshot editor, ReadOnlyMemory<byte> data, int x, int y, CancellationToken cancellationToken = default);
}

/// <summary>Reads player inventory snapshots and conditionally replaces slots.</summary>
internal interface IPluginPlayerInventory
{
    ValueTask<IInventoryPreview?> PreviewInventoryAsync(PlayerSnapshot viewer, IReadOnlyList<InventoryItemSnapshot> items,
        int currentLoadout, bool editable, CancellationToken cancellationToken);

    ValueTask<InventoryMutationResult> RefillAsync(PlayerInventorySnapshot expected, bool all, CancellationToken cancellationToken);

    /// <summary>Captures an inventory snapshot for the player in the specified slot.</summary>
    ValueTask<PlayerInventorySnapshot?> CaptureAsync(
        PlayerId playerId,
        CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main);

    /// <summary>Capture only the originally observed player session.</summary>
    ValueTask<PlayerInventorySnapshot?> CaptureAsync(PlayerSnapshot player, CancellationToken cancellationToken = default,
        InventoryScope scope = InventoryScope.Main);

    /// <summary>Applies one all-or-nothing batch to the observed live inventory.</summary>
    ValueTask<InventoryMutationResult> ReplaceSlotsAsync(PlayerInventorySnapshot expected,
        IReadOnlyList<InventorySlotReplacement> replacements, CancellationToken cancellationToken = default);
}
