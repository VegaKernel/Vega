using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

public static class WorldTileOperationLimits
{
    public const int MaximumTiles = 1_048_576;
    public const int MaximumJournalArea = 16_384;
}

/// <summary>Detached ordinary cell changes from a single edit in one persistent world.</summary>
public sealed record WorldTileJournalEdit(WorldId WorldId, Guid WorldFileId, SceneBounds Bounds,
    IReadOnlyList<PlayerTileCellChange> Changes);

public sealed record WorldTileAreaSnapshot(
    WorldId WorldId,
    SceneBounds Bounds,
    long Revision,
    SceneTileArea Tiles,
    DateTimeOffset CapturedAt)
{
    /// <summary>Process-local loaded-world identity; never reuse an edit receipt after a world reload.</summary>
    public Guid? WorldInstanceId { get; init; }
    /// <summary>Persistent .wld identity captured along with these cells, suitable for indexing a durable journal.</summary>
    public Guid? WorldFileId { get; init; }
}

public sealed record WorldTileMutationRequest(
    WorldId WorldId,
    SceneBounds Bounds,
    long ExpectedRevision,
    SceneTileArea Tiles,
    string Actor)
{
    /// <summary>Exact original tile contents for compare-and-apply, in addition to the observed revision.</summary>
    public SceneTileArea? ExpectedTiles { get; init; }
    public Guid? ExpectedWorldInstanceId { get; init; }
}

public enum WorldTileMutationStatus
{
    Applied,
    NotFound,
    RevisionConflict,
    Invalid,
    Cancelled,
    Failed
}

public sealed record WorldTileMutationResult(
    WorldTileMutationStatus Status,
    WorldTileAreaSnapshot? Before = null,
    WorldTileAreaSnapshot? After = null,
    string? ErrorCode = null)
{
    public bool IsSuccess => Status == WorldTileMutationStatus.Applied;
}

/// <summary>
/// Captures and atomically replaces bounded real-world tile areas without exposing Terraria mutable state.
/// Implementations validate current state and apply mutations on the authoritative world thread.
/// </summary>
public interface IWorldTileService
{
    ValueTask<WorldTileMutationResult> PlaceStyledTileAsync(Players.PlayerSnapshot editor, WorldTileAreaSnapshot expected,
        int tileType, int style, CancellationToken token = default) =>
        ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.unavailable"));
    ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(WorldId world, SceneBounds bounds, CancellationToken token = default) =>
        ValueTask.FromResult<WorldSectionSnapshot?>(null);
    ValueTask<WorldSectionEditResult> ReplaceSectionAsync(Players.PlayerSnapshot editor, WorldSectionSnapshot expected,
        WorldSectionImage replacement, CancellationToken token = default) =>
        ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"));

    ValueTask<WorldTileMutationResult> ReplayTilesAsync(WorldTileJournalEdit edit, bool undo,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.unavailable"));

    ValueTask<WorldObjectReplayResult> ReplayObjectAsync(WorldObjectEdit edit, bool undo, CancellationToken token = default) =>
        ValueTask.FromResult(new WorldObjectReplayResult(WorldTileMutationStatus.Failed, "world.objects.unavailable"));

    ValueTask<WorldTileAreaSnapshot?> CaptureAsync(
        WorldId worldId,
        SceneBounds bounds,
        CancellationToken cancellationToken = default);

    ValueTask<WorldTileMutationResult> ReplaceAsync(
        WorldTileMutationRequest request,
        CancellationToken cancellationToken = default);
}
