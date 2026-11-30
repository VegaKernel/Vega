using static Vega.Contracts.Localization.VegaText;
using static Vega.Persistence.Relational.RelationalIdentityStore;
using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Vega.Contracts.Authorization;

namespace Vega.Persistence.Relational;

internal sealed partial class RelationalGroupService(RelationalIdentityStore store, RelationalAccountService accountService)
    : IAuthorizationService, IGroupChangeSource, IPlayerPermissionSnapshotSource
{
    private readonly object groupCacheSync = new();
    internal sealed record GroupIndex(IReadOnlyList<GroupSnapshot> List, long LoadedAt) : IGroupPermissionReader
    {
        public FrozenDictionary<string, GroupRules> ByName { get; } =
            List.ToFrozenDictionary(group => group.Name, group => new GroupRules(group), StringComparer.OrdinalIgnoreCase);
        public bool TryGetGroup(string groupName, out GroupSnapshot? group)
        {
            bool found = ByName.TryGetValue(groupName, out var rules);
            group = rules?.Group;
            return found;
        }

        public bool HasPermission(string groupName, string permission)
        {
            if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(permission))
            {
                return false;
            }

            string? current = groupName;
            for (int depth = 0; depth < 64 && current is not null && ByName.TryGetValue(current, out var rules); depth++)
            {
                if (rules.Allows(permission) is bool decision) return decision;
                current = rules.Group.ParentName;
            }

            return false;
        }
    }

    internal sealed class GroupRules(GroupSnapshot group)
    {
        public GroupSnapshot Group { get; } = group;
        private readonly bool denyAll = group.DeniedPermissions.Contains("*");
        private readonly bool grantAll = group.Permissions.Contains("*");
        private readonly (string Prefix, bool Allow)[] prefixes = group.DeniedPermissions.Select(p => (Node: p, Allow: false))
            .Concat(group.Permissions.Select(p => (Node: p, Allow: true)))
            .Where(rule => rule.Node.EndsWith(".*", StringComparison.Ordinal))
            .OrderByDescending(rule => rule.Node.Length)
            .Select(rule => (rule.Node[..^1], rule.Allow)).ToArray();

        // Null lets the caller continue with the parent group's rules.
        public bool? Allows(string permission)
        {
            if (denyAll || Group.DeniedPermissions.Contains(permission)) return false;
            if (Group.Permissions.Contains(permission)) return true;
            foreach (var rule in prefixes)
                if (permission.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase)) return rule.Allow;
            return grantAll ? true : null;
        }
    }

    private GroupIndex? groupCache;
    public event Action<GroupChange>? GroupChanged;

    public IReadOnlyList<GroupSnapshot> SnapshotGroups() => Refresh?.Current.Groups ?? ReadGroupIndex().List;

    private GroupIndex ReadGroupIndex()
    {
        store.EnsureReady();
        var snapshot = Volatile.Read(ref groupCache);
        if (snapshot is not null && Environment.TickCount64 - snapshot.LoadedAt < 1000) return snapshot;
        return RefreshGroups();
    }

    internal void RefreshPermissionGroups() => RefreshGroups();

    private GroupIndex RefreshGroups()
    {
        lock (groupCacheSync)
        {
            long observed = Environment.TickCount64;
            using DbConnection connection = store.Open();
            var list = ReadGroups(connection);
            var next = new GroupIndex(list, observed);
            Volatile.Write(ref groupCache, next);
            return next;
        }
    }

    public bool TryGetGroup(string groupName, out GroupSnapshot? group) => PermissionRules.TryGetGroup(groupName, out group);
    public bool HasPermission(string groupName, string permission) => PermissionRules.HasPermission(groupName, permission);
    private IGroupPermissionReader PermissionRules => (IGroupPermissionReader?)PlayerPermissionSnapshot ?? ReadGroupIndex();
    public IPlayerPermissionSnapshot? PlayerPermissionSnapshot => Refresh?.Current;
    public IPlayerPermissionSnapshot? ReadAdmissionSnapshot(Vega.Contracts.Accounts.AccountId account) =>
        Refresh?.ReadAdmissionSnapshot(account);

    internal AuthorizationSnapshotRefresh? Refresh;

    public ValueTask<GroupMutationResult> CreateGroupAsync(
        string name,
        string? parentName,
        string actor,
        CancellationToken cancellationToken = default)
        => CreateGroupCoreAsync(name, parentName, null, actor, cancellationToken);

    public ValueTask<GroupMutationResult> CreateGroupWithPermissionsAsync(string name, IReadOnlyDictionary<string, PermissionEffect?> permissions,
        string actor, CancellationToken cancellationToken = default) =>
        CreateGroupCoreAsync(name, null, NormalizePermissions(permissions), actor, cancellationToken);

    private async ValueTask<GroupMutationResult> CreateGroupCoreAsync(string name, string? parentName,
        IReadOnlyDictionary<string, PermissionEffect?>? permissions, string actor, CancellationToken cancellationToken)
    {
        string normalized = NormalizeName(name, nameof(name));
        string? parent = string.IsNullOrWhiteSpace(parentName) ? null : NormalizeName(parentName, nameof(parentName));
        ValidateActor(actor);
        if (normalized == "*") return new(false, "group.reserved-name");
        return await WriteGroupAsync(actor, async (connection, transaction) =>
        {
            if (await GroupExistsAsync(connection, transaction, normalized, cancellationToken).ConfigureAwait(false))
            {
                return new GroupMutationResult(false, "group.exists");
            }

            if (parent is not null &&
                !await GroupExistsAsync(connection, transaction, parent, cancellationToken).ConfigureAwait(false))
            {
                return new GroupMutationResult(false, "group.parent-not-found");
            }

            await using (DbCommand insert = CreateCommand(connection, transaction,
                "INSERT INTO vega_groups (name, parent_name, revision) VALUES (@name, @parent, 1);"))
            {
                insert.AddParameter("@name", normalized);
                insert.AddParameter("@parent", parent);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (permissions is not null)
                await WritePermissionsAsync(connection, transaction, normalized, permissions, cancellationToken).ConfigureAwait(false);
            GroupSnapshot after = FindGroup(connection, transaction, normalized, cancellationToken)!;
            await WriteAuditAsync(connection, transaction, actor, "group.create", normalized, 0, 1, cancellationToken)
                .ConfigureAwait(false);
            return new GroupMutationResult(true, "group.created", After: after);
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<GroupMutationResult> DeleteGroupAsync(
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) =>
        MutateGroupAsync(
            name,
            expectedRevision,
            actor,
            "group.delete",
            static command => command.CommandText =
                "DELETE FROM vega_groups WHERE name = @name AND revision = @revision;",
            delete: true,
            cancellationToken: cancellationToken);

    public ValueTask<GroupMutationResult> SetPresentationAsync(string name,
        GroupChatPresentation presentation, long expectedRevision, string actor,
        CancellationToken cancellationToken = default)
    {
        if (presentation is null || !presentation.IsValid)
            return ValueTask.FromResult(new GroupMutationResult(false, "group.invalid-presentation"));
        return MutateGroupAsync(name, expectedRevision, actor, "group.presentation",
            static command => command.CommandText =
                "UPDATE vega_groups SET revision = revision + 1 WHERE name = @name AND revision = @revision;",
            cancellationToken: cancellationToken,
            afterUpdate: async (connection, transaction, normalized, token) =>
            {
                await using (DbCommand delete = CreateCommand(connection, transaction,
                    "DELETE FROM vega_group_presentation WHERE group_name = @name;"))
                {
                    delete.AddParameter("@name", normalized);
                    await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                if (presentation == GroupChatPresentation.Default) return;
                await using DbCommand insert = CreateCommand(connection, transaction,
                    "INSERT INTO vega_group_presentation (group_name, chat_prefix, chat_suffix, chat_color) VALUES (@name, @prefix, @suffix, @color);");
                insert.AddParameter("@name", normalized);
                insert.AddParameter("@prefix", presentation.Prefix);
                insert.AddParameter("@suffix", presentation.Suffix);
                insert.AddParameter("@color", presentation.Color?.ToUpperInvariant());
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            });
    }

    public ValueTask<GroupMutationResult> SetParentAsync(
        string name,
        string? parentName,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default)
    {
        string? parent = string.IsNullOrWhiteSpace(parentName) ? null : NormalizeName(parentName, nameof(parentName));
        return MutateGroupAsync(
            name,
            expectedRevision,
            actor,
            "group.parent",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_groups SET parent_name = @parent, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@parent", parent);
            },
            parent,
            cancellationToken: cancellationToken);
    }

    public ValueTask<GroupMutationResult> SetPermissionAsync(string name, string permission, PermissionEffect? effect,
        long expectedRevision, string actor, CancellationToken cancellationToken = default) =>
        SetPermissionsAsync(new Dictionary<string, long> { [name] = expectedRevision },
            new Dictionary<string, PermissionEffect?> { [permission] = effect }, actor, cancellationToken);

    private async ValueTask<GroupMutationResult> MutateGroupAsync(
        string name,
        long expectedRevision,
        string actor,
        string operation,
        Action<DbCommand> configure,
        string? requiredParent = null,
        bool delete = false,
        CancellationToken cancellationToken = default,
        Func<DbConnection, DbTransaction, string, CancellationToken, ValueTask>? afterUpdate = null)
    {
        string normalized = NormalizeName(name, nameof(name));
        ValidateRevision(expectedRevision);
        ValidateActor(actor);
        if (delete && IsReservedGroup(normalized)) return new(false, "group.reserved-name");
        if (requiredParent is not null && requiredParent.Equals(normalized, StringComparison.OrdinalIgnoreCase))
        {
            return new GroupMutationResult(false, "group.inheritance-cycle");
        }

        return await WriteGroupAsync(actor, async (connection, transaction) =>
        {
            var existing = ReadGroups(connection, transaction);
            cancellationToken.ThrowIfCancellationRequested();
            var before = FindGroup(existing, normalized);
            if (before is null)
            {
                return new GroupMutationResult(false, "group.not-found");
            }

            if (before.Revision != expectedRevision)
            {
                return new GroupMutationResult(false, "group.revision-conflict", before);
            }

            if (delete)
            {
                using var references = CreateCommand(connection, transaction, """
                    SELECT 1 WHERE EXISTS (SELECT 1 FROM vega_groups WHERE parent_name=@name)
                    OR EXISTS (SELECT 1 FROM vega_accounts WHERE group_name=@name)
                    OR EXISTS (SELECT 1 FROM vega_role_leases WHERE group_name=@name)
                    OR EXISTS (SELECT 1 FROM vega_region_groups WHERE group_name=@name)
                    """);
                references.AddParameter("@name", normalized);
                if (await references.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                    return new(false, "group.in-use", before);
            }

            if (requiredParent is not null && ValidateParent(existing, before, requiredParent) is { } invalidParent)
                return invalidParent;

            await using DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            configure(command);
            command.AddParameter("@name", normalized);
            command.AddParameter("@revision", expectedRevision);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                return new GroupMutationResult(false, "group.revision-conflict", before);
            }

            if (afterUpdate is not null)
                await afterUpdate(connection, transaction, normalized, cancellationToken).ConfigureAwait(false);
            GroupSnapshot? after = delete ? null :
                FindGroup(connection, transaction, normalized, cancellationToken);
            await WriteAuditAsync(connection, transaction, actor, operation, normalized,
                    before.Revision, after?.Revision ?? checked(before.Revision + 1), cancellationToken)
                .ConfigureAwait(false);
            return new GroupMutationResult(true, operation, before, after);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static GroupMutationResult? ValidateParent(
        IReadOnlyList<GroupSnapshot> existing, GroupSnapshot child, string parent)
    {
        var groups = existing.ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
        if (!groups.ContainsKey(parent)) return new(false, "group.parent-not-found", child);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? ancestor = parent;
        while (ancestor is not null && visited.Add(ancestor) && groups.TryGetValue(ancestor, out var group))
        {
            if (ancestor.Equals(child.Name, StringComparison.OrdinalIgnoreCase))
                return new(false, "group.inheritance-cycle", child);
            ancestor = group.ParentName;
        }
        return null;
    }

    private ValueTask<GroupMutationResult> WriteGroupAsync(string actor,
        Func<DbConnection, DbTransaction, ValueTask<GroupMutationResult>> write, CancellationToken token,
        IsolationLevel isolation = IsolationLevel.Unspecified, Action? committed = null) =>
        store.WriteAsync(write, static result => result.Succeeded, result =>
        {
            InvalidateGroups();
            if (committed is not null) committed();
            else Publish(GroupChanged, new GroupChange(result.Code, actor, result.Before, result.After));
        }, token, isolation);

    internal static IReadOnlyList<GroupSnapshot> ReadGroups(
        DbConnection connection,
        DbTransaction? transaction = null)
    {
        using DbCommand groupsCommand = CreateCommand(connection, transaction,
            "SELECT g.name, g.parent_name, g.revision, p.chat_prefix, p.chat_suffix, p.chat_color, a.permission, a.effect " +
            "FROM vega_groups g LEFT JOIN vega_group_presentation p ON p.group_name = g.name " +
            "LEFT JOIN vega_group_permissions a ON a.group_name = g.name ORDER BY g.name, a.permission;");
        using DbDataReader groupsReader = groupsCommand.ExecuteReader();
        var groups = new Dictionary<string, GroupSnapshot>(StringComparer.OrdinalIgnoreCase);
        while (groupsReader.Read())
        {
            string name = groupsReader.GetString(0);
            if (!groups.TryGetValue(name, out var group))
            {
                group = new GroupSnapshot(name, groupsReader.IsDBNull(1) ? null : groupsReader.GetString(1),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                {
                    DeniedPermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Revision = Convert.ToInt64(groupsReader.GetValue(2), CultureInfo.InvariantCulture),
                    Presentation = new GroupChatPresentation(
                        groupsReader.IsDBNull(3) ? "" : groupsReader.GetString(3),
                        groupsReader.IsDBNull(4) ? "" : groupsReader.GetString(4),
                        groupsReader.IsDBNull(5) ? null : groupsReader.GetString(5))
                };
                groups.Add(name, group);
            }

            if (groupsReader.IsDBNull(6)) continue;
            string permission = groupsReader.GetString(6);
            int effect = Convert.ToInt32(groupsReader.GetValue(7), CultureInfo.InvariantCulture);
            if (effect == (int)PermissionEffect.Grant)
            {
                ((HashSet<string>)group.Permissions).Add(permission);
            }
            else if (effect == (int)PermissionEffect.Deny)
            {
                ((HashSet<string>)group.DeniedPermissions).Add(permission);
            }
        }

        return Array.AsReadOnly(groups.Values
            .Select(static group => group with
            {
                Permissions = group.Permissions.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
                DeniedPermissions = group.DeniedPermissions.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            })
            .OrderBy(static group => group.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

    private static GroupSnapshot? FindGroup(
        DbConnection connection,
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<GroupSnapshot> groups = ReadGroups(connection, transaction);
        cancellationToken.ThrowIfCancellationRequested();
        return FindGroup(groups, name);
    }

    private static GroupSnapshot? FindGroup(IReadOnlyList<GroupSnapshot> groups, string name) =>
        groups.FirstOrDefault(group => group.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private void InvalidateGroups()
    {
        lock (groupCacheSync) Volatile.Write(ref groupCache, null);
        Refresh?.AfterMutation();
    }
}
