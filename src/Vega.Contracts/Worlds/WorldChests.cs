using Vega.Contracts.Events;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Canonical chest identity using its top-left tile in the hosted world.</summary>
public readonly record struct ChestIdentity(WorldId WorldId, int X, int Y)
{
    public override string ToString() => $"{WorldId}:{X},{Y}";
}

/// <summary>Detached item stack in a native chest slot.</summary>
public readonly record struct ChestItemSnapshot(
    int Slot,
    int ItemType,
    int Stack,
    byte Prefix);

/// <summary>Chest contents, name and container appearance captured together on the game thread.
/// The revision also changes when the observed tile type or style changes.</summary>
public sealed record ChestSnapshot(
    ChestIdentity Identity,
    string Name,
    long Revision,
    IReadOnlyList<ChestItemSnapshot> Items,
    DateTimeOffset CapturedAt)
{
    /// <summary>Native chest or dresser tile type. Null when the registration has no recognized top-left frame.</summary>
    public ushort? TileType { get; init; }

    /// <summary>Zero-based style within <see cref="TileType"/>, or null when the frame is unavailable.
    /// Only supported two-tile-wide chest styles can be placed with <see cref="ChestPlacementRequest"/>.</summary>
    public int? Style { get; init; }
}

/// <summary>Bounded search across registered canonical chests, in native registration order.</summary>
/// <param name="NameContains">Optional case-insensitive substring of the chest name.</param>
/// <param name="Bounds">Optional rectangle containing the chest's top-left tile.</param>
/// <param name="ItemType">Optional native item type that must be present with a positive stack.</param>
/// <param name="Offset">Number of matching chests to skip.</param>
/// <param name="Limit">Maximum number of matches, from 1 to 256.</param>
public sealed record ChestSearchQuery(string? NameContains = null, SceneBounds? Bounds = null,
    int? ItemType = null, int Offset = 0, int Limit = 100);

/// <summary>Lightweight registered chest descriptor. Capture its identity separately to read the revision and contents.</summary>
public sealed record ChestSearchMatch(ChestIdentity Identity, string Name);

/// <summary>One detached search page. Pass NextOffset to the next query; null means no further matches at capture time.</summary>
public sealed record ChestSearchPage(IReadOnlyList<ChestSearchMatch> Matches, int? NextOffset);

/// <summary>Trusted server-side chest creation at a top-left tile, with optional initial contents. Native placement rules apply.</summary>
public sealed record ChestPlacementRequest(int X, int Y, ushort TileType = 21, int Style = 0,
    string? Name = null, IReadOnlyList<ChestItemSnapshot>? Items = null);

public sealed record ChestMutationRequest(
    ChestIdentity Identity,
    long ExpectedRevision,
    IReadOnlyList<ChestItemSnapshot> Items,
    string Actor,
    PlayerId? ActorPlayerId = null,
    string? Name = null);

public sealed record ChestChanging(ChestMutationRequest Request, ChestSnapshot Current);

public sealed record ChestChanged(ChestMutationRequest Request, ChestSnapshot Before, ChestSnapshot After);

public enum ChestMutationStatus
{
    Applied,
    NotFound,
    RevisionConflict,
    Rejected,
    Invalid,
    Cancelled,
    Failed
}

public sealed record ChestMutationResult(
    ChestMutationStatus Status,
    ChestSnapshot? Before = null,
    ChestSnapshot? After = null,
    string? ErrorCode = null)
{
    public bool IsSuccess => Status == ChestMutationStatus.Applied;
}

public interface IChestBackend
{
    ValueTask<ChestSearchMatch?> FindAtAsync(WorldId world, int x, int y, CancellationToken cancellationToken = default);
    ValueTask<ChestSearchPage?> SearchAsync(WorldId world, ChestSearchQuery query, CancellationToken cancellationToken = default);
    ValueTask<ChestMutationResult> PlaceAsync(WorldId world, ChestPlacementRequest request, CancellationToken cancellationToken = default);
    ValueTask<ChestSnapshot?> CaptureAsync(
        ChestIdentity identity,
        CancellationToken cancellationToken = default);

    ValueTask<ChestMutationResult> ReplaceAsync(
        ChestMutationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IChestService
{
    ValueTask<ChestSearchMatch?> FindAtAsync(WorldId world, int x, int y, CancellationToken cancellationToken = default);
    ValueTask<ChestSearchPage?> SearchAsync(WorldId world, ChestSearchQuery query, CancellationToken cancellationToken = default);
    ValueTask<ChestMutationResult> PlaceAsync(WorldId world, ChestPlacementRequest request, CancellationToken cancellationToken = default);
    ValueTask<ChestSnapshot?> CaptureAsync(
        ChestIdentity identity,
        CancellationToken cancellationToken = default);

    ValueTask<ChestMutationResult> ReplaceAsync(
        ChestMutationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IChestInteractionPolicy
{
    ValueTask ObserveAsync(
        ChestIdentity identity,
        CancellationToken cancellationToken = default);
}
