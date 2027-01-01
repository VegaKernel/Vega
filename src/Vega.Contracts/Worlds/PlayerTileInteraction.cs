using Vega.Contracts.Players;
using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Requested gameplay operation, not a packet identifier or a committed tile change.</summary>
public enum TileInteractionKind
{
    Tile, ObjectPlacement, Door, Paint, Sign, Container, Liquid, TileEntity, Wiring, Other
}

/// <summary>A missing build permission has already blocked this tile request.
/// A policy can suppress the chat warning only. The rejection and tile correction still apply.</summary>
public readonly record struct BuildPermissionWarning(PlayerTileInteractionEvent Interaction);

public enum TileInteractionAccess { Build, Use }
public enum TileEditOperation { BreakTile, PlaceTile, ReplaceTile, BreakWall, PlaceWall, ReplaceWall, AddWire, RemoveWire,
    AddActuator, RemoveActuator, ChangeShape, FrameTrack, Activate, LogicGate, Other }

/// <summary>One exact player session's validated interaction intent before native processing.
/// Start/End are requested anchor positions. ContentType is the tile entity type for PlaceTileEntity
/// and the inserted item type for TELeashedEntityAnchorPlaceItem. See Details.Action to distinguish them.</summary>
public readonly record struct PlayerTileInteractionEvent(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    TileInteractionKind Kind, TileInteractionAccess Access, WorldTilePosition Start, WorldTilePosition End,
    TileEditOperation? Operation = null, int? ContentType = null)
{
    /// <summary>True for a selection click already denied by build or region protection. Observation cannot authorize the edit.</summary>
    public bool BlockedByProtection { get; init; }
    /// <summary>Exact native action and its parameters for journal and inspection plugins.</summary>
    public TileInteractionDetails Details { get; init; }
}

public readonly record struct TileInteractionDetails(string? Action, int? Style = null,
    byte? PaintColor = null, byte? Coating = null, WiringToolMode? Wiring = null)
{
    /// <summary>A mining strike which only plays the hit effect. It cannot remove a block.</summary>
    public bool HitOnly { get; init; }
}

[Flags]
public enum WiringToolMode : byte { None = 0, Red = 1, Green = 2, Blue = 4, Yellow = 8, Actuator = 16, Cutter = 32 }

/// <summary>Host-internal marker emitted only after all typed interaction policies allow the request.</summary>
public readonly record struct PlayerTileInteractionAcceptedEvent(PlayerTileInteractionEvent Intent);

/// <summary>One observed changed cell, with detached native before/after values.</summary>
public readonly record struct PlayerTileCellChange(WorldTilePosition Position, SceneTile Before, SceneTile After);

/// <summary>Changes observed around the accepted native player interaction, within a bounded anchor area.
/// Observes the returned native operation in the sampled bounds.</summary>
public readonly record struct PlayerTileChangesCommittedEvent(PlayerTileInteractionEvent Intent, SceneBounds ObservedBounds,
    IReadOnlyList<PlayerTileCellChange> Changes)
{
    /// <summary>Persistent identity read before native processing and revalidated after it returns.</summary>
    public Guid? WorldFileId { get; init; }
    public IReadOnlyList<WorldObjectEdit> ObjectChanges { get; init; } = [];
    /// <summary>False when a partial footprint, missing file identity or observation budget prevents object replay.</summary>
    public bool ObjectCaptureComplete { get; init; }
}
