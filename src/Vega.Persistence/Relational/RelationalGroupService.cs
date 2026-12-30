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

        public bool HasPermission(string groupName, string permission) => Decide(groupName, permission) == true;

        // A session benefit may supply a missing grant, but never override an exclusion.
        internal bool? Decide(string groupName, string permission)
        {
            if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(permission))
            {
                return false;
            }

            // Honor exclusions in either spelling, including a legacy deny under a wildcard.
            // No derived grants are written back to the database.
            var decision = Resolve(groupName, permission);
            if (decision == false) return false;
            if (!ImportedPermissions.LegacyByCurrent.TryGetValue(permission, out string? imported)) return decision;
            return Resolve(groupName, imported) ?? decision;
        }

        private bool? Resolve(string groupName, string permission)
        {
            string? current = groupName;
            for (int depth = 0; depth < 64 && current is not null && ByName.TryGetValue(current, out var rules); depth++)
            {
                if (rules.Allows(permission) is bool decision) return decision;
                current = rules.Group.ParentName;
            }

            return null;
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

    public IGroupPermissionReader ReadStartupGroups() => ReadGroupIndex();
    public GroupSnapshot? RecentChatGroup(Vega.Contracts.Accounts.AccountId? account, string sessionGroup,
        bool includeLeases, DateTimeOffset now) => Refresh?.RecentChatGroup(account, sessionGroup, includeLeases, now);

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
                "INSERT INTO vega_groups (name, parent_name, revision, permissions) VALUES (@name, @parent, 1, @permissions);"))
            {
                insert.AddParameter("@name", normalized);
                insert.AddParameter("@parent", parent);
                insert.AddParameter("@permissions", GroupPermissions.Format(permissions));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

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
            command =>
            {
                command.CommandText = "UPDATE vega_groups SET chat_prefix=@prefix, chat_suffix=@suffix, chat_color=@color, " +
                    "revision=revision+1 WHERE name=@name AND revision=@revision";
                command.AddParameter("@prefix", presentation.Prefix);
                command.AddParameter("@suffix", presentation.Suffix);
                command.AddParameter("@color", presentation.Color?.ToUpperInvariant());
            }, cancellationToken: cancellationToken);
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
        CancellationToken cancellationToken = default)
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
        using var command = CreateCommand(connection, transaction,
            "SELECT name, parent_name, revision, chat_prefix, chat_suffix, chat_color, permissions FROM vega_groups ORDER BY name");
        using var reader = command.ExecuteReader();
        var groups = new List<GroupSnapshot>();
        while (reader.Read())
        {
            var rules = GroupPermissions.Parse(reader.IsDBNull(6) ? "" : reader.GetString(6));
            groups.Add(new GroupSnapshot(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                rules.Where(p => p.Value == PermissionEffect.Grant).Select(p => p.Key).ToFrozenSet(StringComparer.OrdinalIgnoreCase))
            {
                DeniedPermissions = rules.Where(p => p.Value == PermissionEffect.Deny).Select(p => p.Key).ToFrozenSet(StringComparer.OrdinalIgnoreCase),
                Revision = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                Presentation = new(reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            });
        }
        groups.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return groups.AsReadOnly();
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
