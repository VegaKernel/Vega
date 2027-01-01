using Microsoft.Data.Sqlite;
using Vega.Contracts.Players;
using Vega.Core.Authorization;
using NUnit.Framework;
using Vega.Contracts.Accounts;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Authorization;
using Vega.Contracts.Regions;
using Vega.Contracts.Moderation;
using Vega.Contracts.Worlds;
using Vega.Persistence.Sqlite;
using Vega.Persistence.Relational;

namespace Vega.Runtime.Tests.Persistence;

[TestFixture]
public sealed class SqliteVegaDatabaseTests
{
    private string testDirectory = null!;
    private string databasePath = null!;

    [SetUp]
    public void SetUp()
    {
        testDirectory = Path.Combine(
            Path.GetTempPath(),
            "Vega.Persistence.Tests",
            Guid.NewGuid().ToString("N"));
        databasePath = Path.Combine(testDirectory, "data", "vega.db");
    }

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(testDirectory))
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    private sealed class Sessions : IPlayerSessionLifecycle
    {
        public event Action<PlayerSessionOpened>? Opened { add { } remove { } }
        public event Action<PlayerSessionClosed>? Closed { add { } remove { } }
    }

    private SqliteConnection OpenWriter()
    {
        var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Cache = SqliteCacheMode.Shared
        }.ToString());
        writer.Open();
        return writer;
    }

    private static SqliteTransaction BlockGroupReads(SqliteConnection writer)
    {
        var transaction = writer.BeginTransaction();
        using var command = writer.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE vega_groups SET revision = revision WHERE name = 'default';";
        command.ExecuteNonQuery();
        return transaction;
    }

    [Test]
    public async Task ConcurrentLoginsShareRefreshAndWaitForTheirOwnMembership()
    {
        var db = await OpenAsync();
        var users = new List<AccountSnapshot>();
        for (int i = 0; i < 5; i++)
            users.Add((await db.Accounts.CreateAsync($"User{i}", "test strong password", "default", "operator")).After!);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int reads = 0;
        using var refresh = new AuthorizationSnapshotRefresh(db, () =>
        {
            if (Interlocked.Increment(ref reads) == 2) { entered.Set(); resume.Wait(5000); }
            return OpenWriter();
        });
        Task<AccountMutationResult> Login(AccountSnapshot user) =>
            db.Accounts.RecordLoginAsync(user.Name, DateTimeOffset.UtcNow, user.Revision, user.Name).AsTask();
        var first = Task.Run(() => Login(users[0]));
        Task<AccountMutationResult>[] others;
        try
        {
            Assert.That(entered.Wait(2500), Is.True);
            others = users.Skip(1).Select(Login).ToArray();
            Assert.That(others.All(t => !t.IsCompleted), Is.True);
        }
        finally { resume.Set(); }
        var results = await Task.WhenAll(others.Append(first)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(results.All(r => r.Succeeded), Is.True);
        Assert.That(refresh.Current.AccountIds, Is.EquivalentTo(users.Select(u => u.Id)));
        Assert.That(reads, Is.LessThan(users.Count + 1), "Expected fewer refreshes than login commits.");
    }

    [Test]
    public async Task DeletedAccountCannotJoinAfterARefreshThatOtherwiseSucceeded()
    {
        var db = await OpenAsync();
        var user = (await db.Accounts.CreateAsync("Fixture", "test strong password", "default", "operator")).After!;
        using var refresh = db.StartAuthorizationRefresh();
        // The login commits, then another server removes this account before the membership query.
        using var writer = OpenWriter();
        using var remove = writer.CreateCommand();
        remove.CommandText = "DELETE FROM vega_accounts WHERE id = @id;";
        remove.Parameters.AddWithValue("@id", user.Id.Value);
        int deleted = 0;
        ((IAccountChangeSource)db.Accounts).AccountChanged += change =>
        {
            if (change.Operation == "account.login") deleted = remove.ExecuteNonQuery();
        };
        var result = await db.Accounts.RecordLoginAsync(user.Name, DateTimeOffset.UtcNow, user.Revision, user.Name);
        Assert.That(deleted, Is.EqualTo(1));
        Assert.That(result.Succeeded, Is.False);
        Assert.That(((AuthorizationSnapshotRefresh)refresh).Current.Available, Is.True);
    }

    [Test]
    public async Task LoginCannotUsePreviousSnapshotAfterItsOwnRefreshFails()
    {
        var db = await OpenAsync();
        var user = (await db.Accounts.CreateAsync("Fixture", "test strong password", "default", "operator")).After!;
        ((IOnlineAccountRefreshSource)db.Accounts).OnlineAccountsRequested += () => [user];
        bool online = true;
        using var refresh = new AuthorizationSnapshotRefresh(db,
            () => online ? OpenWriter() : throw new InvalidOperationException("fixture unavailable"));
        Assert.That(refresh.Current.AccountIds, Does.Contain(user.Id));
        online = false;
        var result = await db.Accounts.RecordLoginAsync(user.Name, DateTimeOffset.UtcNow, user.Revision, user.Name);
        Assert.That(result.Succeeded, Is.False);
    }

    [Test]
    public async Task AuthorizationObserverFailureDoesNotPreventRecheckingKnownAccounts()
    {
        var db = await OpenAsync();
        db.ReconcileMs = 200;
        var group = await db.Authorization.CreateGroupWithPermissionsAsync("helper",
            new Dictionary<string, PermissionEffect?> { ["fixture.edit"] = PermissionEffect.Grant }, "operator");
        var account = (await db.Accounts.CreateAsync("Fixture", "test strong password", "helper", "operator")).After!;
        var external = await OpenAsync();
        var source = (IOnlineAccountRefreshSource)db.Accounts;
        source.OnlineAccountsRequested += () => [account];
        using var refresh = db.StartAuthorizationRefresh();
        var snapshots = (AuthorizationSnapshotRefresh)refresh;
        Assert.That(snapshots.Current.HasPermission("helper", "fixture.edit"), Is.True);
        source.OnlineAccountsRequested += () => throw new InvalidOperationException("broken observer");
        Assert.That((await external.Authorization.SetPermissionAsync("helper", "fixture.edit", PermissionEffect.Deny,
            group.After!.Revision, "operator")).Succeeded, Is.True);
        db.RequestAuthorizationRefresh();
        Assert.That(() => snapshots.Current.ResolveGroup(account.Id, "guest", false,
            DateTimeOffset.UtcNow), Is.EqualTo("helper").After(2500, 20));
        Assert.That(snapshots.Current.HasPermission("helper", "fixture.edit"), Is.False);
    }

    [Test]
    public async Task DelayedOnlineListCannotRemoveAConcurrentLogin()
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("Fixture", "test strong password", "default", "operator")).After!;
        var other = (await db.Accounts.CreateAsync("Second", "test strong password", "default", "operator")).After!;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var source = (IOnlineAccountRefreshSource)db.Accounts;
        using var refresh = db.StartAuthorizationRefresh();
        int reads = 0;
        source.OnlineAccountsRequested += () =>
        {
            int capture = Interlocked.Increment(ref reads);
            if (capture == 1) { entered.Set(); resume.Wait(5000); }
            return capture > 2 ? [account] : [];
        };
        db.RequestAuthorizationRefresh();
        var snapshots = (AuthorizationSnapshotRefresh)refresh;
        AuthorizationSnapshotRefresh.Snapshot login;
        try
        {
            Assert.That(entered.Wait(2500), Is.True);
            Assert.That((await db.Accounts.RecordLoginAsync(account.Name, DateTimeOffset.UtcNow, account.Revision,
                account.Name)).Succeeded, Is.True);
            // The worker captured its list before the login, but finishes after the one-second bridge.
            await Task.Delay(1100);
            // A later login already sees the first account in the online list.
            Assert.That((await db.Accounts.RecordLoginAsync(other.Name, DateTimeOffset.UtcNow, other.Revision,
                other.Name)).Succeeded, Is.True);
            login = snapshots.Current;
        }
        finally { resume.Set(); }
        Assert.That(() => snapshots.Current, Is.Not.SameAs(login).After(2500, 20));
        Assert.That(snapshots.Current.ResolveGroup(account.Id, "guest", false, DateTimeOffset.UtcNow),
            Is.EqualTo("default"));
    }

    [Test]
    public async Task StalledSessionObserverDoesNotRequireAPlayerCommandToRecoverOrRevokeGrants()
    {
        var db = await OpenAsync();
        db.ReconcileMs = 350;
        var group = await db.Authorization.CreateGroupWithPermissionsAsync("helper",
            new Dictionary<string, PermissionEffect?> { ["fixture.edit"] = PermissionEffect.Grant }, "operator");
        var account = (await db.Accounts.CreateAsync("Fixture", "test strong password", "helper", "operator")).After!;
        var external = await OpenAsync();
        using var pause = new ManualResetEventSlim(true);
        using var entered = new ManualResetEventSlim();
        var source = (IOnlineAccountRefreshSource)db.Accounts;
        source.OnlineAccountsRequested += () =>
        {
            if (!pause.IsSet) { entered.Set(); pause.Wait(10000); }
            return [account];
        };
        using var refresh = db.StartAuthorizationRefresh();
        using var auth = new PlayerSessionAuthorizationService(new Sessions());
        var player = new PlayerId(3);
        var session = PlayerSessionId.New();
        auth.ReplaceAccountGroup(player, "helper", db.Authorization, account.Id, db.RoleLeases, session);
        Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.True);
        pause.Reset();
        try
        {
            Assert.That(entered.Wait(3000), Is.True);
            // No command, chat message or permission read can trigger recovery in this interval.
            await Task.Delay(1100);
            Assert.That(auth.IsAwaitingRefresh(player, session), Is.False);
            Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.True);
            Assert.That((await external.Authorization.SetPermissionAsync("helper", "fixture.edit", PermissionEffect.Deny,
                group.After!.Revision, "operator")).Succeeded, Is.True);
            Assert.That(() => auth.GetEffectiveGroupName(player, session) == "helper" &&
                !auth.HasPermission(player, session, "fixture.edit"), Is.True.After(3000, 20));
            db.RequestAuthorizationRefresh();
            Assert.That(() => auth.GetEffectiveGroupName(player, session), Is.EqualTo("helper").After(3000, 20));
            Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.False);
        }
        finally { pause.Set(); }
    }

    [Test]
    public async Task InvalidatedMembershipCannotReuseOldGrantsAndRechecksRevocations()
    {
        var db = await OpenAsync();
        db.ReconcileMs = 350;
        var group = await db.Authorization.CreateGroupWithPermissionsAsync("helper",
            new Dictionary<string, PermissionEffect?> { ["fixture.edit"] = PermissionEffect.Grant }, "operator");
        var account = (await db.Accounts.CreateAsync("Fixture", "test strong password", "helper", "operator")).After!;
        using var pause = new ManualResetEventSlim(true);
        var source = (IOnlineAccountRefreshSource)db.Accounts;
        source.OnlineAccountsRequested += () => { pause.Wait(5000); return [account]; };
        using var refresh = db.StartAuthorizationRefresh();
        using var auth = new PlayerSessionAuthorizationService(new Sessions());
        var player = new PlayerId(3);
        var session = PlayerSessionId.New();
        auth.ReplaceAccountGroup(player, "helper", db.Authorization, account.Id, db.RoleLeases, session);
        Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.True);
        pause.Reset();
        try
        {
            using var writer = OpenWriter();
            using var transaction = BlockGroupReads(writer);
            db.RequestAuthorizationRefresh();
            Assert.That(auth.IsAwaitingRefresh(player, session), Is.True);
            var presentation = auth.GetChatGroup(player, session);
            Assert.That(presentation, Is.Null);
            Assert.That(auth.GetChatGroup(player, PlayerSessionId.New()), Is.Null);
            Assert.That(auth.GetEffectiveGroupName(player, session), Is.Null);
            Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.False);
            transaction.Rollback();
            var external = await OpenAsync();
            Assert.That((await external.Authorization.SetPermissionAsync("helper", "fixture.edit", PermissionEffect.Deny,
                group.After!.Revision, "operator")).Succeeded, Is.True);
            // Keep the online-session observer stopped. Recovery must read the new denial
            // from the DB and still resolve the player's actual group.
            Assert.That(() => !auth.IsAwaitingRefresh(player, session) &&
                !auth.HasPermission(player, session, "fixture.edit"), Is.True.After(3500, 20));
            Assert.That(auth.GetChatGroup(player, session)?.Name, Is.EqualTo("helper"));
            Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.False);
        }
        finally { pause.Set(); }
        Assert.That(() => auth.IsAwaitingRefresh(player, session), Is.False.After(4000, 25));
        Assert.That(auth.GetEffectiveGroupName(player, session), Is.EqualTo("helper"));
        Assert.That(auth.HasPermission(player, session, "fixture.edit"), Is.False);
    }

    [TestCase("item", "item")]
    [TestCase("projectile", "projectiles")]
    [TestCase("tile", "tiles")]
    public async Task ImportedRestrictionGrantsRespectExplicitDenials(string kind, string legacy)
    {
        var groups = (await OpenAsync()).Authorization;
        var current = $"vega.restrictions.bypass.{kind}";
        var old = $"vega.{legacy}.usebanned";
        var parent = await groups.CreateGroupWithPermissionsAsync("veteran",
            new Dictionary<string, PermissionEffect?> { [old] = PermissionEffect.Grant }, "operator");
        var child = await groups.CreateGroupAsync("junior", "veteran", "operator");
        Assert.That(groups.HasPermission("junior", current), Is.True);
        Assert.That(groups.HasPermission("junior", "vega.restrictions.bypass.*"), Is.False);
        await groups.SetPermissionAsync("junior", current, PermissionEffect.Deny, child.After!.Revision, "operator");
        Assert.That(groups.HasPermission("junior", current), Is.False);
        Assert.That(groups.HasPermission("veteran", current), Is.True);
        await groups.SetPermissionAsync("veteran", old, PermissionEffect.Deny, parent.After!.Revision, "operator");
        Assert.That(groups.HasPermission("veteran", current), Is.False);
    }

    [Test]
    public async Task RefreshFailureReportsLastSuccessfulAgeAndRecovers()
    {
        var db = await OpenAsync();
        db.ReconcileMs = 350;
        using var meter = new System.Diagnostics.Metrics.MeterListener();
        long failures = 0;
        double age = -1;
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Vega.Authorization") listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            if (instrument.Name == "vega.authorization.refresh.failures") Interlocked.Add(ref failures, value);
        });
        meter.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
        {
            if (instrument.Name == "vega.authorization.snapshot.age") age = value;
        });
        meter.Start();
        using var refresh = db.StartAuthorizationRefresh();
        var source = (IOnlineAccountRefreshSource)db.Accounts;
        static IReadOnlyList<AccountSnapshot> FailingSource() => throw new InvalidOperationException("fixture");
        source.OnlineAccountsRequested += FailingSource;
        try
        {
            using var writer = OpenWriter();
            using var transaction = BlockGroupReads(writer);
            Assert.That(() => Interlocked.Read(ref failures) > 0 && db.Authorization.HasPermission("superadmin", "test.permission"),
                Is.True.After(5000, 50));
            await Task.Delay(1100);
            meter.RecordObservableInstruments();
            Assert.That(age, Is.GreaterThanOrEqualTo(1d));
        }
        finally { source.OnlineAccountsRequested -= FailingSource; }
        db.RequestAuthorizationRefresh();
        Assert.That(() => db.Authorization.HasPermission("superadmin", "test.permission"), Is.True.After(5000, 50));
    }

    [Test]
    public async Task PermissionChecksKeepLastGoodSnapshotUntilInvalidationWithoutBlocking()
    {
        var db = await OpenAsync();
        db.ReconcileMs = 300;
        using var refresh = db.StartAuthorizationRefresh();
        Assert.That(db.Authorization.TryGetGroup("default", out _), Is.True);
        using var writer = OpenWriter();
        using (var transaction = BlockGroupReads(writer))
        {
            await Task.Delay(1300);
            var decision = Task.Run(() => (db.Authorization.TryGetGroup("default", out _),
                db.RoleLeases.TryFindActiveForPermission(new(1), DateTimeOffset.UtcNow, out _)));
            Assert.That(await decision.WaitAsync(TimeSpan.FromMilliseconds(800)), Is.EqualTo((true, true)));
            db.RequestAuthorizationRefresh();
            Assert.That(db.Authorization.TryGetGroup("default", out _), Is.False);
            transaction.Rollback();
        }
        Assert.That(() => db.Authorization.TryGetGroup("default", out _) &&
            db.RoleLeases.TryFindActiveForPermission(new(1), DateTimeOffset.UtcNow, out _),
            Is.True.After(5000, 50));
    }

    [Test]
    public async Task IdleWorkersDoNotRereadEverySecondAndNewWorldWakesImmediately()
    {
        var db = await OpenAsync();
        int reads = 0;
        ((IOnlineAccountRefreshSource)db.Accounts).OnlineAccountsRequested += () =>
        {
            Interlocked.Increment(ref reads);
            return [];
        };
        using var auth = db.StartAuthorizationRefresh();
        using var regions = db.StartRegionRefresh(WorldId.Primary);
        var remote = await OpenAsync();
        var created = await remote.Regions.CreateAsync(new("extra"), "zone", 10, 10, 20, 20, 1, null, "Server");
        Assert.That(created.Succeeded, Is.True);
        Assert.That(() => db.Regions.TrySnapshotRegions(new("extra"), out var list) && list.Count == 1, Is.True.After(2500, 20));
        await remote.Regions.DeleteAsync(created.After!, "Server");
        await Task.Delay(1700);
        Assert.That(Volatile.Read(ref reads), Is.EqualTo(1));
        Assert.That(db.Regions.TrySnapshotRegions(new("extra"), out var cached), Is.True);
        Assert.That(cached, Has.Count.EqualTo(1));
        db.RequestRegionRefresh();
        Assert.That(() => db.Regions.TrySnapshotRegions(new("extra"), out var list) && list.Count == 0, Is.True.After(2500, 20));
    }

    [Test]
    public void OutageGraceIsBoundedAndRetriesSlowDown()
    {
        var stale = new AuthorizationSnapshotRefresh.Snapshot(new([], 0), [], [],
            Environment.TickCount64 - SnapshotTiming.MaximumAgeMs);
        Assert.That(stale.IsFresh, Is.False);
        int retry = 0;
        foreach (int expected in new[] { 2000, 4000, 8000, 16000, 30000, 30000 })
        {
            int delay = SnapshotTiming.NextDelay(ref retry, false, SnapshotTiming.ReconcileMs);
            Assert.That(delay, Is.EqualTo(expected));
        }
        Assert.That(SnapshotTiming.NextDelay(ref retry, true, SnapshotTiming.ReconcileMs), Is.EqualTo(30000));
    }

    [Test]
    public async Task PermissionIndexResolvesExactRulesPrefixesAndWildcardsThroughInheritance()
    {
        var groups = (await OpenAsync()).Authorization;
        var rules = new Dictionary<string, PermissionEffect?>
        {
            ["*"] = PermissionEffect.Grant,
            ["world.*"] = PermissionEffect.Deny,
            ["world.edit.*"] = PermissionEffect.Grant,
            ["world.edit.spawn"] = PermissionEffect.Deny,
            ["world.read"] = PermissionEffect.Grant
        };
        var parent = await groups.CreateGroupWithPermissionsAsync("builder", rules, "operator");
        Assert.That(parent.Succeeded, Is.True);
        Assert.That((await groups.CreateGroupAsync("junior", "builder", "operator")).Succeeded, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(groups.HasPermission("junior", "chat"), Is.True);
            Assert.That(groups.HasPermission("junior", "world.move"), Is.False);
            Assert.That(groups.HasPermission("junior", "WORLD.EDIT.block"), Is.True);
            Assert.That(groups.HasPermission("junior", "world.edit.spawn"), Is.False);
            Assert.That(groups.HasPermission("junior", "world.read"), Is.True);
        });
        var denied = await groups.SetPermissionAsync("builder", "*", PermissionEffect.Deny, parent.After!.Revision, "operator");
        Assert.That(denied.Succeeded, Is.True);
        Assert.That(groups.HasPermission("junior", "world.read"), Is.False);
    }

    [Test]
    public async Task CleanDatabaseInitializesOneBaselineAndCanBeReopened()
    {
        SqliteVegaDatabase first = await OpenAsync();
        SqliteVegaDatabase second = await OpenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.SchemaVersion, Is.EqualTo(8));
            Assert.That(second.SchemaVersion, Is.EqualTo(8));
            Assert.That(first.DatabasePath, Is.EqualTo(Path.GetFullPath(databasePath)));
            Assert.That(File.Exists(databasePath), Is.True);
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_schema_history;"), Is.EqualTo(1));
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';"), Is.EqualTo(15));
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('vega_account_metadata','vega_account_login_profile','vega_mute_identity','vega_region_flags','vega_ssc_clock');"), Is.Zero);
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('vega_groups','vega_play_sessions','vega_accounts','vega_mutes','vega_plugin_documents','vega_homes');"), Is.EqualTo(6));
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'global_bans';"), Is.EqualTo(1));
            Assert.That(second.Authorization.SnapshotGroups(), Has.Count.EqualTo(10));
        });
    }

    [Test]
    public async Task ExclusiveRegionWritersAcrossTwoHostsCannotClaimTheSameCell()
    {
        var first = await OpenAsync();
        var second = await OpenAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RegionMutationResult> Reserve(IRegionService regions, string name, int x)
        {
            await gate.Task;
            return await regions.CreateExclusiveAsync(WorldId.Primary, name, x, 30, 5, 5, 0, "alice", "Server");
        }
        var pending = Task.WhenAll(Reserve(first.Regions, "home", 10), Reserve(second.Regions, "request", 14));
        gate.SetResult();
        var results = await pending;
        Assert.That(results.Count(r => r.Succeeded), Is.EqualTo(1));
        Assert.That(results.Single(r => !r.Succeeded).Code, Is.EqualTo("region.overlap"));
        var winner = results.Single(r => r.Succeeded).After!;
        var resize = await second.Regions.UpdateAsync(winner, new RegionUpdate(Height: 6) { RequireVacant = true }, "Server");
        Assert.That(resize.Succeeded, Is.True);
        var elsewhere = await first.Regions.CreateExclusiveAsync(new("other"), "separate", 10, 30, 10, 10, 0, null, "Server");
        Assert.That(elsewhere.Succeeded, Is.True);
    }

    [Test]
    public async Task RegionSnapshotSurvivesOutageButFailsClosedOnExplicitInvalidation()
    {
        var db = await OpenAsync();
        var world = WorldId.Primary;
        var created = await db.Regions.CreateAsync(world, "zone", 10, 10, 20, 20, 1, null, "Server");
        Assert.That(created.Succeeded, Is.True);
        db.ReconcileMs = 350;
        using var refresh = db.StartRegionRefresh(world);
        Assert.That(() => db.Regions.TrySnapshotRegions(world, out var view) && view.Count == 1,
            Is.True.After(5000, 50));
        Assert.That(db.Regions.TrySnapshotRegions(world, out var initial), Is.True);
        var local = await db.Regions.UpdateAsync(created.After!, new RegionUpdate(Flag: "build", FlagValue: true), "Server");
        Assert.That(local.Succeeded, Is.True);
        Assert.That(db.Regions.TrySnapshotRegions(world, out var afterLocal), Is.True);
        Assert.That(afterLocal.Single().Flags["build"], Is.True);
        var remote = await OpenAsync();
        var changed = await remote.Regions.UpdateAsync(local.After!, new RegionUpdate(Flag: "build", FlagValue: false), "Server");
        Assert.That(changed.Succeeded, Is.True);
        Assert.That(() => db.Regions.TrySnapshotRegions(world, out var view) &&
            view.Single().Revision == changed.After!.Revision && !view.Single().Flags["build"], Is.True.After(5000, 50));
        Assert.That(db.Regions.TrySnapshotRegions(world, out var ready), Is.True);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "ALTER TABLE vega_regions RENAME TO region_fault_fixture;";
        await command.ExecuteNonQueryAsync();
        try
        {
            await Task.Delay(1200);
            Assert.That(db.Regions.TrySnapshotRegions(world, out var retained), Is.True);
            Assert.That(retained.Single().Flags["build"], Is.False);
            db.RequestRegionRefresh();
            Assert.That(db.Regions.TrySnapshotRegions(world, out _), Is.False);
            // Snapshot content remains available for inspection, but the freshness flag prevents authorization.
            Assert.That(db.Regions.TrySnapshotRegions(world, out var stale), Is.False);
            Assert.That(stale.Single().Revision, Is.EqualTo(changed.After!.Revision));
        }
        finally
        {
            command.CommandText = "ALTER TABLE region_fault_fixture RENAME TO vega_regions;";
            await command.ExecuteNonQueryAsync();
        }
        Assert.That(() => db.Regions.TrySnapshotRegions(world, out var view) && view.Single().Revision == changed.After!.Revision,
            Is.True.After(5000, 50));
    }

    [Test]
    public async Task PreviousSchemaIsRejectedWithoutChangingData()
    {
        var db = await OpenAsync();
        await db.Authorization.CreateGroupAsync("preserve", "default", "Server");
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var sql = connection.CreateCommand();
            sql.CommandText = "UPDATE vega_schema_history SET version = 7;";
            await sql.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<InvalidDataException>(async () => await OpenAsync());
        Assert.That(ScalarInt64("SELECT version FROM vega_schema_history;"), Is.EqualTo(7));
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_groups WHERE name='preserve';"), Is.EqualTo(1));
    }

    [Test]
    public async Task ProviderNeutralImportPreservesIdentityAclCacheAndRevokedBans()
    {
        SqliteVegaDatabase database = await OpenAsync();
        Assert.That((await database.Authorization.CreateGroupAsync("builders", "default", "Server")).Succeeded, Is.True);
        await ExternalVegaDatabaseContractTests.AssertOfflineImportFamiliesAsync(database);
    }

    [Test]
    public async Task BaselinePresentationKeepsRevisionAuditAndPermissions()
    {
        SqliteVegaDatabase original = await OpenAsync();
        var created = await original.Authorization.CreateGroupAsync("builders", "default", "Server");
        Assert.That(created.Succeeded, Is.True);
        var migrated = await OpenAsync();
        Assert.That(migrated.SchemaVersion, Is.EqualTo(8));
        Assert.That(migrated.Authorization.TryGetGroup("builders", out var before), Is.True);
        Assert.That(before!.Presentation, Is.EqualTo(GroupChatPresentation.Default));
        var style = new GroupChatPresentation("[Builder] ", "!", "12ab34");
        var changed = await migrated.Authorization.SetPresentationAsync("builders", style, before.Revision, "Server");
        Assert.That(changed.Succeeded, Is.True);
        Assert.That(changed.After!.Revision, Is.EqualTo(before.Revision + 1));
        Assert.That(changed.After.Permissions, Is.EqualTo(before.Permissions));
        Assert.That(changed.After.ParentName, Is.EqualTo(before.ParentName));
        Assert.That((await migrated.Authorization.SetPresentationAsync("builders", GroupChatPresentation.Default, before.Revision, "Server")).Code,
            Is.EqualTo("group.revision-conflict"));
        Assert.That((await migrated.Authorization.SetPresentationAsync("builders", new("bad\ntext"), changed.After.Revision, "Server")).Code,
            Is.EqualTo("group.invalid-presentation"));
        var reopened = await OpenAsync();
        Assert.That(reopened.Authorization.TryGetGroup("builders", out var persisted), Is.True);
        Assert.That(persisted!.Presentation, Is.EqualTo(style with { Color = "12AB34" }));
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_groups WHERE chat_prefix='[Builder] ';"), Is.EqualTo(1));
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_administration_audit WHERE operation = 'group.presentation';"), Is.EqualTo(1));
        Assert.That((await reopened.Authorization.DeleteGroupAsync("builders", persisted.Revision, "Server")).Succeeded, Is.True);
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_groups WHERE chat_prefix='[Builder] ';"), Is.Zero);
    }

    [Test]
    public async Task DevelopmentSchemaIsRejectedWithoutChangingItsTablesOrRows()
    {
        var database = await OpenAsync();
        await database.Authorization.CreateGroupAsync("preserve", "default", "Server");
        // Simulate the old version-one marker in a fixture, never a real server database.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE vega_schema_history SET name = 'vega-1.0-baseline';";
            await command.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<InvalidDataException>(async () => await OpenAsync());
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_groups WHERE name = 'preserve';"), Is.EqualTo(1));
        Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_schema_history WHERE name = 'vega-1.0-baseline';"), Is.EqualTo(1));
    }

    [Test]
    public async Task OnlineBackupIsConsistentAndReopensIndependently()
    {
        SqliteVegaDatabase database = await OpenAsync();
        await database.Authorization.CreateGroupAsync("builders", "default", "Server");
        string backupPath = Path.Combine(testDirectory, "backup", database.BackupFileName);

        await database.WriteBackupAsync(backupPath);

        bool walCreatedByBackup = File.Exists(backupPath + "-wal");
        bool shmCreatedByBackup = File.Exists(backupPath + "-shm");
        await using var connection = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly");
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM vega_groups WHERE name = 'builders';";
        long groupCount = Convert.ToInt64(await command.ExecuteScalarAsync());
        Assert.Multiple(() =>
        {
            Assert.That(groupCount, Is.EqualTo(1));
            Assert.That(walCreatedByBackup, Is.False);
            Assert.That(shmCreatedByBackup, Is.False);
        });
    }

    [Test]
    public async Task AccountsGroupsPasswordsAndOptimisticRevisionsPersistAcrossRestart()
    {
        SqliteVegaDatabase database = await OpenAsync();
        var builders = await database.Authorization.CreateGroupAsync(
            "Builders",
            "default",
            "Server");
        var granted = await database.Authorization.SetPermissionAsync(
            "builders",
            "vega.world.build",
            PermissionEffect.Grant,
            builders.After!.Revision,
            "Server");
        var denied = await database.Authorization.SetPermissionAsync(
            "builders",
            "vega.world.destroy",
            PermissionEffect.Deny,
            granted.After!.Revision,
            "Server");
        var created = await database.Accounts.CreateAsync(
            "Alice",
            "correct horse battery staple",
            "builders",
            "Server");
        var conflict = await database.Accounts.SetCultureAsync(
            "alice",
            "ru-RU",
            expectedRevision: 999,
            "Server");
        var culture = await database.Accounts.SetCultureAsync(
            "alice",
            "ru-RU",
            created.After!.Revision,
            "Server");

        SqliteVegaDatabase reopened = await OpenAsync();
        var account = await reopened.Accounts.FindByNameAsync("ALICE");

        Assert.Multiple(() =>
        {
            Assert.That(denied.Succeeded, Is.True);
            Assert.That(reopened.Authorization.HasPermission("builders", "vega.world.build"), Is.True);
            Assert.That(reopened.Authorization.HasPermission("builders", "vega.world.destroy"), Is.False);
            Assert.That(conflict.Code, Is.EqualTo("account.revision-conflict"));
            Assert.That(culture.Succeeded, Is.True);
            Assert.That(account!.Culture, Is.EqualTo("ru-RU"));
            Assert.That(account.Revision, Is.EqualTo(2));
            Assert.That(reopened.Accounts.VerifyPasswordAsync(
                "alice",
                "correct horse battery staple").AsTask().Result, Is.True);
            Assert.That(reopened.Accounts.VerifyPasswordAsync("alice", "wrong password").AsTask().Result, Is.False);
            Assert.That(ScalarInt64("SELECT COUNT(*) FROM vega_administration_audit;"), Is.EqualTo(5));
        });
    }

    [Test]
    public async Task GroupInheritanceCyclesAreRejected()
    {
        SqliteVegaDatabase database = await OpenAsync();
        var first = await database.Authorization.CreateGroupAsync("first", "default", "Server");
        var second = await database.Authorization.CreateGroupAsync("second", "first", "Server");

        var cycle = await database.Authorization.SetParentAsync(
            "first",
            "second",
            first.After!.Revision,
            "Server");

        Assert.Multiple(() =>
        {
            Assert.That(second.Succeeded, Is.True);
            Assert.That(cycle.Succeeded, Is.False);
            Assert.That(cycle.Code, Is.EqualTo("group.inheritance-cycle"));
        });
    }

    [Test]
    public async Task TemporaryRoleLeaseReplacesAtomicallyPersistsAndRejectsStaleRevocation()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-23T12:00:00Z");
        SqliteVegaDatabase database = await OpenAsync();
        await database.Authorization.CreateGroupAsync("builder", "default", "Server");
        await database.Authorization.CreateGroupAsync("moderator", "default", "Server");
        var account = await database.Accounts.CreateAsync(
            "Alice",
            "correct horse battery staple",
            "default",
            "Server");

        var first = await database.RoleLeases.GrantAsync(
            account.After!.Id,
            "builder",
            now,
            now.AddHours(1),
            "Server");
        Assert.That(database.RoleLeases.FindActive(account.After.Id, now.AddTicks(-1)), Is.Null);
        Assert.That(database.RoleLeases.FindActive(account.After.Id, now)?.Id, Is.EqualTo(first.After!.Id));
        Assert.That(database.RoleLeases.FindActive(account.After.Id, now.AddHours(1)), Is.Null);
        var second = await database.RoleLeases.GrantAsync(
            account.After.Id,
            "moderator",
            now.AddMinutes(1),
            now.AddHours(2),
            "Server");
        RoleLeaseMutationResult stale = await database.RoleLeases.RevokeAsync(
            first.After!.Id,
            first.After.Revision,
            "stale-expiry");

        SqliteVegaDatabase reopened = await OpenAsync();
        RoleLeaseSnapshot? restored = reopened.RoleLeases.FindActive(account.After.Id, now.AddMinutes(2));
        RoleLeaseMutationResult revoked = await reopened.RoleLeases.RevokeAsync(
            second.After!.Id,
            second.After.Revision,
            "Server");

        Assert.Multiple(() =>
        {
            Assert.That(first.Succeeded, Is.True);
            Assert.That(second.Succeeded, Is.True);
            Assert.That(stale.Code, Is.EqualTo("role-lease.revision-conflict"));
            Assert.That(restored!.Id, Is.EqualTo(second.After.Id));
            Assert.That(restored.GroupName, Is.EqualTo("moderator"));
            Assert.That(reopened.RoleLeases.FindActive(account.After.Id, now.AddMinutes(2)), Is.Null);
            Assert.That(revoked.Succeeded, Is.True);
            Assert.That(reopened.RoleLeases.SnapshotActive(now.AddHours(3)), Is.Empty);
        });
    }

    [Test]
    public async Task AccountMutePersistsMatchesExpiresAndRevokesWithAudit()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var mute = new MuteSnapshot(
            MuteId.New(),
            MuteSubjectKind.Account,
            "Alice",
            "chat abuse",
            "Server",
            now,
            now.AddHours(2),
            1);
        SqliteVegaDatabase database = await OpenAsync();

        MuteMutationResult created = await database.Mutes.CreateAsync(mute);
        SqliteVegaDatabase reopened = await OpenAsync();
        MuteSnapshot? matched = reopened.Mutes.FindActive("DifferentPlayerName", "alice", now.AddMinutes(1));
        MuteMutationResult stale = await reopened.Mutes.RevokeAsync(
            mute.Id, expectedRevision: 9, "stale", now.AddMinutes(2));
        MuteMutationResult revoked = await reopened.Mutes.RevokeAsync(
            mute.Id, mute.Revision, "Server", now.AddMinutes(3));

        Assert.Multiple(() =>
        {
            Assert.That(created.Succeeded, Is.True);
            Assert.That(matched!.Reason, Is.EqualTo("chat abuse"));
            Assert.That(stale.Code, Is.EqualTo("mute.revision-conflict"));
            Assert.That(revoked.Succeeded, Is.True);
            Assert.That(reopened.Mutes.FindActive("Alice", "Alice", now.AddMinutes(4)), Is.Null);
            Assert.That(reopened.Mutes.SnapshotActive(now.AddHours(3)), Is.Empty);
        });
    }

    [Test]
    public async Task WorldScopedRegionsPersistPriorityAccessFlagsAndOptimisticRevision()
    {
        SqliteVegaDatabase database = await OpenAsync();
        WorldId world = new("arena");
        RegionMutationResult outer = await database.Regions.CreateAsync(
            world, "outer", 0, 0, 100, 100, 1, "alice", "Server");
        Assert.That(database.Regions.SnapshotRegions(world), Has.Count.EqualTo(1));
        RegionMutationResult inner = await database.Regions.CreateAsync(
            world, "inner", 10, 10, 20, 20, 5, "bob", "Server");
        Assert.That(database.Regions.SnapshotRegions(world), Has.Count.EqualTo(2));
        RegionMutationResult member = await database.Regions.SetAccessAsync(
            world,
            "inner",
            RegionAccessKind.Member,
            "alice",
            true,
            inner.After!.Revision,
            "Server");
        RegionMutationResult flagged = await database.Regions.UpdateAsync(
            world,
            "inner",
            new RegionUpdate(Flag: "build", FlagValue: false),
            member.After!.Revision,
            "Server");
        RegionSnapshot? cachedTop = database.Regions.FindTopRegion(world, 15, 15);
        RegionMutationResult conflict = await database.Regions.UpdateAsync(
            world,
            "inner",
            new RegionUpdate(Priority: 10),
            expectedRevision: 1,
            "Server");

        SqliteVegaDatabase reopened = await OpenAsync();
        RegionSnapshot? top = reopened.Regions.FindTopRegion(world, 15, 15);

        Assert.Multiple(() =>
        {
            Assert.That(outer.Succeeded, Is.True);
            Assert.That(flagged.Succeeded, Is.True);
            Assert.That(cachedTop!.Members, Does.Contain("alice"));
            Assert.That(cachedTop.Flags["build"], Is.False);
            Assert.That(conflict.Code, Is.EqualTo("region.revision-conflict"));
            Assert.That(top!.Name, Is.EqualTo("inner"));
            Assert.That(top.Priority, Is.EqualTo(5));
            Assert.That(top.Members, Does.Contain("alice"));
            Assert.That(top.Flags["build"], Is.False);
            Assert.That(reopened.Regions.SnapshotRegions(WorldId.Primary), Is.Empty);
        });
    }

    [Test]
    public async Task RegionLifecycleKeepsStableWorldIdentityOfflineOwnerAndConcurrentRevision()
    {
        SqliteVegaDatabase database = await OpenAsync();
        WorldId stableWorld = new("world-42");
        WorldId deletedWorld = new("world-to-delete");
        RegionMutationResult outer = await database.Regions.CreateAsync(
            stableWorld, "spawn", 0, 0, 100, 100, 1, "OfflineOwner", "Server");
        RegionMutationResult inner = await database.Regions.CreateAsync(
            stableWorld, "vip", 10, 10, 10, 10, 1, null, "Server");
        RegionMutationResult group = await database.Regions.SetAccessAsync(
            stableWorld, "vip", RegionAccessKind.Group, "builders", true,
            inner.After!.Revision, "Server");
        RegionMutationResult disposable = await database.Regions.CreateAsync(
            deletedWorld, "spawn", 0, 0, 20, 20, 1, null, "Server");

        Task<RegionMutationResult>[] competing =
        [
            database.Regions.UpdateAsync(stableWorld, "spawn", new RegionUpdate(Flag: "edit-a", FlagValue: true),
                outer.After!.Revision, "operator-a").AsTask(),
            database.Regions.UpdateAsync(stableWorld, "spawn", new RegionUpdate(Flag: "edit-b", FlagValue: true),
                outer.After!.Revision, "operator-b").AsTask()
        ];
        RegionMutationResult[] edits = await Task.WhenAll(competing);
        RegionMutationResult deleted = await database.Regions.DeleteAsync(
            deletedWorld, "spawn", disposable.After!.Revision, "Server");
        SqliteVegaDatabase reopened = await OpenAsync();

        Assert.Multiple(() =>
        {
            Assert.That(edits.Count(static edit => edit.Succeeded), Is.EqualTo(1));
            Assert.That(edits.Count(static edit => edit.Code == "region.revision-conflict"), Is.EqualTo(1));
            Assert.That(deleted.Succeeded, Is.True);
            Assert.That(reopened.Regions.SnapshotRegions(deletedWorld), Is.Empty);
            Assert.That(reopened.Regions.SnapshotRegions(stableWorld), Has.Count.EqualTo(2));
            Assert.That(reopened.Regions.SnapshotRegions(stableWorld).Single(region => region.Name == "spawn").Owner,
                Is.EqualTo("offlineowner"));
            Assert.That(reopened.Regions.FindTopRegion(stableWorld, 12, 12)!.Name, Is.EqualTo("vip"));
            Assert.That(group.After!.Groups, Does.Contain("builders"));
        });
    }

    [Test]
    public void DomainStoreCannotRunBeforeRequiredRuntimeInitialization()
    {
        SqliteVegaDatabase database = SqliteVegaDatabase.Create(
            new SqliteVegaDatabaseOptions(databasePath));

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            database.GlobalBans.SnapshotActive(DateTimeOffset.UtcNow))!;

        Assert.Multiple(() =>
        {
            Assert.That(database.IsReady, Is.False);
            Assert.That(error.Message, Does.Contain("has not completed runtime initialization"));
            Assert.That(File.Exists(databasePath), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(databasePath)!), Is.False);
        });
    }

    [Test]
    public async Task ActiveBanPersistsAcrossDatabaseReopen()
    {
        DateTimeOffset createdAt = DateTimeOffset.Parse("2026-08-20T12:00:00Z");
        GlobalBanCreated created = CreateBan(createdAt);
        SqliteVegaDatabase first = await OpenAsync();

        bool changed = await first.GlobalBans.ApplyCreatedAsync(created);
        SqliteVegaDatabase reopened = await OpenAsync();
        GlobalBanCreated[] active = reopened.GlobalBans
            .SnapshotActive(createdAt.AddMinutes(1))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(active, Has.Length.EqualTo(1));
            Assert.That(active[0], Is.EqualTo(created with { LocalTicketNumber = 1 }));
        });
    }

    [Test]
    public async Task FreshBaselineAssignsStableBanTicketsAcrossReopen()
    {
        var original = await OpenAsync();
        var existing = CreateBan(DateTimeOffset.UtcNow);
        await original.GlobalBans.ApplyCreatedAsync(existing);
        var reopened = await OpenAsync();
        Assert.That(reopened.GlobalBans.FindTicket(1)?.BanId, Is.EqualTo(existing.BanId));
        var second = existing with { BanId = GlobalBanId.New() };
        await reopened.GlobalBans.ApplyCreatedAsync(second);
        reopened = await OpenAsync();
        Assert.That(reopened.GlobalBans.FindTicket(2)?.BanId, Is.EqualTo(second.BanId));
        Assert.That(reopened.GlobalBans.FindTicket(1)?.BanId, Is.EqualTo(existing.BanId));
    }

    [Test]
    public async Task DuplicateAndStaleRevisionsDoNotOverwriteNewerState()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-20T12:00:00Z");
        GlobalBanCreated revisionTwo = CreateBan(now) with
        {
            Reason = "new reason",
            Revision = 2
        };
        GlobalBanCreated stale = CreateBan(now) with
        {
            Reason = "stale reason",
            Revision = 1
        };
        SqliteVegaDatabase database = await OpenAsync();

        bool initial = await database.GlobalBans.ApplyCreatedAsync(revisionTwo);
        bool duplicate = await database.GlobalBans.ApplyCreatedAsync(revisionTwo);
        bool staleChanged = await database.GlobalBans.ApplyCreatedAsync(stale);
        GlobalBanCreated active = database.GlobalBans.SnapshotActive(now)[0];

        Assert.Multiple(() =>
        {
            Assert.That(initial, Is.True);
            Assert.That(duplicate, Is.False);
            Assert.That(staleChanged, Is.False);
            Assert.That(active.Revision, Is.EqualTo(2));
            Assert.That(active.Reason, Is.EqualTo("new reason"));
        });
    }

    [Test]
    public async Task RevocationTombstoneSurvivesRestartAndRejectsOlderCreate()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-20T12:00:00Z");
        GlobalBanCreated created = CreateBan(now);
        var revoked = new GlobalBanRevoked(
            created.BanId,
            "console",
            now.AddMinutes(1),
            2);
        SqliteVegaDatabase first = await OpenAsync();

        Assert.That(await first.GlobalBans.ApplyRevokedAsync(revoked), Is.True);
        SqliteVegaDatabase reopened = await OpenAsync();
        bool staleCreateChanged = await reopened.GlobalBans.ApplyCreatedAsync(created);

        Assert.Multiple(() =>
        {
            Assert.That(staleCreateChanged, Is.False);
            Assert.That(reopened.GlobalBans.SnapshotActive(now.AddMinutes(2)), Is.Empty);
        });
    }

    [Test]
    public async Task ExpiredAndRevokedBansAreExcludedFromActiveSnapshot()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-20T12:00:00Z");
        SqliteVegaDatabase database = await OpenAsync();
        GlobalBanCreated expired = CreateBan(now.AddMinutes(-2)) with
        {
            ExpiresAt = now.AddMinutes(-1)
        };
        GlobalBanCreated revoked = CreateBan(now) with
        {
            BanId = GlobalBanId.New(),
            Subject = new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "192.0.2.4")
        };
        GlobalBanCreated active = CreateBan(now) with
        {
            BanId = GlobalBanId.New(),
            Subject = new GlobalBanSubject(GlobalBanSubjectKind.Network, "2001:db8::/48")
        };

        await database.GlobalBans.ApplyCreatedAsync(expired);
        await database.GlobalBans.ApplyCreatedAsync(revoked);
        await database.GlobalBans.ApplyRevokedAsync(new GlobalBanRevoked(
            revoked.BanId,
            "console",
            now.AddSeconds(1),
            2));
        await database.GlobalBans.ApplyCreatedAsync(active);

        Assert.That(database.GlobalBans.SnapshotActive(now), Is.EqualTo(new[] { active with { LocalTicketNumber = 3 } }));
    }

    [Test]
    public async Task DatabaseFromANewerVegaSchemaIsRejectedWithoutDowngrade()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE vega_schema_history (
                    version INTEGER NOT NULL PRIMARY KEY,
                    name TEXT NOT NULL,
                    applied_at_utc TEXT NOT NULL
                );
                INSERT INTO vega_schema_history VALUES (99, 'future', '2026-08-20T12:00:00Z');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await OpenAsync());

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("newer than supported schema"));
            Assert.That(ScalarInt64("SELECT MAX(version) FROM vega_schema_history;"), Is.EqualTo(99));
        });
    }

    private ValueTask<SqliteVegaDatabase> OpenAsync() =>
        SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(databasePath));

    private long ScalarInt64(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static GlobalBanCreated CreateBan(DateTimeOffset createdAt) =>
        new(
            new GlobalBanId(Guid.Parse("7d72b775-ded6-4426-bc5e-3d1f5fa46c04")),
            new GlobalBanSubject(GlobalBanSubjectKind.Account, "alice"),
            "test reason",
            "console",
            createdAt,
            createdAt.AddHours(1),
            1);
}
