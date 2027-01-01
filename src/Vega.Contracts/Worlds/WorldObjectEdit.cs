using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Detached persistent state at one object footprint. Registration is host-encoded and may
/// be stored verbatim by a plugin. A null registration describes the footprint after removal or before placement.</summary>
public sealed record WorldObjectImage(SceneTileArea Tiles, string? Registration);

public sealed record WorldObjectEdit(WorldId WorldId, Guid WorldFileId, SceneBounds Bounds,
    WorldObjectImage Before, WorldObjectImage After);

public sealed record WorldObjectReplayResult(WorldTileMutationStatus Status, string? ErrorCode = null);

/// <summary>Only changes object registrations. Neither operation changes the underlying tiles.</summary>
public enum WorldObjectRepairMode
{
    /// <summary>Register complete, unregistered objects with empty contents.</summary>
    RegisterMissing,
    /// <summary>Forget empty, unused registrations whose original tiles are entirely absent.</summary>
    RemoveEmptyOrphans
}

/// <summary>Object types eligible for repair. Chest includes dressers.</summary>
public enum WorldObjectKind
{
    Sign, Chest, ItemFrame, LogicSensor, TargetDummy, WeaponRack, Pylon, DisplayDoll, HatRack, FoodPlatter,
    All = 255
}

/// <summary>Counts of repaired and ineligible candidates. Existing healthy objects are not counted.
/// A repair cannot issue an undo receipt for a previously invalid section.</summary>
public sealed record WorldObjectRepairResult(WorldTileMutationStatus Status, int Changed = 0, int Skipped = 0, string? ErrorCode = null);

/// <summary>Complete registered-object footprint in clipboard-local tile coordinates.</summary>
public sealed record WorldSectionObject(SceneBounds Bounds, string Registration)
{
    /// <summary>True when the captured object is an unnamed, empty container or a sign with no text.
    /// A read hint only. Mutations verify the actual registration and reject objects in use.</summary>
    public bool IsEmptyContainerOrSign { get; init; }
}
public sealed record WorldSectionImage(SceneTileArea Tiles, IReadOnlyList<WorldSectionObject> Objects)
{
    /// <summary>Legacy item prefixes omitted when projecting a schematic into native objects.</summary>
    public int OmittedItemPrefixes { get; init; }
}
public sealed record WorldSectionSnapshot(WorldId WorldId, Guid InstanceId, long Revision, SceneBounds Bounds, WorldSectionImage Image);
public sealed record WorldSectionEditResult(WorldTileMutationStatus Status, WorldSectionSnapshot? Before = null,
    WorldSectionSnapshot? After = null, string? ErrorCode = null);
