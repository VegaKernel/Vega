using static Vega.Persistence.Relational.RelationalIdentityStore;
using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;

namespace Vega.Persistence.Relational;

internal sealed partial class RelationalGroupService
{
    internal event Action<RegionChangedEvent>? RegionGroupRenamed;
    internal event Action<RoleLeaseChange>? LeaseGroupRenamed;

    private static bool IsReservedGroup(string name) => name is "default" or "guest" or "superadmin";

    public ValueTask<GroupMutationResult> SetPermissionsAsync(IReadOnlyDictionary<string, long> expectedRevisions,
        IReadOnlyDictionary<string, PermissionEffect?> permissions, string actor, CancellationToken cancellationToken = default)
    {
        var edits = NormalizePermissions(permissions);
        var targets = expectedRevisions.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (edits.Count == 0 || targets.Length == 0) return ValueTask.FromResult(new GroupMutationResult(false, "group.empty-batch"));
        var changes = new List<GroupChange>();
        return EditSerializableGroupsAsync(actor, async (db, tx) =>
        {
            var beforeByName = ReadGroups(db, tx).ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
            var changed = new List<GroupSnapshot>(targets.Length);
            foreach (var target in targets)
            {
                string name = NormalizeName(target.Key, nameof(expectedRevisions));
                ValidateRevision(target.Value);
                if (!beforeByName.TryGetValue(name, out var before)) return new(false, "group.not-found");
                if (before.Revision != target.Value || !await LockRevisionAsync(db, tx, before, cancellationToken).ConfigureAwait(false))
                    return new(false, "group.revision-conflict", before);
                await WritePermissionsAsync(db, tx, name, edits, cancellationToken).ConfigureAwait(false);
                await WriteAuditAsync(db, tx, actor, "group.permission", name, before.Revision, before.Revision + 1, cancellationToken).ConfigureAwait(false);
                changed.Add(before);
            }
            var afterByName = ReadGroups(db, tx).ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var before in changed) changes.Add(new("group.permission-updated", actor, before, afterByName[before.Name]));
            return new(true, "group.permission-updated", changes[0].Before, changes[0].After);
        }, () =>
        {
            foreach (var change in changes) Publish(GroupChanged, change);
        }, cancellationToken);
    }

    public ValueTask<GroupMutationResult> RenameGroupAsync(string name, string newName, long expectedRevision, string actor,
        CancellationToken cancellationToken = default)
    {
        name = NormalizeName(name, nameof(name));
        newName = NormalizeName(newName, nameof(newName));
        ValidateRevision(expectedRevision);
        if (IsReservedGroup(name) || IsReservedGroup(newName) || newName == "*")
            return ValueTask.FromResult(new GroupMutationResult(false, "group.reserved-name"));
        var groups = new List<GroupChange>();
        IReadOnlyList<AccountSnapshot> accounts = [];
        var leases = new List<RoleLeaseSnapshot>();
        var regions = new List<RegionChangedEvent>();
        return EditSerializableGroupsAsync(actor, async (db, tx) =>
        {
            var existing = ReadGroups(db, tx);
            cancellationToken.ThrowIfCancellationRequested();
            var before = FindGroup(existing, name);
            if (before is null) return new(false, "group.not-found");
            if (await GroupExistsAsync(db, tx, newName, cancellationToken).ConfigureAwait(false)) return new(false, "group.exists");
            if (before.Revision != expectedRevision || !await LockRevisionAsync(db, tx, before, cancellationToken).ConfigureAwait(false))
                return new(false, "group.revision-conflict", before);
            var children = existing.Where(group => group.ParentName == name);
            accounts = await RelationalAccountService.ReadGroupMembersAsync(db, tx, name, cancellationToken).ConfigureAwait(false);
            using var command = CreateCommand(db, tx,
                "SELECT id, account_id, group_name, issued_by, issued_at_utc, expires_at_utc, revision, revoked FROM vega_role_leases WHERE group_name = @old");
            command.AddParameter("@old", name);
            using (var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false)) leases.Add(RelationalRoleLeaseService.Read(rows));
            command.AddParameter("@new", newName);
            // Copy the parent row first, so every FK remains valid throughout the transaction.
            foreach (var sql in new[]
            {
                "INSERT INTO vega_groups (name,parent_name,revision) SELECT @new,parent_name,revision FROM vega_groups WHERE name=@old",
                "UPDATE vega_group_permissions SET group_name=@new WHERE group_name=@old",
                "UPDATE vega_group_presentation SET group_name=@new WHERE group_name=@old",
                "UPDATE vega_groups SET parent_name=@new,revision=revision+1 WHERE parent_name=@old",
                "UPDATE vega_accounts SET group_name=@new,revision=revision+1 WHERE group_name=@old",
                "UPDATE vega_role_leases SET group_name=@new,revision=revision+1 WHERE group_name=@old"
            })
            {
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await RenameRegionAccessAsync(db, tx, name, newName, regions, cancellationToken).ConfigureAwait(false))
                return new(false, "group.region-conflict");
            command.CommandText = "DELETE FROM vega_groups WHERE name=@old";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var after = before with { Name = newName, Revision = before.Revision + 1 };
            await WriteAuditAsync(db, tx, actor, "group.rename", name, before.Revision, after.Revision, cancellationToken).ConfigureAwait(false);
            groups.Add(new("group.renamed", actor, before, after));
            groups.AddRange(children.Select(child => new GroupChange("group.parent", actor, child,
                child with { ParentName = newName, Revision = child.Revision + 1 })));
            return new(true, "group.renamed", before, after);
        }, () =>
        {
            foreach (var lease in leases)
                Publish(LeaseGroupRenamed, new RoleLeaseChange("role-lease.group-renamed", actor, lease,
                    lease with { GroupName = newName, Revision = lease.Revision + 1 }));
            foreach (var region in regions) Publish(RegionGroupRenamed, region);
            foreach (var account in accounts)
                accountService.OnGroupRenamed(actor, account, newName);
            foreach (var group in groups) Publish(GroupChanged, group);
        }, cancellationToken);
    }

    private static async ValueTask<bool> RenameRegionAccessAsync(DbConnection db, DbTransaction tx,
        string name, string newName, List<RegionChangedEvent> regions, CancellationToken cancellationToken)
    {
        using var command = CreateCommand(db, tx,
            "SELECT DISTINCT r.world_id FROM vega_regions r JOIN vega_region_groups g ON r.id=g.region_id WHERE g.group_name=@old");
        command.AddParameter("@old", name);
        var worlds = new List<WorldId>();
        using (var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false)) worlds.Add(new(rows.GetString(0)));
        foreach (var world in worlds)
        {
            foreach (var region in RelationalRegionService.ReadRegions(db, tx, world).Where(region => region.Groups.Contains(name)))
            {
                using var update = CreateCommand(db, tx, "UPDATE vega_regions SET revision=revision+1 WHERE id=@id AND revision=@revision");
                update.AddParameter("@id", region.Id);
                update.AddParameter("@revision", region.Revision);
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    return false;
                update.CommandText = region.Groups.Contains(newName)
                    ? "DELETE FROM vega_region_groups WHERE region_id=@id AND group_name=@old"
                    : "UPDATE vega_region_groups SET group_name=@new WHERE region_id=@id AND group_name=@old";
                update.AddParameter("@old", name);
                update.AddParameter("@new", newName);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                var acl = region.Groups.Where(g => !StringComparer.OrdinalIgnoreCase.Equals(g, name)).Append(newName);
                regions.Add(new(world, RegionChangeKind.AccessChanged, region,
                    region with { Groups = acl.ToFrozenSet(StringComparer.OrdinalIgnoreCase), Revision = region.Revision + 1 }));
            }
        }
        return true;
    }

    private async ValueTask<GroupMutationResult> EditSerializableGroupsAsync(string actor,
        Func<DbConnection, DbTransaction, ValueTask<GroupMutationResult>> write, Action committed, CancellationToken token)
    {
        ValidateActor(actor);
        return await WriteGroupAsync(actor, write, token, IsolationLevel.Serializable, committed).ConfigureAwait(false);
    }

    private static async ValueTask<bool> LockRevisionAsync(DbConnection db, DbTransaction tx, GroupSnapshot before, CancellationToken token)
    {
        using var cmd = CreateCommand(db, tx, "UPDATE vega_groups SET revision=revision+1 WHERE name=@name AND revision=@revision");
        cmd.AddParameter("@name", before.Name);
        cmd.AddParameter("@revision", before.Revision);
        return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
    }

    private static Dictionary<string, PermissionEffect?> NormalizePermissions(IReadOnlyDictionary<string, PermissionEffect?> permissions)
    {
        var normalized = new Dictionary<string, PermissionEffect?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, effect) in permissions)
        {
            if (effect is not (PermissionEffect.Grant or PermissionEffect.Deny or null)) throw new ArgumentOutOfRangeException(nameof(permissions));
            normalized.Add(NormalizeName(name, nameof(permissions)), effect);
        }
        return normalized;
    }

    private static async Task WritePermissionsAsync(DbConnection db, DbTransaction tx, string group,
        IReadOnlyDictionary<string, PermissionEffect?> edits, CancellationToken token)
    {
        using var remove = CreateCommand(db, tx, "DELETE FROM vega_group_permissions WHERE group_name=@name AND permission=@permission");
        remove.AddParameter("@name", group);
        var removeKey = remove.AddParameter("@permission", "");
        using var add = CreateCommand(db, tx, "INSERT INTO vega_group_permissions (group_name,permission,effect) VALUES (@name,@permission,@effect)");
        add.AddParameter("@name", group);
        var addKey = add.AddParameter("@permission", "");
        var addEffect = add.AddParameter("@effect", 1);
        foreach (var (key, effect) in edits)
        {
            removeKey.Value = key;
            await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            if (effect is null) continue;
            addKey.Value = key;
            addEffect.Value = (int)effect;
            await add.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
}
