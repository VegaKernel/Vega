using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Minimal account directory identity, never password material or private profile metadata.</summary>
/// <param name="Id">Persistent account identifier.</param>
/// <param name="Name">Account name in the server directory.</param>
/// <param name="GroupName">Name of the account's assigned group.</param>
public sealed record PluginAccountIdentity(AccountId Id, string Name, string GroupName)
{
    /// <summary>Changes whenever the account is updated. Compare it before accepting deferred decisions.</summary>
    public long Revision { get; init; }
}

/// <summary>Describes a committed change to a server account.</summary>
/// <param name="Operation">The account operation that was committed.</param>
/// <param name="Actor">The identity credited with the change.</param>
/// <param name="Before">The account state before the change, when present.</param>
/// <param name="After">The account state after the change, when present.</param>
public sealed record PluginAccountChanged(string Operation, string Actor, PluginAccountIdentity? Before, PluginAccountIdentity? After);
/// <summary>Describes a committed change to a permission group.</summary>
/// <param name="Operation">The group operation that was committed.</param>
/// <param name="Actor">The identity credited with the change.</param>
/// <param name="Before">The group state before the change, when present.</param>
/// <param name="After">The group state after the change, when present.</param>
public sealed record PluginGroupChanged(string Operation, string Actor, GroupSnapshot? Before, GroupSnapshot? After);
/// <summary>Reports the outcome of a plugin-requested group assignment.</summary>
/// <param name="Succeeded">Whether the requested change succeeded.</param>
/// <param name="Code">The host's result code.</param>
/// <param name="Account">The affected account, when returned.</param>
/// <param name="TemporaryGroup">The associated temporary group lease, when returned.</param>
public sealed record PluginIdentityMutationResult(bool Succeeded, string Code, PluginAccountIdentity? Account = null, RoleLeaseSnapshot? TemporaryGroup = null);

/// <summary>Host identity queries, committed observations and explicitly delegated account group assignment.</summary>
public interface IPluginIdentity
{
    /// <summary>Reports whether account directory queries are available.</summary>
    bool AccountsAvailable { get; }
    /// <summary>Reports whether group directory queries are available.</summary>
    bool GroupsAvailable { get; }
    /// <summary>Reports whether permissions can be checked against an authenticated session.</summary>
    bool AuthenticatedPermissionsAvailable { get; }
    /// <summary>Reports whether the plugin can observe committed account changes.</summary>
    bool AccountChangesAvailable { get; }
    /// <summary>Reports whether the plugin can observe committed group changes.</summary>
    bool GroupChangesAvailable { get; }
    /// <summary>Reports whether the plugin can observe changes to temporary group leases.</summary>
    bool TemporaryGroupChangesAvailable { get; }
    /// <summary>Explicit per-plugin server configuration permits assignment of specific groups.</summary>
    bool GroupAssignmentsAvailable { get; }
    /// <summary>True only for explicitly trusted account recovery providers in the primary world.</summary>
    bool AccountRecoveryAvailable { get; }
    /// <summary>Replace a verified owner's password at the expected account revision and invalidate saved login metadata.
    /// Callers must verify ownership independently. Never log the password.</summary>
    ValueTask<PluginIdentityMutationResult> ResetPasswordAsync(PluginAccountIdentity expected, string password,
        CancellationToken cancellationToken = default);
    /// <summary>Toggle only the verified owner's account lock created by this provider. Never removes moderator bans.
    /// Success codes are account.locked and account.unlocked.</summary>
    ValueTask<PluginIdentityMutationResult> ToggleSelfBanAsync(PluginAccountIdentity expected,
        CancellationToken cancellationToken = default);
    /// <summary>True in the primary SSC process for plugins explicitly listed in modules.json.</summary>
    bool OfflineInventoryAvailable { get; }
    /// <summary>Reads the existing primary SSC inventory by account ID. An active account cannot be edited offline.</summary>
    ValueTask<OfflineInventoryResult> CaptureOfflineInventoryAsync(AccountId account, CancellationToken cancellationToken = default,
        InventoryScope scope = InventoryScope.Main);
    /// <summary>Replaces all requested slots or none. A login, handoff or changed character revision may prevent the write.</summary>
    ValueTask<OfflineInventoryResult> ReplaceOfflineInventorySlotsAsync(OfflineInventorySnapshot expected,
        IReadOnlyList<InventorySlotReplacement> replacements, CancellationToken cancellationToken = default);
    /// <summary>True if modules.json delegates sessionBenefitGroups to this plugin.</summary>
    bool SessionBenefitsAvailable { get; }
    /// <summary>Apply the permissions of a delegated template to this exact login. Pass null to remove this
    /// plugin's benefits. Renewal replaces the deadline in memory. No account or role lease is changed.
    /// A positive chat priority also proposes the template style. Zero leaves chat alone.
    /// Returns false if the login, template or delegation is unavailable.</summary>
    bool TrySetSessionBenefits(PlayerAccountBinding binding, string? template, DateTimeOffset expiresAt = default,
        int chatPriority = 0);

    /// <summary>Requests a permanent group assignment within this plugin's delegated permissions.</summary>
    ValueTask<PluginIdentityMutationResult> AssignGroupAsync(AccountId account, string group, CancellationToken cancellationToken = default);
    /// <summary>Requests a group assignment for the account until the specified expiry time.</summary>
    ValueTask<PluginIdentityMutationResult> GrantTemporaryGroupAsync(AccountId account, string group, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
    /// <summary>Revokes a temporary group assignment owned by this plugin.</summary>
    ValueTask<PluginIdentityMutationResult> RevokeOwnTemporaryGroupAsync(AccountId account, CancellationToken cancellationToken = default);

    /// <summary>Subscribes to committed changes in the account directory.</summary>
    void OnAccountChanged(Action<PluginAccountChanged> handler);
    /// <summary>Subscribes to committed changes in the group directory.</summary>
    void OnGroupChanged(Action<PluginGroupChanged> handler);
    /// <summary>Subscribes to changes in temporary group assignments.</summary>
    void OnTemporaryGroupChanged(Action<RoleLeaseChange> handler);
    /// <summary>Reads the temporary group lease for the specified account, when present.</summary>
    ValueTask<RoleLeaseSnapshot?> FindTemporaryGroupAsync(AccountId account, CancellationToken cancellationToken = default);

    /// <summary>Looks up an account by name and returns its public identity when found.</summary>
    ValueTask<PluginAccountIdentity?> FindAccountAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Lists permanent members, including offline accounts. Pages start at one and contain at most 100 names.
    /// Check the caller's permissions before sharing account names.</summary>
    ValueTask<(IReadOnlyList<string> Names, int Total)> ReadGroupMembersAsync(
        string groupName, int page = 1, int size = 20, CancellationToken cancellationToken = default);
    /// <summary>Looks up an account by its persistent identifier.</summary>
    ValueTask<PluginAccountIdentity?> FindAccountByIdAsync(AccountId id, CancellationToken cancellationToken = default);
    /// <summary>Resolves the authenticated account for the observed player session.</summary>
    bool TryGetAuthenticatedAccount(PlayerSnapshot player, out PluginAccountIdentity? account);
    /// <summary>Reads a detached snapshot of the server's permission groups.</summary>
    ValueTask<IReadOnlyList<GroupSnapshot>> SnapshotGroupsAsync(CancellationToken cancellationToken = default);
    /// <summary>Looks up a permission group by name.</summary>
    ValueTask<GroupSnapshot?> FindGroupAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Checks whether the named group grants the specified permission.</summary>
    ValueTask<bool> GroupHasPermissionAsync(string groupName, string permission, CancellationToken cancellationToken = default);
    /// <summary>Returns false when no exact current authentication exists. The output is observational, not a grant or authorization lease.</summary>
    bool TryHasAuthenticatedPermission(PlayerSnapshot player, string permission, out bool allowed);
}

/// <summary>Provides read access to public warps for the hosted world.</summary>
public interface IPluginWarps
{
    /// <summary>Reports whether the host supplies a public warp directory.</summary>
    bool IsAvailable { get; }
    /// <summary>Public warps for the hosted persistent world; null when no current world identity exists.</summary>
    ValueTask<WorldWarpCatalogSnapshot?> SnapshotAsync(CancellationToken cancellationToken = default);
}
