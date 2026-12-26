using Vega.Contracts.Accounts;

namespace Vega.Contracts.Players;

/// <summary>Detached items of an existing primary SSC character. Item names may be empty.</summary>
public sealed record OfflineInventorySnapshot(AccountId AccountId, long Revision, IReadOnlyList<InventoryItemSnapshot> Items)
{
    /// <summary>Which parts of the character were read and can be edited in this batch.</summary>
    public InventoryScope Scope { get; init; }
    /// <summary>Active equipment set index for a full character snapshot.</summary>
    public int? CurrentLoadoutIndex { get; init; }
}

/// <summary>Outcome of reading or replacing a stored primary inventory.</summary>
public enum OfflineInventoryStatus
{
    Unavailable,
    Success,
    NotFound,
    AccountBusy,
    RevisionConflict,
    InvalidItem,
    Rejected
}

/// <summary>A successful result contains the stored inventory and its current character revision.</summary>
public readonly record struct OfflineInventoryResult(OfflineInventoryStatus Status, OfflineInventorySnapshot? Snapshot = null)
{
    public bool IsSuccess => Status == OfflineInventoryStatus.Success;
}

/// <summary>Host operations on existing primary characters. Access is delegated per activation.</summary>
public interface IOfflineInventoryService
{
    ValueTask<OfflineInventoryResult> CaptureAsync(AccountId account, CancellationToken token, InventoryScope scope);
    ValueTask<OfflineInventoryResult> ReplaceSlotsAsync(OfflineInventorySnapshot expected,
        IReadOnlyList<InventorySlotReplacement> replacements, string actor, CancellationToken token);
}
