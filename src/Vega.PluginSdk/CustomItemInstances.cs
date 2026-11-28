using Vega.Contracts.Accounts;
using Vega.Contracts.Items;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>An account and its immutable registration generation, not a player slot.</summary>
/// <param name="AccountId">Persistent account identifier.</param>
/// <param name="RegisteredUtc">Registration timestamp used to distinguish account generations.</param>
public readonly record struct CustomItemOwner(AccountId AccountId, DateTimeOffset RegisteredUtc);

/// <summary>Durable server-owned virtual item. It does not identify or create a physical Terraria item.</summary>
/// <param name="Id">Stable identifier supplied when issuing the item.</param>
/// <param name="Owner">Account generation that owns this item.</param>
/// <param name="DefinitionVersion">Plugin-defined recipe version at issuance.</param>
/// <param name="Definition">Recipe captured when this item was issued.</param>
/// <param name="IssuedUtc">Time of first issuance.</param>
/// <param name="UpdatedUtc">Time of the last recorded mutation.</param>
/// <param name="Revoked">Whether the instance has been permanently retired.</param>
public sealed record CustomItemInstance(
    Guid Id,
    CustomItemOwner Owner,
    int DefinitionVersion,
    CustomItemRecipe Definition,
    DateTimeOffset IssuedUtc,
    DateTimeOffset UpdatedUtc,
    bool Revoked = false)
{
    /// <summary>Identifies the persisted format of this virtual item record.</summary>
    [System.Text.Json.Serialization.JsonRequired]
    public int FormatVersion { get; init; } = 1;
}

/// <summary>Pairs a durable virtual item with the revision used for conditional changes.</summary>
/// <param name="Instance">The virtual item as read from the ownership ledger.</param>
/// <param name="Revision">The observed revision to supply when transferring or revoking the item.</param>
public sealed record CustomItemInstanceSnapshot(CustomItemInstance Instance, long Revision);

/// <summary>Describes the outcome of an operation on the virtual item ledger.</summary>
public enum CustomItemInstanceStatus
{
    /// <summary>The requested change was committed.</summary>
    Applied,
    /// <summary>The requested issuance already exists.</summary>
    AlreadyIssued,
    /// <summary>The required player session has no current authenticated account.</summary>
    NotAuthenticated,
    /// <summary>The named item definition could not be resolved.</summary>
    DefinitionNotFound,
    /// <summary>The stored record conflicts with the expected state.</summary>
    Conflict,
    /// <summary>The instance ID does not exist.</summary>
    NotFound,
    /// <summary>The supplied account does not own the instance.</summary>
    NotOwner,
    /// <summary>The instance has been permanently retired.</summary>
    Revoked,
    /// <summary>The host cannot perform this ledger operation.</summary>
    Unavailable
}

/// <summary>Reports the result of a virtual item operation and any associated record.</summary>
/// <param name="Status">The outcome reported by the ledger.</param>
/// <param name="Snapshot">The associated virtual item and its revision, when available.</param>
public readonly record struct CustomItemInstanceResult(CustomItemInstanceStatus Status, CustomItemInstanceSnapshot? Snapshot = null)
{
    /// <summary>Returns true for both a committed change and an already completed issuance.</summary>
    public bool Succeeded => Status is CustomItemInstanceStatus.Applied or CustomItemInstanceStatus.AlreadyIssued;
}

/// <summary>
/// A plugin-scoped persistent ownership ledger. No native inventory/SSC materialization, stat override,
/// or item duplication is performed by these operations. Mutations use compare-and-swap revisions.
/// </summary>
public interface IPluginCustomItemInstances
{
    /// <summary>Reports whether the host supplies persistent storage for virtual item ownership.</summary>
    bool IsAvailable { get; }

    /// <summary>Issue one virtual instance to an exact authenticated account. Reuse the same nonempty ID when retrying an uncertain result.</summary>
    ValueTask<CustomItemInstanceResult> IssueAsync(PlayerSnapshot owner, Guid id, string recipeName, int definitionVersion,
        CancellationToken cancellationToken = default);

    /// <summary>Read one record owned by this plugin, including its permanent revocation marker.</summary>
    ValueTask<CustomItemInstanceSnapshot?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Read an active record only when the exact authenticated player still owns it.</summary>
    ValueTask<CustomItemInstanceSnapshot?> FindOwnedAsync(PlayerSnapshot owner, Guid id, CancellationToken cancellationToken = default);

    /// <summary>Bounded plugin-wide pagination in ascending canonical instance-ID order, including revoked records.</summary>
    ValueTask<IReadOnlyList<CustomItemInstanceSnapshot>> ListAsync(Guid? afterId = null, int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>Atomically change one virtual instance's owner, conditional on its revision and both exact authenticated sessions.</summary>
    ValueTask<CustomItemInstanceResult> TransferAsync(Guid id, long expectedRevision, PlayerSnapshot from, PlayerSnapshot to,
        CancellationToken cancellationToken = default);

    /// <summary>Retire a virtual instance by revision. Its ID can never be issued again through the typed API.</summary>
    ValueTask<CustomItemInstanceResult> RevokeAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default);
}
