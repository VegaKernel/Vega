namespace Vega.Contracts.Authorization;

public interface IAuthorizationService
{
    bool HasPermission(string groupName, string permission);

    bool TryGetGroup(string groupName, out GroupSnapshot? group);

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
