extern alias LegacyBCrypt;
using NUnit.Framework;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Moderation;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Players;
using Vega.Persistence;
using Vega.Persistence.Sqlite;

namespace Vega.Runtime.Tests.Persistence;

[TestFixture]
public sealed class ExternalVegaDatabaseContractTests
{
    [TestCase("postgresql", "VEGA_TEST_POSTGRESQL")]
    [TestCase("mysql", "VEGA_TEST_MYSQL")]
    public async Task EmptyProviderInitializesOneBaselineReopensAndCreatesLogicalDump(
        string provider,
        string environmentVariable)
    {
        string? connectionString = Environment.GetEnvironmentVariable(environmentVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Ignore($"Set {environmentVariable} to run the disposable {provider} contract test.");
        }

        var options = VegaDatabaseOptions.Default with
        {
            Provider = provider,
            ConnectionString = connectionString
        };
        await AssertProviderContractAsync(options, TestContext.CurrentContext.WorkDirectory);
    }

    [Test]
    public async Task SqliteRunsTheSamePersistenceAndBackupContract()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sqlite-provider-contract", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await AssertProviderContractAsync(VegaDatabaseOptions.Default, root);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertProviderContractAsync(VegaDatabaseOptions options, string baseDirectory)
    {
        IVegaDatabase first = VegaDatabaseFactory.Create(options, baseDirectory);
        await first.InitializeAsync();
        Assert.That(await VegaDatabaseFactory.CanRestartAsync(options, baseDirectory, CancellationToken.None), Is.True);
        Assert.That(first.Authorization.SnapshotGroups().Select(group => (group.Name, group.ParentName)), Is.EquivalentTo(new (string, string?)[]
        {
            ("guest", null), ("default", "guest"), ("vip", "default"), ("newadmin", "vip"),
            ("admin", "newadmin"), ("trustedadmin", "admin"), ("owner", "trustedadmin"),
            ("insecure-guest", null), ("administrator", "default"), ("superadmin", null)
        }));
        Assert.That(first.Authorization.HasPermission("owner", "vega.admin.kick"), Is.True);
        Assert.That(first.Authorization.HasPermission("guest", "vega.commands.playing"), Is.True);
        Assert.That(first.Authorization.HasPermission("guest", "vega.players.platform.self"), Is.True);
        Assert.That(first.Authorization.HasPermission("guest", "vega.players.platform.others"), Is.False);
        Assert.That(first.Authorization.HasPermission("default", "vega.admin.kick"), Is.False);
        Assert.That(first.Authorization.HasPermission("insecure-guest", "vega.groups.manage"), Is.False);
        Assert.That(first.Authorization.TryGetGroup("vip", out var vip), Is.True);
        Assert.That((await first.Authorization.SetPermissionAsync("vip", "vega.world.renamenpc", PermissionEffect.Deny, vip!.Revision, "contract-test")).Succeeded, Is.True);
        var created = await first.Authorization.CreateGroupAsync("builders", "default", "contract-test");
        Assert.That(created.Succeeded, Is.True);
        var style = new GroupChatPresentation("[B] ", "!", "12AB34");
        var presentation = await first.Authorization.SetPresentationAsync("builders", style, created.After!.Revision, "contract-test");
        Assert.That(presentation.Succeeded, Is.True);
        var allowance = await first.Authorization.SetPermissionAsync("builders", "vega.restrictions.allow.item.8",
            PermissionEffect.Grant, presentation.After!.Revision, "contract-test");
        Assert.That(allowance.Succeeded, Is.True);
        await AssertOfflineImportFamiliesAsync(first);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var importedAccount = first.Accounts.SnapshotAccounts().Single();
        var loggedIn = await first.Accounts.RecordLoginWithConnectionAsync(importedAccount.Name, now, importedAccount.Revision, "contract-test", "192.0.2.25", "contract-uuid");
        Assert.That(loggedIn.Succeeded, Is.True);
        Assert.That(await first.PluginData.CommitAsync("contract-plugin",
            [new("wallets", "account-1", 0, "100"), new("wallets", "account-2", 0, "10")]), Is.True);
        Assert.That(await first.PluginData.CommitAsync("contract-plugin",
            [new("wallets", "account-1", 1, "80"), new("wallets", "account-2", 2, "30")]), Is.False);
        var lease = await first.RoleLeases.GrantAsync(first.Accounts.SnapshotAccounts().Single().Id,
            "builders", now, now.AddHours(2), "contract-test");
        Assert.That(lease.Succeeded, Is.True);
        var mute = new MuteSnapshot(MuteId.New(), MuteSubjectKind.Account, "fixture-user", "fixture",
            "contract-test", now, now.AddHours(2), 1) { IpAddress = "192.0.2.25", Uuid = "contract-uuid" };
        Assert.That((await first.Mutes.CreateAsync(mute)).Succeeded, Is.True);
        var region = await first.Regions.CreateAsync(WorldId.Primary, "build-zone", 100, 100, 10, 10, 1, null, "contract-test");
        Assert.That(region.Succeeded, Is.True);
        var overlap = await first.Regions.CreateExclusiveAsync(WorldId.Primary, "blocked", 109, 109, 2, 2, 0, null, "contract-test");
        Assert.That(overlap.Code, Is.EqualTo("region.overlap"));
        var adjacent = await first.Regions.CreateExclusiveAsync(WorldId.Primary, "next", 110, 100, 10, 10, 0, null, "contract-test");
        Assert.That(adjacent.Succeeded, Is.True);
        var conflict = await first.Regions.UpdateAsync(adjacent.After!, new RegionUpdate(X: 109) { RequireVacant = true }, "contract-test");
        Assert.That(conflict.Code, Is.EqualTo("region.overlap"));
        Assert.That((await first.Regions.DeleteAsync(adjacent.After!, "contract-test")).Succeeded, Is.True);
        var access = await first.Regions.SetAccessAsync(WorldId.Primary, "build-zone", RegionAccessKind.Group,
            "builders", true, region.After!.Revision, "contract-test");
        Assert.That(access.Succeeded, Is.True);
        var renamed = await first.Regions.RenameAsync(WorldId.Primary, "build-zone", "new-zone", access.After!.Revision, "contract-test");
        Assert.That(renamed.Succeeded, Is.True);

        var accountId = first.Accounts.SnapshotAccounts().Single().Id;
        Guid homeWorld = Guid.NewGuid();
        Assert.That(await first.Homes.SetAsync(new(accountId, WorldId.Primary, homeWorld, "base", new(1400, 1600)), 1), Is.EqualTo(HomeWriteResult.Applied));
        Assert.That(await first.Homes.SetAsync(new(accountId, WorldId.Primary, homeWorld, "second", new(1400, 1600)), 1), Is.EqualTo(HomeWriteResult.LimitReached));
        var tenure = new PlayerPlaytimeCheckpoint(Guid.NewGuid(), accountId, PlayerSessionId.New(), WorldId.Primary,
            now, TimeSpan.FromSeconds(40), false);
        var arena = tenure with { AuthenticationId = Guid.NewGuid(), SessionId = PlayerSessionId.New(), WorldId = new("Arena"),
            Elapsed = TimeSpan.FromSeconds(80), Ended = true };
        await first.Playtime.WriteAsync([tenure, arena]);
        await first.Playtime.WriteAsync([tenure with { Elapsed = TimeSpan.FromSeconds(70) }, tenure]);
        await first.Playtime.WriteAsync([tenure with { Elapsed = TimeSpan.FromSeconds(90), Ended = true }]);
        await first.Playtime.WriteAsync([tenure with { Elapsed = TimeSpan.FromSeconds(120) }, arena, arena with { WorldId = new("foreign") }]);

        IVegaDatabase reopened = VegaDatabaseFactory.Create(options, baseDirectory);
        await reopened.InitializeAsync();
        var accountPage = await reopened.Accounts.ReadPageAsync(1, 8);
        Assert.That(accountPage.Total, Is.EqualTo(1));
        Assert.That((await reopened.Accounts.ReadPageAsync(int.MaxValue, 8)).Accounts, Is.Empty);
        var returning = accountPage.Accounts.Single();
        var related = await reopened.Accounts.FindRelatedAccountsAsync(System.Net.IPAddress.Parse("192.0.2.25"), "contract-uuid", 1, 8);
        Assert.That(related.Total, Is.EqualTo(1));
        Assert.That(related.Names, Is.EqualTo(new[] { returning.DisplayName }));
        Assert.That((await reopened.Accounts.FindRelatedAccountsAsync(null, "CONTRACT-UUID", 1, 8)).Total, Is.Zero);
        Assert.That((await reopened.Accounts.FindRelatedAccountsAsync(System.Net.IPAddress.Parse("192.0.2.2"), null, 1, 8)).Total, Is.Zero);
        Assert.That(await reopened.Accounts.IsKnownConnectionAsync(returning, "192.0.2.25", "contract-uuid"), Is.True);
        Assert.That(await reopened.Accounts.IsKnownConnectionAsync(returning, "192.0.2.25", "CONTRACT-UUID"), Is.False);
        Assert.That(await reopened.Accounts.IsKnownConnectionAsync(returning, "192.0.2.26", "contract-uuid"), Is.False);
        await VerifySandboxCharacters(first, reopened);
        Assert.That((await reopened.Homes.FindAsync(accountId, WorldId.Primary, homeWorld, "BASE"))?.Position, Is.EqualTo(new PlayerPosition(1400, 1600)));
        Assert.That((await reopened.PluginData.ReadAsync("Contract-Plugin", "wallets", "account-1"))?.Json, Is.EqualTo("100"));
        Assert.That(await reopened.PluginData.ReadAsync("other-plugin", "wallets", "account-1"), Is.Null);
        Assert.That((await reopened.PluginData.ListAsync("contract-plugin", "wallets", "account-1", 1)).Single().Key, Is.EqualTo("account-2"));
        Assert.That(await reopened.Playtime.ReadAsync(accountId, WorldId.Primary), Is.EqualTo(new PlayerPlaytimeSummary(
            accountId, WorldId.Primary, TimeSpan.FromSeconds(170), TimeSpan.FromSeconds(90), 2, 1)));
        Assert.That((await reopened.Playtime.ReadAsync(accountId, new("arena"))).InWorld, Is.EqualTo(TimeSpan.Zero));
        Assert.That((await reopened.Playtime.ReadAsync(accountId, new("Arena"))).InWorld, Is.EqualTo(TimeSpan.FromSeconds(80)));
        string directory = Path.Combine(Path.GetTempPath(), "vega-external-dump-tests", Guid.NewGuid().ToString("N"));
        string dump = Path.Combine(directory, reopened.BackupFileName);
        try
        {
            await reopened.WriteBackupAsync(dump);
            Assert.Multiple(() =>
            {
                Assert.That(first.SchemaVersion, Is.EqualTo(8));
                Assert.That(reopened.SchemaVersion, Is.EqualTo(8));
                Assert.That(created.Succeeded, Is.True);
                Assert.That(reopened.Authorization.HasPermission("vip", "vega.world.renamenpc"), Is.False);
                Assert.That(reopened.Authorization.SnapshotGroups().Any(group => group.Name == "builders"), Is.True);
                Assert.That(reopened.Authorization.SnapshotGroups().Single(group => group.Name == "builders").Presentation, Is.EqualTo(style));
                Assert.That(reopened.Authorization.HasPermission("builders", "vega.restrictions.allow.item.8"), Is.True);
                var persistedRegion = reopened.Regions.SnapshotRegions(WorldId.Primary).Single(entry => entry.Name == "new-zone");
                Assert.That(persistedRegion.Id, Is.EqualTo(region.After.Id));
                Assert.That(persistedRegion.Groups, Does.Contain("builders"));
                Assert.That(reopened.Accounts.SnapshotAccounts().Single().Id.Value, Is.EqualTo(42));
                Assert.That(reopened.RoleLeases.FindActive(first.Accounts.SnapshotAccounts().Single().Id, now)!.Id,
                    Is.EqualTo(lease.After!.Id));
                Assert.That(reopened.Mutes.FindActive("other-name", "fixture-user", now)!.Id, Is.EqualTo(mute.Id));
                Assert.That(reopened.Mutes.FindActive("different-name", null, "192.0.2.25", null, now)!.Id, Is.EqualTo(mute.Id));
                Assert.That(reopened.Mutes.FindActive("different-name", null, null, "contract-uuid", now)!.Id, Is.EqualTo(mute.Id));
                Assert.That(reopened.Accounts.SnapshotAccounts().Single().LastKnownIp, Is.EqualTo("192.0.2.25"));
                var imported = reopened.Regions.SnapshotRegions(WorldId.Primary).Single(entry => entry.Name == "imported-zone");
                Assert.That(imported.Id, Is.EqualTo(91));
                Assert.That(imported.Owner, Is.EqualTo("fixture-user"));
                Assert.That(imported.Members, Does.Contain("fixture-user"));
                Assert.That(imported.Groups, Does.Contain("builders"));
                Assert.That(new FileInfo(dump).Length, Is.GreaterThan(0));
            });
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        // A post-commit snapshot refresh must also work with a single pooled connection.
        if (options.ConnectionString is { } connectionString)
        {
            var singleConnection = new DbConnectionStringBuilder { ConnectionString = connectionString };
            singleConnection["Maximum Pool Size"] = 1;
            reopened = VegaDatabaseFactory.Create(options with { ConnectionString = singleConnection.ConnectionString }, baseDirectory);
            await reopened.InitializeAsync();
        }
        using (var permissions = reopened.StartAuthorizationRefresh())
            await AssertGroupEditingAsync(reopened, now);
        await AssertPreviousSchemaRejectedAsync(reopened, options, baseDirectory);
    }

    private static async Task AssertPreviousSchemaRejectedAsync(IVegaDatabase database, VegaDatabaseOptions options, string baseDirectory)
    {
        await using DbConnection connection = database is SqliteVegaDatabase sqlite
            ? new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlite.DatabasePath }.ToString())
            : options.Provider == "mysql" ? new MySqlConnector.MySqlConnection(options.ConnectionString)
            : new Npgsql.NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync();
        using var sql = connection.CreateCommand();
        sql.CommandText = "UPDATE vega_schema_history SET version=7;";
        await sql.ExecuteNonQueryAsync();
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await VegaDatabaseFactory.CanRestartAsync(options, baseDirectory, CancellationToken.None));
            var unsupported = VegaDatabaseFactory.Create(options, baseDirectory);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await unsupported.InitializeAsync());
            sql.CommandText = "SELECT version FROM vega_schema_history;";
            Assert.That(Convert.ToInt32(await sql.ExecuteScalarAsync()), Is.EqualTo(7));
        }
        finally
        {
            // Only restore the disposable test marker; subsequent external tests reuse this schema.
            sql.CommandText = "UPDATE vega_schema_history SET version=8;";
            await sql.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertGroupEditingAsync(IVegaDatabase database, DateTimeOffset now)
    {
        var groups = database.Authorization;
        var account = database.Accounts.SnapshotAccounts().Single();
        var lease = database.RoleLeases.FindActive(account.Id, now)!;
        Assert.That(groups.TryGetGroup("builders", out var builders), Is.True);
        Assert.That((await groups.DeleteGroupAsync("builders", builders!.Revision, "operator")).Code, Is.EqualTo("group.in-use"));
        Assert.That((await groups.DeleteGroupAsync("superadmin", 1, "operator")).Code, Is.EqualTo("group.reserved-name"));
        var child = await groups.CreateGroupAsync("builders-child", "builders", "operator");
        var edits = new Dictionary<string, PermissionEffect?> { ["build.large"] = PermissionEffect.Grant, ["build.here"] = PermissionEffect.Deny };
        var revisions = new Dictionary<string, long> { ["builders"] = builders!.Revision, ["builders-child"] = child.After!.Revision + 1 };
        Assert.That((await groups.SetPermissionsAsync(revisions, edits, "operator")).Succeeded, Is.False);
        Assert.That(groups.TryGetGroup("builders", out var rolledBack), Is.True);
        Assert.That(rolledBack!.Revision, Is.EqualTo(builders.Revision));
        Assert.That(rolledBack.Permissions, Does.Not.Contain("build.large"));
        revisions["builders-child"] = child.After.Revision;
        Assert.That((await groups.SetPermissionsAsync(revisions, edits, "operator")).Succeeded, Is.True);
        var original = database.Regions.SnapshotRegions(WorldId.Primary).Single(g => g.Name == "new-zone");
        var preexisting = await database.Regions.SetAccessAsync(WorldId.Primary, original.Name, RegionAccessKind.Group,
            "architects", true, original.Revision, "operator");
        Assert.That(preexisting.Succeeded, Is.True);
        var notifications = new List<string>();
        ((IAccountChangeSource)database.Accounts).AccountChanged += change =>
        {
            var persisted = database.Accounts.SnapshotAccounts().Single(member => member.Id == account.Id);
            notifications.Add($"{change.Operation}:{change.After!.GroupName}:{persisted.GroupName}");
        };
        ((IGroupChangeSource)groups).GroupChanged += change =>
            notifications.Add($"{change.Operation}:{change.After!.Name}");
        Assert.That((await groups.RenameGroupAsync("builders", "builders-child", builders.Revision + 1, "operator")).Succeeded, Is.False);
        Assert.That(notifications, Is.Empty);
        Assert.That((await groups.RenameGroupAsync("builders", "architects", builders.Revision + 1, "operator")).Succeeded, Is.True);
        Assert.That(notifications, Is.EqualTo(new[]
        {
            "account.group:architects:architects", "group.renamed:architects", "group.parent:builders-child"
        }));
        Assert.That(groups.TryGetGroup("builders", out _), Is.False);
        Assert.That(groups.TryGetGroup("architects", out var renamed), Is.True);
        Assert.That(renamed!.Presentation, Is.EqualTo(builders.Presentation));
        Assert.That(renamed.DeniedPermissions, Does.Contain("build.here"));
        Assert.That(groups.TryGetGroup("builders-child", out var childAfter), Is.True);
        Assert.That(childAfter!.ParentName, Is.EqualTo("architects"));
        Assert.That(groups.HasPermission("builders-child", "vega.restrictions.allow.item.8"), Is.True);
        Assert.That((await database.Accounts.FindByNameAsync(account.Name))!.GroupName, Is.EqualTo("architects"));
        var leaseAfter = database.RoleLeases.FindActive(account.Id, now)!;
        Assert.That(leaseAfter.Id, Is.EqualTo(lease.Id));
        Assert.That(leaseAfter.GroupName, Is.EqualTo("architects"));
        foreach (var region in database.Regions.SnapshotRegions(WorldId.Primary))
            Assert.That(region.Groups, Is.EquivalentTo(new[] { "architects" }));
    }

    private static async Task VerifySandboxCharacters(IVegaDatabase first, IVegaDatabase second)
    {
        ISandboxSscStore a = first.SandboxCharacters, b = second.SandboxCharacters;
        string account = "SSC-" + Guid.NewGuid().ToString("N");
        var arena = new WorldId("Arena-" + account);
        var now = DateTimeOffset.UtcNow;
        var lifetime = TimeSpan.FromMinutes(1);
        const SandboxSscMode shared = SandboxSscMode.Inherit, copied = SandboxSscMode.CopyOnEnter;
        // Race two separate database objects. Both writers expect the absence of a character.
        var writers = await Task.WhenAll(Task.Run(() => a.Save(account, WorldId.Primary, shared, "start", 0, now)),
            Task.Run(() => b.Save(account.ToLowerInvariant(), WorldId.Primary, shared, "start", 0, now)));
        Assert.That(writers.Count(w => w.IsSuccess), Is.EqualTo(1));
        Assert.That(writers.Count(w => w.Status == SandboxSscWriteStatus.Conflict), Is.EqualTo(1));
        long revision = writers.Single(w => w.IsSuccess).State!.Revision;
        Assert.That(b.SaveCheckpoint(account, arena, shared, "start", revision, now.AddSeconds(1)).State!.Revision, Is.EqualTo(revision));

        Guid Prepare() => a.PrepareTransfer(account, WorldId.Primary, arena, shared, copied, now, lifetime).Lease!.LeaseId;
        Guid stale = Prepare();
        Assert.That(b.StageTransferState(stale, account, "staged", now).Accepted, Is.True);
        Assert.That(a.Save(account, arena, copied, "other", 0, now).IsSuccess, Is.True);
        Assert.That(b.CommitTransfer(stale, account, arena, now).ErrorCode, Is.EqualTo("sandbox.ssc.revision_conflict"));
        Assert.That(a.Read(account, WorldId.Primary, shared)!.Payload, Is.EqualTo("start"));
        Guid lease = Prepare();
        Assert.That(b.StageTransferState(lease, account, "arrived", now).Accepted, Is.True);
        Assert.That(a.CommitTransfer(lease, account, new("other"), now).ErrorCode, Is.EqualTo("sandbox.ssc.lease_mismatch"));
        Assert.That(a.CommitTransfer(lease, account, arena, now).Accepted, Is.True);
        Assert.That(b.CommitTransfer(lease, account, arena, now).ErrorCode, Is.EqualTo("sandbox.ssc.lease_missing"));
        Assert.That(b.Read(account, arena, copied)!.Payload, Is.EqualTo("arrived"));
        Assert.That(b.Read(account, WorldId.Primary, shared)!.Payload, Is.EqualTo("arrived"));
        var local = b.Read(account, arena, copied)!;
        var leave = b.PrepareTransfer(account, arena, WorldId.Primary, copied, shared, now, lifetime).Lease!;
        Assert.That(a.StageTransferState(leave.LeaseId, account, "private", now).Accepted, Is.True);
        Assert.That(a.Save(account, arena, copied, "private", local.Revision, now).IsSuccess, Is.True);
        Assert.That(b.CommitTransfer(leave.LeaseId, account, WorldId.Primary, now).Accepted, Is.True);
        Assert.That(a.Read(account, WorldId.Primary, shared)!.Payload, Is.EqualTo("arrived"));
        Assert.That(b.StageTransferState(stale, account, "late", now + lifetime).ErrorCode, Is.EqualTo("sandbox.ssc.lease_missing"));
        var beforeDelete = a.Read(account, arena, copied)!;
        Assert.That(a.DeleteWorldState(new(arena.Value.ToLowerInvariant())), Is.EqualTo(1));
        var recreated = b.Save(account, arena, copied, "recreated", 0, now).State!;
        Assert.That(recreated.Revision, Is.Not.EqualTo(beforeDelete.Revision));
        Assert.That(a.Save(account, arena, copied, "stale", beforeDelete.Revision, now).Status, Is.EqualTo(SandboxSscWriteStatus.Conflict));
        var unrelated = account + "-independent";
        var simultaneous = await Task.WhenAll(
            Task.Run(() => a.Save(account, arena, copied, "new-revision", recreated.Revision, now)),
            Task.Run(() => b.Save(unrelated, arena, copied, "other", 0, now)));
        Assert.That(simultaneous.All(result => result.IsSuccess), Is.True);
        Assert.That(simultaneous[0].State!.Revision, Is.EqualTo(recreated.Revision + 1));
        var checkpoints = await Task.WhenAll(
            Task.Run(() => a.SaveCheckpoint(account, arena, copied, "new-revision", simultaneous[0].State!.Revision, now)),
            Task.Run(() => a.SaveCheckpoint(unrelated, arena, copied, "changed", simultaneous[1].State!.Revision, now)));
        Assert.That(checkpoints[0].State!.Revision, Is.EqualTo(simultaneous[0].State!.Revision));
        Assert.That(checkpoints[1].State!.Revision, Is.GreaterThan(simultaneous[1].State!.Revision));
        Assert.That(b.Read(unrelated, arena, copied)!.Payload, Is.EqualTo("changed"));
        Assert.That(a.SaveCheckpoint(account, arena, copied, "new-revision", recreated.Revision, now).Status,
            Is.EqualTo(SandboxSscWriteStatus.Conflict));
        Assert.That(a.DeleteWorldState(arena), Is.EqualTo(2));
        Assert.That(b.Read(account, arena, copied), Is.Null);
        Assert.That(b.DeleteWorldState(new("PRIMARY")), Is.Zero);

        // An import conflict must roll back earlier inserts in the same batch.
        string other = "SSC-import-" + account;
        Assert.Throws<InvalidDataException>(() => ((IVegaOfflineImport)first).ImportPrimaryCharacters(
            new Dictionary<string, string> { [other] = "new", [account] = "conflict" }, now));
        Assert.That(b.Read(other, WorldId.Primary, shared), Is.Null);
    }

    internal static async Task AssertOfflineImportFamiliesAsync(IVegaDatabase database)
    {
        Assert.That(database, Is.InstanceOf<IVegaOfflineImport>());
        var import = (IVegaOfflineImport)database;
        const string password = "test-only-provider-fixture";
        var hash = LegacyBCrypt::BCrypt.Net.BCrypt.HashPassword(password, 4);
        var account = new LegacyAccountImport(42, "fixture-user", "builders", hash, null);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportAccountsAsync(
            [account, new LegacyAccountImport(43, "unmapped-user", "unknown-group", hash, null)]));
        Assert.That(database.Accounts.SnapshotAccounts(), Is.Empty);
        Assert.That(await import.ImportAccountsAsync([account]), Is.EqualTo(1));
        Assert.That(database.Accounts.SnapshotAccounts().Single().Id.Value, Is.EqualTo(42));
        Assert.That(await database.Accounts.VerifyPasswordAsync("fixture-user", password), Is.True);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportAccountsAsync([account]));

        var region = new RegionSnapshot(91, "imported-zone", 10, 20, 30, 40, "FIXTURE-USER")
        {
            Priority = 5,
            Members = new HashSet<string> { "FIXTURE-USER" },
            Groups = new HashSet<string> { "Builders" },
            Flags = new Dictionary<string, bool> { ["protected"] = true }
        };
        // Initialization has already populated the primary-region cache.
        Assert.That(database.Regions.SnapshotRegions(WorldId.Primary), Is.Empty);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportPrimaryRegionsAsync(
            [region, region with { Id = 92, Name = "invalid-zone", Owner = "unknown-account" }]));
        Assert.That(database.Regions.SnapshotRegions(WorldId.Primary), Is.Empty);
        var sandboxWorld = new WorldId("import-contract-sandbox");
        var sandbox = await database.Regions.CreateAsync(sandboxWorld, "sandbox-zone", 1, 1, 10, 10, 1, null, "contract-test");
        Assert.That(sandbox.Succeeded, Is.True);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportPrimaryRegionsAsync(
            [region with { Id = sandbox.After!.Id }]));
        Assert.That(database.Regions.SnapshotRegions(sandboxWorld).Single().Id, Is.EqualTo(sandbox.After!.Id));
        // The initial rows and ACLs must be rolled back even when a later SQL
        // constraint fails after insert. Canonical names collapse these two entries.
        await Assert.CatchAsync<DbException>(async () => await import.ImportPrimaryRegionsAsync(
            [region, region with { Id = 92, Name = "duplicate-acl-zone", Members = new HashSet<string>(StringComparer.Ordinal)
                { "fixture-user", "FIXTURE-USER" } }]));
        Assert.That(database.Regions.SnapshotRegions(WorldId.Primary), Is.Empty);
        Assert.That(await import.ImportPrimaryRegionsAsync([region]), Is.EqualTo(1));
        var imported = database.Regions.SnapshotRegions(WorldId.Primary).Single();
        Assert.That(imported.Id, Is.EqualTo(91));
        Assert.That(imported.Members, Does.Contain("fixture-user"));
        Assert.That(imported.Groups, Does.Contain("builders"));
        Assert.That(imported.Flags["protected"], Is.True);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportPrimaryRegionsAsync([region]));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var ban = new GlobalBanCreated(new GlobalBanId(Guid.NewGuid()),
            new GlobalBanSubject(GlobalBanSubjectKind.PlayerName, "fixture-user") { AdditionalIp = "192.0.2.77" }, "test", "operator", now, now.AddDays(1), 1);
        var other = ban with { BanId = new GlobalBanId(Guid.NewGuid()), Reason = "other fixture" };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await import.ImportBansAsync([ban, ban]));
        Assert.That(await import.ImportBansAsync([ban, other]), Is.EqualTo(2));
        var tickets = (await database.GlobalBans.SnapshotActiveAsync(now)).Where(b => b.BanId == ban.BanId || b.BanId == other.BanId)
            .Select(b => b.LocalTicketNumber).ToArray();
        Assert.That(tickets, Has.Length.EqualTo(2));
        Assert.That(tickets, Is.Unique);
        Assert.That(tickets.All(t => t > 0), Is.True);
        long ticket = database.GlobalBans.SnapshotActive(now).Single(row => row.BanId == ban.BanId).LocalTicketNumber!.Value;
        Assert.That(await database.GlobalBans.ApplyRevokedAsync(new(ban.BanId, "operator", now, 2)), Is.True);
        Assert.That(database.GlobalBans.FindTicket(ticket)?.ExpiresAt, Is.EqualTo(now));
        Assert.That(await import.ImportBansAsync([ban with { Revision = 3 }, other with { Reason = "must not replace", Revision = 3 }]), Is.Zero);
        var active = await database.GlobalBans.SnapshotActiveAsync(now);
        Assert.That(active.Any(row => row.BanId == ban.BanId), Is.False);
        Assert.That(active.Single(row => row.BanId == other.BanId).Subject.AdditionalIp, Is.EqualTo("192.0.2.77"));
        Assert.That(active.Single(row => row.BanId == other.BanId).Reason, Is.EqualTo(other.Reason));
    }
}
