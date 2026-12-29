namespace Vega.Contracts.Regions;

using Vega.Contracts.Worlds;

public interface IRegionService
{
    IReadOnlyList<RegionSnapshot> SnapshotRegions();

    RegionSnapshot? FindTopRegion(int tileX, int tileY);

    IReadOnlyList<RegionSnapshot> SnapshotRegions(WorldId worldId);

    /// <summary>Returns a fresh authoritative snapshot without database I/O when a runtime refresh worker is active.</summary>
    bool TrySnapshotRegions(WorldId worldId, out IReadOnlyList<RegionSnapshot> snapshot)
    {
        snapshot = SnapshotRegions(worldId);
        return true;
    }

    RegionSnapshot? FindTopRegion(WorldId worldId, int tileX, int tileY);

    ValueTask<RegionMutationResult> CreateAsync(
        WorldId worldId,
        string name,
        int x,
        int y,
        int width,
        int height,
        int priority,
        string? owner,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a region only if its rectangle is still free in the same world at commit.</summary>
    ValueTask<RegionMutationResult> CreateExclusiveAsync(WorldId worldId, string name, int x, int y, int width, int height,
        int priority, string? owner, string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.exclusive-unavailable"));

    ValueTask<RegionMutationResult> DeleteAsync(
        WorldId worldId,
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<RegionMutationResult> UpdateAsync(
        WorldId worldId,
        string name,
        RegionUpdate update,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<RegionMutationResult> SetAccessAsync(
        WorldId worldId,
        string name,
        RegionAccessKind kind,
        string subject,
        bool enabled,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>Rename within the same world without replacing the stable region identity or access records.</summary>
    ValueTask<RegionMutationResult> RenameAsync(WorldId worldId, string name, string newName, long expectedRevision,
        string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.rename-unavailable"));

    /// <summary>Identity-checked variants keep a deleted/recreated region from matching an old name and revision.</summary>
    ValueTask<RegionMutationResult> DeleteAsync(RegionSnapshot expected, string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.identity-validation-unavailable"));
    ValueTask<RegionMutationResult> UpdateAsync(RegionSnapshot expected, RegionUpdate update, string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.identity-validation-unavailable"));
    ValueTask<RegionMutationResult> SetAccessAsync(RegionSnapshot expected, RegionAccessKind kind, string subject, bool enabled, string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.identity-validation-unavailable"));
    ValueTask<RegionMutationResult> RenameAsync(RegionSnapshot expected, string newName, string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new RegionMutationResult(false, "region.identity-validation-unavailable"));
}

public sealed record RegionUpdate(
    int? X = null,
    int? Y = null,
    int? Width = null,
    int? Height = null,
    int? Priority = null,
    string? Owner = null,
    bool ClearOwner = false,
    string? Flag = null,
    bool? FlagValue = null)
{
    /// <summary>Reject overlap with any other region in this world when committing the updated bounds.</summary>
    public bool RequireVacant { get; init; }
    /// <summary>Remove individual grants in the same revision, preserving owner and group access.</summary>
    public bool ClearMembers { get; init; }
}

public enum RegionAccessKind
{
    Member,
    Group
}

public sealed record RegionMutationResult(
    bool Succeeded,
    string Code,
    RegionSnapshot? Before = null,
    RegionSnapshot? After = null);
