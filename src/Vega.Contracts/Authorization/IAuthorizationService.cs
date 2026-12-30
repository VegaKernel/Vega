using Vega.Contracts.Accounts;

namespace Vega.Contracts.Authorization;

/// <summary>Immutable permission rules when obtained from a player permission snapshot.</summary>
public interface IGroupPermissionReader
{
    bool HasPermission(string groupName, string permission);

    bool TryGetGroup(string groupName, out GroupSnapshot? group);
}

/// <summary>One committed database view of membership, temporary roles and inherited permissions.</summary>
internal interface IPlayerPermissionSnapshot : IGroupPermissionReader
{
    IReadOnlyList<GroupSnapshot> Groups { get; }
    bool Available { get; }
    bool? Decide(string groupName, string permission);
    bool TryFindLease(AccountId account, DateTimeOffset now, out RoleLeaseSnapshot? lease);
    string? ResolveGroup(AccountId? account, string sessionGroup, bool includeLeases, DateTimeOffset now);
}

internal interface IPlayerPermissionSnapshotSource
{
    IPlayerPermissionSnapshot? PlayerPermissionSnapshot { get; }
    IPlayerPermissionSnapshot? ReadAdmissionSnapshot(AccountId account);
    IGroupPermissionReader ReadStartupGroups();
    GroupSnapshot? RecentChatGroup(AccountId? account, string sessionGroup, bool includeLeases, DateTimeOffset now);
}

public interface IAuthorizationService : IGroupPermissionReader
{
    IReadOnlyList<GroupSnapshot> SnapshotGroups();

    ValueTask<GroupMutationResult> CreateGroupAsync(
        string name,
        string? parentName,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<GroupMutationResult> DeleteGroupAsync(
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<GroupMutationResult> CreateGroupWithPermissionsAsync(string name,
        IReadOnlyDictionary<string, PermissionEffect?> permissions, string actor, CancellationToken cancellationToken = default) =>
        permissions.Count == 0 ? CreateGroupAsync(name, null, actor, cancellationToken) :
            ValueTask.FromResult(new GroupMutationResult(false, "group.batch-unsupported"));

    ValueTask<GroupMutationResult> SetPermissionsAsync(IReadOnlyDictionary<string, long> expectedRevisions,
        IReadOnlyDictionary<string, PermissionEffect?> permissions, string actor, CancellationToken cancellationToken = default)
    {
        if (expectedRevisions.Count != 1 || permissions.Count != 1)
            return ValueTask.FromResult(new GroupMutationResult(false, "group.batch-unsupported"));
        var (name, revision) = expectedRevisions.Single();
        var (permission, effect) = permissions.Single();
        return SetPermissionAsync(name, permission, effect, revision, actor, cancellationToken);
    }

    ValueTask<GroupMutationResult> RenameGroupAsync(string name, string newName, long expectedRevision,
        string actor, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new GroupMutationResult(false, "group.rename-unsupported"));

    ValueTask<GroupMutationResult> SetParentAsync(
        string name,
        string? parentName,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<GroupMutationResult> SetPermissionAsync(
        string name,
        string permission,
        PermissionEffect? effect,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<GroupMutationResult> SetPresentationAsync(
        string name, GroupChatPresentation presentation, long expectedRevision, string actor,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new GroupMutationResult(false, "group.presentation-unsupported"));
}

public enum PermissionEffect
{
    Deny = -1,
    Grant = 1
}

public sealed record GroupMutationResult(
    bool Succeeded,
    string Code,
    GroupSnapshot? Before = null,
    GroupSnapshot? After = null);

public interface IGroupChangeSource
{
    event Action<GroupChange>? GroupChanged;
}

public sealed record GroupChange(string Operation, string Actor, GroupSnapshot? Before, GroupSnapshot? After);
