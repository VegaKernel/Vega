using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Localization;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Sandboxes;
using Vega.Terraria.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Authorization;
using Vega.Core.Bans;
using Vega.Core.Commands;
using Vega.Core.Commands.Players;
using Vega.Contracts.Commands;
using Vega.Modules.Administration;
using Vega.Core.Localization;
using Vega.Core.Modules;
using Vega.Persistence.Sqlite;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PlayerAccountSessionServiceTests
{
    private string testDirectory = null!;

    [Test]
    public async Task SuperUserIsSessionBoundAndSudoElevatesOnlyTheNestedInvocation()
    {
        var db = await OpenAsync();
        var lifecycle = new FakeLifecycle();
        var clock = new TestClock();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle, clock);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        await db.Accounts.CreateAsync("test-owner", "fixture password", "owner", "Server");
        var slot = new PlayerId(4);
        var session = lifecycle.Open(slot);
        var caller = new TestPlayer(slot, session, permissions);
        var dispatcher = new CommandDispatcher([]);
        var protectedAction = new TestAction();
        var setup = new SetupCommand(db.Accounts);
        using var commands = dispatcher.RegisterBatch([new SuperUserCommand(permissions), new SuperUserDoCommand(dispatcher), setup, protectedAction]);
        ValueTask<CommandExecutionResult> Run(string name, params string[] args) =>
            dispatcher.DispatchAsync(new(name, args, caller, new Sink()));
        Assert.That((await Run("sudo", "/action")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(setup.Descriptor.IsAvailableTo(caller), Is.False);
        Assert.That((await Run("setup", "test-owner")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await sessions.LoginAsync(slot, "test-owner", "fixture password", expectedSession: session)).Succeeded, Is.True);
        Assert.That((await Run("action")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Run("sudo", "/action")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(protectedAction.Count, Is.EqualTo(1));
        Assert.That(protectedAction.Last!.HasPermission("fixture.private"), Is.False);
        Assert.That((await Run("su")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await Run("action")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        clock.Now = clock.Now.AddMinutes(10);
        Assert.That((await Run("action")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        await Run("su");
        Assert.That(sessions.Logout(slot, session).Succeeded, Is.True);
        Assert.That((await Run("action")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        var bootstrap = await dispatcher.DispatchAsync(new("setup", ["test-owner"], new TestConsole(), new Sink()));
        Assert.That(bootstrap.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await db.Accounts.FindByNameAsync("test-owner"))!.GroupName, Is.EqualTo("superadmin"));
    }

    [Test]
    public async Task MissingAccountMembershipNeverUsesPrivilegedGroupFromSession()
    {
        var db = await OpenAsync();
        using var refresh = db.StartAuthorizationRefresh();
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        var slot = new PlayerId(1);
        permissions.ReplaceAccountGroup(slot, "superadmin", db.Authorization, new AccountId(999), db.RoleLeases);
        Assert.That(db.Authorization.HasPermission("superadmin", "private.permission"), Is.True);
        Assert.That(permissions.GetEffectiveGroupName(slot), Is.Null);
        Assert.That(permissions.HasPermission(slot, "private.permission"), Is.False);
    }

    [Test]
    public async Task FailedLoginRevisionCheckNeverEstablishesAnAuthenticatedSession()
    {
        var db = await OpenAsync();
        await db.Accounts.CreateAsync("member", "fixture password", "superadmin", "server");
        using var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath }.ToString());
        sql.Open();
        using var reject = sql.CreateCommand();
        // Zero rows updated, just like a revision conflict between credential verification and login.
        reject.CommandText = """
            CREATE TRIGGER reject_login BEFORE UPDATE OF last_seen_utc ON vega_accounts
            BEGIN SELECT RAISE(IGNORE); END;
            """;
        reject.ExecuteNonQuery();

        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle, roleLeases: db.RoleLeases);
        var slot = new PlayerId(1);
        var session = lifecycle.Open(slot);
        var result = await sessions.LoginAsync(slot, "member", "fixture password", expectedSession: session);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(sessions.TryGetAccount(slot, out _), Is.False);
        Assert.That(permissions.HasPermission(slot, "private.permission"), Is.False);
    }

    [Test]
    public async Task RemoteRevocationReachesPermissionChecksBeforeSessionObserversReturn()
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("member", "fixture password", "superadmin", "server")).After!;
        var now = DateTimeOffset.UtcNow;
        var lease = await db.RoleLeases.GrantAsync(account.Id, "guest", now, now.AddMinutes(10), "server");
        Assert.That(lease.Succeeded, Is.True);

        using var observed = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var source = (IAccountChangeSource)db.Accounts;
        void PauseNotification(AccountChange change)
        {
            if (change.Operation != "account.refreshed") return;
            observed.Set();
            resume.Wait(TimeSpan.FromSeconds(10));
        }

        source.AccountChanged += PauseNotification;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle, roleLeases: db.RoleLeases);
        db.ReconcileMs = 400;
        using var refresh = db.StartAuthorizationRefresh();
        var slot = new PlayerId(1);
        var session = lifecycle.Open(slot);
        try
        {
            Assert.That((await sessions.LoginAsync(slot, "member", "fixture password", expectedSession: session)).Succeeded, Is.True);
            Assert.That(permissions.GetEffectiveGroupName(slot), Is.EqualTo("guest"));
            using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DatabasePath }.ToString());
            writer.Open();
            using (var transaction = writer.BeginTransaction())
            using (var command = writer.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE vega_accounts SET group_name = 'default', revision = revision + 1 WHERE id = @id;
                    UPDATE vega_role_leases SET revoked = 1, revision = revision + 1 WHERE account_id = @id;
                    """;
                command.Parameters.AddWithValue("@id", account.Id.Value);
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            Assert.That(observed.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(sessions.TryGetAccount(slot, out var oldSession), Is.True);
            Assert.That(oldSession!.GroupName, Is.EqualTo("superadmin"));
            Assert.That(permissions.GetEffectiveGroupName(slot), Is.EqualTo("default"));
            Assert.That(permissions.HasPermission(slot, "vega.group.default"), Is.True);
            Assert.That(permissions.HasPermission(slot, "private.permission"), Is.False);
        }
        finally
        {
            resume.Set();
            source.AccountChanged -= PauseNotification;
        }
    }

    [Test]
    public async Task ConnectedAccountFollowsLocalAndRemoteGroupRenames()
    {
        var local = await OpenAsync();
        var otherHost = await OpenAsync();
        var marker = new Dictionary<string, PermissionEffect?> { ["group.marker"] = PermissionEffect.Grant };
        var group = await local.Authorization.CreateGroupWithPermissionsAsync("old-rank", marker, "operator");
        await local.Accounts.CreateAsync("member", "fixture password", "old-rank", "operator");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(local.Accounts, local.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        local.ReconcileMs = 400;
        using var refresh = local.StartAuthorizationRefresh();
        var slot = new PlayerId(1);
        var session = lifecycle.Open(slot);
        Assert.That((await sessions.LoginAsync(slot, "member", "fixture password", expectedSession: session)).Succeeded, Is.True);
        var renamed = await local.Authorization.RenameGroupAsync("old-rank", "new-rank", group.After!.Revision, "operator");
        Assert.That(renamed.Succeeded, Is.True);
        Assert.That(sessions.TryGetAccount(slot, out var account), Is.True);
        Assert.That(account!.GroupName, Is.EqualTo("new-rank"));
        Assert.That(permissions.HasPermission(slot, "group.marker"), Is.True);
        Assert.That((await otherHost.Authorization.RenameGroupAsync("new-rank", "final-rank", renamed.After!.Revision, "operator")).Succeeded, Is.True);
        Assert.That(() => sessions.TryGetAccount(slot, out var active) && active!.GroupName == "final-rank"
            && permissions.HasPermission(slot, "group.marker"), Is.True.After(5000, 50));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Sink : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken token = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken token = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken token = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken token = default) => ValueTask.CompletedTask;
    }

    private sealed class TestConsole : ICommandPrincipal
    {
        public string Name => "Server";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed record TestPlayer(PlayerId PlayerId, PlayerSessionId? SessionId, PlayerSessionAuthorizationService Authority) : IPlayerCommandPrincipal
    {
        public string Name => "test-owner";
        public string PlayerName => Name;
        public string? AccountName => Name;
        public string CultureSubjectId => Name;
        public bool IsServer => false;
        public bool HasPermission(string permission) => Authority.HasPermission(PlayerId, permission);
    }

    private sealed class TestAction : ICommandHandler
    {
        public int Count { get; private set; }
        public ICommandPrincipal? Last { get; private set; }
        public CommandDescriptor Descriptor { get; } = new("action", [], ["fixture.private"]);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
        {
            Last = invocation.Principal;
            Count++;
            return ValueTask.FromResult(CommandExecutionResult.Success);
        }
    }

    [Test]
    public async Task IdentitySdkObservesCommittedChangesAndAllowsOnlyConfiguredGroupAssignments()
    {
        var db = await OpenAsync();
        Assert.That(db.Authorization.TryGetGroup("vip", out var vip), Is.True);
        await db.Authorization.SetPermissionAsync("vip", "fixture.vip", PermissionEffect.Grant, vip!.Revision, "Server");
        var created = await db.Accounts.CreateAsync("alice", "fixture password", "default", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle, roleLeases: db.RoleLeases);
        var playerId = new PlayerId(4);
        var sessionId = lifecycle.Open(playerId);
        Assert.That((await sessions.LoginAsync(playerId, "alice", "fixture password", expectedSession: sessionId)).Succeeded, Is.True);
        var dispatcher = new QueuedIdentityDispatcher();
        var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new IdentityLogger())
            {
                Players = new(GameThread: dispatcher),
                Identity = new(Accounts: db.Accounts, Groups: db.Authorization, RoleLeases: db.RoleLeases)
            },
            new("Plugin.Donations", Path.GetTempPath()) { AssignableGroups = ["default", "vip"] });
        var identity = scope.Identity;
        var accountEvents = new List<PluginAccountChanged>();
        var groupEvents = new List<PluginGroupChanged>();
        var leases = new List<RoleLeaseChange>();
        identity.OnAccountChanged(accountEvents.Add);
        identity.OnGroupChanged(groupEvents.Add);
        identity.OnTemporaryGroupChanged(leases.Add);
        var account = created.After!.Id;
        Assert.That((await identity.FindAccountByIdAsync(account))?.Name, Is.EqualTo("alice"));
        Assert.That((await identity.AssignGroupAsync(account, "administrator")).Code, Is.EqualTo("plugin.identity.group-denied"));
        Assert.That((await identity.AssignGroupAsync(account, "vip")).Succeeded, Is.True);
        Assert.That(permissions.HasPermission(playerId, "fixture.vip"), Is.True, "online permission changes must not wait for re-login");
        Assert.That(accountEvents, Is.Empty, "SDK observers must not run inside the database writer");
        Assert.That((await identity.GrantTemporaryGroupAsync(account, "default", DateTimeOffset.UtcNow.AddHours(1))).Succeeded, Is.True);
        Assert.That(permissions.HasPermission(playerId, "fixture.vip"), Is.False);
        Assert.That((await identity.RevokeOwnTemporaryGroupAsync(account)).Succeeded, Is.True);
        Assert.That(permissions.HasPermission(playerId, "fixture.vip"), Is.True);
        await db.RoleLeases.GrantAsync(account, "default", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), "Server");
        Assert.That((await identity.RevokeOwnTemporaryGroupAsync(account)).Code, Is.EqualTo("plugin.identity.group-denied"));
        Assert.That((await identity.GrantTemporaryGroupAsync(account, "vip", DateTimeOffset.UtcNow.AddHours(1))).Code, Is.EqualTo("plugin.identity.group-lease-conflict"));
        await db.Authorization.CreateGroupAsync("extra", "default", "Server");
        dispatcher.Drain();
        Assert.That(accountEvents.Single().After!.GroupName, Is.EqualTo("vip"));
        Assert.That(accountEvents.Single().Actor, Is.EqualTo("plugin:Plugin.Donations"));
        Assert.That(groupEvents.Single().After!.Name, Is.EqualTo("extra"));
        Assert.That(leases, Has.Count.EqualTo(3));
        var elevated = await db.RoleLeases.GrantAsync(account, "extra", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), "Server");
        Assert.That(elevated.Succeeded, Is.True);
        Assert.That((await identity.AssignGroupAsync(account, "default")).Code, Is.EqualTo("plugin.identity.group-denied"));
        await db.Authorization.CreateGroupAsync("later", "default", "Server");
        await scope.DisposeAsync();
        dispatcher.Drain();
        Assert.That(groupEvents, Has.Count.EqualTo(1), "retired subscriptions and queued callbacks must not execute");
    }

    private sealed class QueuedIdentityDispatcher : Vega.Contracts.Threading.IGameThreadDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> pending = new();
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => false;
        public void AssertGameThread() => throw new NotSupportedException();
        public bool TryPost(string name, Action action) { pending.Enqueue(action); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
        public void Drain() { while (pending.TryDequeue(out var action)) action(); }
    }

    [SetUp]
    public void SetUp() => testDirectory = Path.Combine(
        Path.GetTempPath(),
        "Vega.AccountSession.Tests",
        Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(testDirectory))
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    [Test, NonParallelizable]
    public async Task OfflineInventoryRequiresDelegationRejectsStaleOrOnlineWritesAndRetiresWithItsScope()
    {
        var options = ServerPluginHotReloadOptions.Normalize(ServerPluginHotReloadOptions.Default with
            { OfflineInventoryPlugins = ["InvSee", "*", " invsee ", "", "invalid\n"] });
        Assert.That(options.OfflineInventoryPlugins, Is.EqualTo(new[] { "InvSee" }));
        var db = await OpenAsync();
        var id = (await db.Accounts.CreateAsync("Alice", "fixture password", "default", "Server")).After!.Id;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var directory = new IdentityDirectory();
        var store = (ISandboxSscAdmissionStore)db.SandboxCharacters;
        string key = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var handles = new SscAccountAccess(Path.Combine(testDirectory, "access"));
        var logger = new IdentityLogger();
        var dispatcher = new InventoryDispatcher();
        var adapter = new TerrariaSandboxSscCharacterAdapter(dispatcher, isItemBanned: type => type == global::Terraria.ID.ItemID.Gel);
        var service = new OfflineInventoryService(db.Accounts, directory, sessions, store, handles, adapter, logger);
        var host = new ServerPluginHostServices(new CommandDispatcher([]), logger)
            { World = new(Id: WorldId.Primary), Identity = new() { OfflineInventory = service } };
        var activation = new PluginActivation("InvSee", testDirectory);
        await using var denied = new HotModuleRegistrationScope(host, activation);
        Assert.That(denied.Identity.OfflineInventoryAvailable, Is.False);
        Assert.Throws<NotSupportedException>(() => { _ = denied.Identity.CaptureOfflineInventoryAsync(id); });
        activation = activation with { AllowOfflineInventory = true };
        await using var backend = new HotModuleRegistrationScope(host with { World = new(Id: new("arena")) }, activation);
        Assert.That(backend.Identity.OfflineInventoryAvailable, Is.False);
        await using var scope = new HotModuleRegistrationScope(host, activation);
        var identity = scope.Identity;
        Assert.That(identity.OfflineInventoryAvailable, Is.True);
        Assert.That((await identity.CaptureOfflineInventoryAsync(id)).Status, Is.EqualTo(OfflineInventoryStatus.NotFound));
        store.Save(key, WorldId.Primary, SandboxSscMode.Inherit, TerrariaSandboxSscCharacterAdapter.CreateStarterPayload(false), 0, DateTimeOffset.UtcNow);
        var before = (await identity.CaptureOfflineInventoryAsync(id)).Snapshot!;
        Assert.That(before.Items, Has.Count.EqualTo(59));
        var clear = new InventorySlotReplacement(0, 0, 0);
        var invalid = await identity.ReplaceOfflineInventorySlotsAsync(before, [clear, new(1, global::Terraria.ID.ItemID.Gel, 2)]);
        Assert.That(invalid.Status, Is.EqualTo(OfflineInventoryStatus.InvalidItem));
        Assert.That((await identity.CaptureOfflineInventoryAsync(id)).Snapshot!.Revision, Is.EqualTo(before.Revision));
        using (handles.TryEnterOffline(id))
            Assert.That((await identity.ReplaceOfflineInventorySlotsAsync(before, [clear])).Status, Is.EqualTo(OfflineInventoryStatus.AccountBusy));
        var slot = new PlayerId(7);
        var player = new PlayerSnapshot(slot, "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { SessionId = lifecycle.Open(slot), WorldId = WorldId.Primary };
        Assert.That((await sessions.LoginAsync(slot, "Alice", "fixture password", expectedSession: player.SessionId)).Succeeded, Is.True);
        // The session becomes visible while the game thread validates the proposed items.
        dispatcher.OnValidate = () => directory.Current = player;
        var busy = await identity.ReplaceOfflineInventorySlotsAsync(before, [clear]);
        Assert.That(busy.Status, Is.EqualTo(OfflineInventoryStatus.AccountBusy));
        Assert.That((await identity.CaptureOfflineInventoryAsync(id)).Status, Is.EqualTo(OfflineInventoryStatus.AccountBusy));
        dispatcher.OnValidate = null;
        directory.Current = null;
        var result = await identity.ReplaceOfflineInventorySlotsAsync(before, [clear, new(1, 0, 0)]);
        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Snapshot!.Revision, Is.GreaterThan(before.Revision));
        Assert.That(result.Snapshot.Items[0].ItemType, Is.Zero);
        Assert.That(result.Snapshot.Items[1].ItemType, Is.Zero);
        Assert.That((await identity.ReplaceOfflineInventorySlotsAsync(before, [clear])).Status, Is.EqualTo(OfflineInventoryStatus.RevisionConflict));
        var full = (await identity.CaptureOfflineInventoryAsync(id, scope: InventoryScope.Character)).Snapshot!;
        Assert.That(full.Scope, Is.EqualTo(InventoryScope.Character));
        Assert.That(full.Items, Has.Count.EqualTo(CharacterInventorySlots.Count));
        Assert.That(full.CurrentLoadoutIndex, Is.EqualTo(0));
        InventorySlotReplacement[] deposit = [new(CharacterInventorySlots.Forge, global::Terraria.ID.ItemID.Wood, 7)];
        Assert.That((await identity.ReplaceOfflineInventorySlotsAsync(result.Snapshot, deposit)).Status, Is.EqualTo(OfflineInventoryStatus.InvalidItem));
        var deposited = await identity.ReplaceOfflineInventorySlotsAsync(full, deposit);
        Assert.That(deposited.Status, Is.EqualTo(OfflineInventoryStatus.Success));
        var stored = (await identity.CaptureOfflineInventoryAsync(id, scope: InventoryScope.Character)).Snapshot!;
        Assert.That(stored.Items[CharacterInventorySlots.Forge].Stack, Is.EqualTo(7));
        Assert.That(stored.Items[CharacterInventorySlots.Trash].ItemType, Is.Zero);
        Assert.That(stored.Revision, Is.EqualTo(deposited.Snapshot!.Revision));
        Assert.That((await identity.ReplaceOfflineInventorySlotsAsync(result.Snapshot, [clear])).Status, Is.EqualTo(OfflineInventoryStatus.RevisionConflict));
        await scope.DisposeAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await identity.CaptureOfflineInventoryAsync(id));
        await Assert.CatchAsync<OperationCanceledException>(async () => await identity.ReplaceOfflineInventorySlotsAsync(result.Snapshot, [clear]));
    }

    private sealed class InventoryDispatcher : Vega.Contracts.Threading.IGameThreadDispatcher
    {
        public Action? OnValidate { get; set; }
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() => OnValidate?.Invoke();
        public bool TryPost(string name, Action action) => throw new NotSupportedException();
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    [Test]
    public async Task PluginIdentityQueriesUseMinimalAccountProjectionAndExactBindingPermissions()
    {
        var database = await OpenAsync();
        var parent = await database.Authorization.CreateGroupAsync("builders", "default", "Server");
        await database.Authorization.SetPermissionAsync("builders", "world.build", PermissionEffect.Grant, parent.After!.Revision, "Server");
        var child = await database.Authorization.CreateGroupAsync("members", "builders", "Server");
        await database.Authorization.SetPermissionAsync("members", "world.denied", PermissionEffect.Deny, child.After!.Revision, "Server");
        var created = await database.Accounts.CreateAsync("alice", "fixture password", "members", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle);
        var playerId = new PlayerId(4);
        var world = new WorldId("identity");
        var player = new PlayerSnapshot(playerId, "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { WorldId = world, SessionId = lifecycle.Open(playerId) };
        var directory = new IdentityDirectory { Current = player };
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new IdentityLogger())
            {
                Players = new(Directory: directory),
                World = new(Id: world),
                Identity = new(Sessions: sessions, Accounts: database.Accounts, Groups: database.Authorization, Permissions: permissions)
            },
            new("Plugin.Identity", Path.GetTempPath()));
        var identity = scope.Identity;
        Assert.That(identity.AccountsAvailable && identity.GroupsAvailable && identity.AuthenticatedPermissionsAvailable, Is.True);
        var projected = new PluginAccountIdentity(created.After!.Id, "alice", "members") { Revision = created.After.Revision };
        Assert.That(await identity.FindAccountAsync("ALICE"), Is.EqualTo(projected));
        Assert.That(await identity.FindAccountAsync("nonexistent"), Is.Null);
        Assert.That(await identity.GroupHasPermissionAsync("members", "world.build"), Is.True);
        Assert.That(await identity.GroupHasPermissionAsync("members", "world.denied"), Is.False);
        var groups = await identity.SnapshotGroupsAsync();
        Assert.That(groups.Any(group => group.Name == "members" && group.DeniedPermissions.Contains("WORLD.DENIED")), Is.True);
        Assert.That((await identity.FindGroupAsync("builders"))!.Permissions.Contains("WORLD.BUILD"), Is.True);
        Assert.That(identity.TryGetAuthenticatedAccount(player, out _), Is.False);
        Assert.That((await sessions.LoginAsync(playerId, "alice", "fixture password", expectedSession: player.SessionId)).Succeeded, Is.True);
        Assert.That(identity.TryGetAuthenticatedAccount(player, out var current), Is.True);
        Assert.That(current, Is.EqualTo(await identity.FindAccountAsync("alice")));
        Assert.That(current!.Id, Is.EqualTo(projected.Id));
        Assert.That(identity.TryHasAuthenticatedPermission(player, "world.build", out bool allowed) && allowed, Is.True);
        Assert.That(identity.TryHasAuthenticatedPermission(player, "world.denied", out bool denied), Is.True);
        Assert.That(denied, Is.False);
        Assert.That(identity.TryHasAuthenticatedPermission(player with { WorldId = new("foreign") }, "world.build", out _), Is.False);
        var next = player with { SessionId = lifecycle.Open(playerId) };
        directory.Current = next;
        Assert.That(identity.TryGetAuthenticatedAccount(player, out _), Is.False);
        Assert.That(identity.TryHasAuthenticatedPermission(player, "world.build", out _), Is.False);
        Assert.That(identity.TryGetAuthenticatedAccount(next, out _), Is.False);
        await scope.DisposeAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await identity.FindAccountAsync("alice"));
        Assert.That(identity.TryGetAuthenticatedAccount(next, out _), Is.False);
    }

    [Test]
    public async Task SessionBenefitsAreBoundToOneLoginAndOnePluginActivation()
    {
        var db = await OpenAsync();
        var group = (await db.Authorization.CreateGroupAsync("fan", "default", "server")).After!;
        await db.Authorization.SetPermissionAsync("fan", "blocked.*", PermissionEffect.Deny, group.Revision, "server");
        var first = (await db.Authorization.CreateGroupAsync("tier1", "fan", "server")).After!;
        await db.Authorization.SetPermissionAsync(first.Name, "bonus.use", PermissionEffect.Grant, first.Revision, "server");
        var second = (await db.Authorization.CreateGroupAsync("tier2", first.Name, "server")).After!;
        var granted = await db.Authorization.SetPermissionAsync(second.Name, "blocked.build", PermissionEffect.Grant, second.Revision, "server");
        await db.Authorization.SetPresentationAsync(second.Name, new("[vote]", "!", "123456"), granted.After!.Revision, "server");
        var account = (await db.Accounts.CreateAsync("alice", "fixture password", "fan", "server")).After!;
        using var refresh = db.StartAuthorizationRefresh();
        var lifecycle = new FakeLifecycle();
        var clock = new TestClock();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle, clock);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle, roleLeases: db.RoleLeases);
        var id = new PlayerId(4);
        var session = lifecycle.Open(id);
        var player = new PlayerSnapshot(id, "Alice", false, 100, 100, 20, 20, default, false, 0)
            { WorldId = WorldId.Primary, SessionId = session };
        var host = new ServerPluginHostServices(new CommandDispatcher([]), new IdentityLogger())
        {
            Players = new(Directory: new IdentityDirectory { Current = player }), World = new(Id: player.WorldId),
            Identity = new(Sessions: sessions, Accounts: db.Accounts, Groups: db.Authorization, Permissions: permissions, RoleLeases: db.RoleLeases)
        };
        var activation = new PluginActivation("Rewards", Path.GetTempPath()) { SessionBenefitGroups = ["fan", "tier1", "tier2"] };
        await using var scope = new HotModuleRegistrationScope(host, activation);
        var sdk = scope.Identity;
        Assert.That(sdk.GroupAssignmentsAvailable, Is.False);
        var binding = (await sessions.LoginAsync(id, "alice", "fixture password", expectedSession: session)).Binding!.Value;
        bool HasBonus() => permissions.HasPermission(id, session, "bonus.use");
        var until = clock.Now.AddMinutes(2);
        Assert.That(sdk.TrySetSessionBenefits(binding, "superadmin", until), Is.False);
        Assert.That(sdk.TrySetSessionBenefits(binding, "tier2", until, 10), Is.True);
        Assert.That(HasBonus(), Is.True);
        Assert.That(permissions.HasPermission(id, session, "blocked.build"), Is.False);
        Assert.That(permissions.HasPermission(id, session, "vega.group.tier2"), Is.False);
        Assert.That(permissions.GetEffectiveGroupName(id), Is.EqualTo("fan"));
        Assert.That(permissions.GetChatGroup(id, session)!.Name, Is.EqualTo("fan"));
        var chat = new Vega.Core.Messaging.ChatPipeline(group: _ => permissions.GetChatGroup(id, session));
        chat.ResolveChatPresentation += _ => new(30, Prefix: "[me]");
        chat.ResolveChatPresentation += _ => new(5, Suffix: "?");
        var message = chat.Process(new(player.WorldId, player, "hi", [player])).Deliveries.Single();
        Assert.That(message.Content, Is.EqualTo("[me]Alice!: hi"));
        Assert.That(message.Color, Is.EqualTo(new Vega.Contracts.Messaging.ChatColor(18, 52, 86)));
        Assert.That(sdk.TrySetSessionBenefits(binding, "tier2", until.AddMinutes(1)), Is.True);
        clock.Now = until;
        Assert.That(HasBonus(), Is.True);
        clock.Now = until.AddMinutes(1);
        Assert.That(HasBonus(), Is.False);
        until = clock.Now.AddHours(1);
        Assert.That(sdk.TrySetSessionBenefits(binding, "tier1", until), Is.True);
        Assert.That(db.RoleLeases.FindActive(account.Id, clock.Now), Is.Null);
        Assert.That(sdk.TrySetSessionBenefits(binding, null), Is.True);
        Assert.That(HasBonus(), Is.False);
        Assert.That(sdk.TrySetSessionBenefits(binding, "tier1", until), Is.True);
        Assert.That(sessions.Logout(id, session).Succeeded, Is.True);
        var next = (await sessions.LoginAsync(id, "alice", "fixture password", expectedSession: session)).Binding!.Value;
        Assert.That(sdk.TrySetSessionBenefits(binding, "tier1", until), Is.False);
        Assert.That(HasBonus(), Is.False);
        Assert.That(sdk.TrySetSessionBenefits(next, "tier1", until), Is.True);
        await using var replacement = new HotModuleRegistrationScope(host, activation);
        Assert.That(replacement.Identity.TrySetSessionBenefits(next, "tier1", until), Is.True);
        await scope.DisposeAsync();
        Assert.That(sdk.TrySetSessionBenefits(next, "tier1", until), Is.False);
        Assert.That(HasBonus(), Is.True);
        var vip = await db.RoleLeases.GrantAsync(account.Id, "vip", clock.Now, until, "server");
        Assert.That(vip.Succeeded, Is.True);
        Assert.That(HasBonus(), Is.False);
        await db.RoleLeases.RevokeAsync(vip.After!.Id, vip.After.Revision, "server");
        Assert.That(HasBonus(), Is.True);
        await replacement.DisposeAsync();
        Assert.That(HasBonus(), Is.False);
        Assert.That((await db.Accounts.FindByIdAsync(account.Id))!.GroupName, Is.EqualTo("fan"));
    }

    private class IdentityDirectory : IPlayerDirectory
    {
        public PlayerSnapshot? Current { get; set; }
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Current is { } value ? [value] : [];
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) => (player = Current?.Id == id ? Current : null) is not null;
        public bool TryFindExact(string name, out PlayerSnapshot? player) => (player = Current?.Name == name ? Current : null) is not null;
    }

    private sealed class IdentityLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }

    [Test]
    public async Task LoginProjectsInheritedWildcardDeniesAndGroupMarkers()
    {
        SqliteVegaDatabase database = await OpenAsync();
        GroupMutationResult createdGroup = await database.Authorization.CreateGroupAsync(
            "builders", "default", "Server");
        GroupMutationResult wildcard = await database.Authorization.SetPermissionAsync(
            "builders", "*", PermissionEffect.Grant, createdGroup.After!.Revision, "Server");
        GroupMutationResult denied = await database.Authorization.SetPermissionAsync(
            "builders", "vega.blocked", PermissionEffect.Deny, wildcard.After!.Revision, "Server");
        await database.Accounts.CreateAsync(
            "alice", "correct horse battery staple", "builders", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        var cultures = new LocalizationService("en-US", ["en-US", "ru-RU"]);
        using var sessions = new PlayerAccountSessionService(
            database.Accounts, database.Authorization, permissions, cultures, lifecycle);
        var playerId = new PlayerId(7);

        PlayerAccountSessionResult result = await sessions.LoginAsync(
            playerId, "ALICE", "correct horse battery staple");
        await database.Authorization.SetPermissionAsync(
            "builders", "vega.live-update", PermissionEffect.Deny, denied.After!.Revision, "Server");

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.Account!.LastSeenUtc, Is.Not.Null);
            Assert.That(permissions.HasPermission(playerId, "vega.anything"), Is.True);
            Assert.That(permissions.HasPermission(playerId, "vega.blocked"), Is.False);
            Assert.That(permissions.HasPermission(playerId, "vega.live-update"), Is.False);
            Assert.That(permissions.HasPermission(playerId, "vega.group.builders"), Is.True);
            Assert.That(permissions.HasPermission(playerId, "vega.group.default"), Is.True);
            Assert.That(sessions.TryGetAccount(playerId, out var account), Is.True);
            Assert.That(account!.Name, Is.EqualTo("alice"));
        });
    }

    [Test]
    public async Task RegisterPasswordChangeLogoutAndDisconnectClearSessionState()
    {
        SqliteVegaDatabase database = await OpenAsync();
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        var cultures = new LocalizationService("en-US", ["en-US", "ru-RU"]);
        using var sessions = new PlayerAccountSessionService(
            database.Accounts, database.Authorization, permissions, cultures, lifecycle);
        var playerId = new PlayerId(3);
        var first = lifecycle.Open(playerId);
        var current = lifecycle.Open(playerId);
        lifecycle.Close(playerId, first);
        Assert.That(permissions.HasPermission(playerId, "vega.group.guest"), Is.True);
        Assert.That(permissions.HasPermission(playerId, "vega.chat.whisper"), Is.False);

        PlayerAccountSessionResult registered = await sessions.RegisterAsync(
            playerId, "Player", "initial password");
        Assert.That(permissions.HasPermission(playerId, "vega.chat.whisper"), Is.True);
        Assert.That(await sessions.SetCultureAsync(playerId, "ru-RU"), Is.True);
        PlayerAccountSessionResult changed = await sessions.ChangePasswordAsync(
            playerId, "initial password", "replacement password");
        PlayerAccountSessionResult loggedOut = sessions.Logout(playerId);
        Assert.That(permissions.HasPermission(playerId, "vega.group.guest"), Is.True);
        Assert.That(permissions.HasPermission(playerId, "vega.chat.whisper"), Is.False);
        PlayerAccountSessionResult loggedIn = await sessions.LoginAsync(
            playerId, "player", "replacement password");
        PlayerCulture restoredCulture = cultures.Resolve("player:3");
        lifecycle.Close(playerId, current);
        Assert.That(permissions.HasPermission(playerId, "vega.group.guest"), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(registered.Succeeded, Is.True);
            Assert.That(changed.Succeeded, Is.True);
            Assert.That(loggedOut.Succeeded, Is.True);
            Assert.That(loggedIn.Succeeded, Is.True);
            Assert.That(restoredCulture.Name, Is.EqualTo("ru-RU"));
            Assert.That(cultures.Resolve("player:3").Name, Is.EqualTo("en-US"));
            Assert.That(database.Accounts.VerifyPasswordAsync("player", "initial password").AsTask().Result, Is.False);
            Assert.That(database.Accounts.VerifyPasswordAsync("player", "replacement password").AsTask().Result, Is.True);
            Assert.That(sessions.TryGetAccount(playerId, out _), Is.False);
            Assert.That(permissions.HasPermission(playerId, "*"), Is.False);
        });
    }

    [Test]
    public async Task AccountBanIsRejected()
    {
        SqliteVegaDatabase database = await OpenAsync();
        await database.Accounts.CreateAsync(
            "alice", "correct horse battery staple", "default", "Server");
        var bans = new GlobalBanService(database.GlobalBans);
        await bans.CreateAsync(new GlobalBanCreated(
            GlobalBanId.New(),
            new GlobalBanSubject(GlobalBanSubjectKind.Account, "alice"),
            "test ban",
            "Server",
            DateTimeOffset.UtcNow,
            null,
            1));
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        var cultures = new LocalizationService("en-US");
        using var bannedSessions = new PlayerAccountSessionService(
            database.Accounts, database.Authorization, permissions, cultures, lifecycle, bans);

        var namePolicies = new CharacterNamePolicy();
        namePolicies.BeforeCharacterName += name => name == "123" ? CharacterNameDecision.Reject("Choose a readable name") : CharacterNameDecision.Allow;
        var admission = new Vega.Core.Commands.Administration.WorldBanAdmission(
            new ConnectionWhitelist(Path.Combine(testDirectory, "whitelist.json")), bans, bannedSessions, namePolicies);
        var connection = new Vega.Contracts.Networking.ConnectionMetadataSnapshot(new(1), "127.0.0.1:12000", "192.0.2.12",
            Vega.Contracts.Networking.ConnectionForwardingProvenance.TrustedForwarder, default, "test-uuid",
            Vega.Contracts.Networking.ConnectionLoginPhase.ProtocolAccepted);
        Assert.That((await admission.EvaluateAsync("alice", connection, default)).Kind,
            Is.EqualTo(Vega.Contracts.Networking.PacketDecisionKind.Allow), "An unverified character name cannot identify a banned account.");
        Assert.That((await admission.EvaluateAsync("123", connection, default)).DisconnectMessage, Is.EqualTo("Choose a readable name"));
        var account = (await database.Accounts.FindByNameAsync("alice"))!;
        Assert.That((await admission.EvaluateAsync("other", connection with { TrustedTransferAccountId = account.Id.Value.ToString() }, default)).DisconnectMessage,
            Does.Contain("Permanent ban #1").And.Contain("test ban").And.Not.Contain("alice"));
        // A previously recorded exact UUID/IP is still a known account identity
        // for the ordinary admission checks, even during an unauthenticated transfer.
        await database.Accounts.RecordLoginWithConnectionAsync(account.Name, DateTimeOffset.UtcNow,
            account.Revision, account.Name, "192.0.2.12", "test-uuid");
        Assert.That((await admission.EvaluateAsync("alice", connection with { TrustedTransferAccountId = "guest:alice" }, default)).DisconnectMessage,
            Does.Contain("test ban"));
        await bans.CreateAsync(new(GlobalBanId.New(), new(GlobalBanSubjectKind.IpAddress, "192.0.2.12"),
            "shared ban", "Server", DateTimeOffset.UtcNow, null, 1));
        Assert.That((await admission.EvaluateAsync("other", connection, default)).DisconnectMessage, Does.Contain("shared ban"));
        Assert.That((await admission.EvaluateAsync("123", connection, default)).DisconnectMessage, Does.Contain("shared ban"));

        PlayerAccountSessionResult banned = await bannedSessions.LoginAsync(
            new PlayerId(1), "alice", "correct horse battery staple");

        Assert.Multiple(() =>
        {
            Assert.That(banned.Code, Is.EqualTo("account.banned"));
            var result = PlayerAccountCommandResult.Authentication(banned, new PlayerId(1), "Authenticated as {0}.");
            Assert.That(result.Messages!.Single().Arguments[0], Does.Contain("Permanent ban #1").And.Contain("test ban"));
            Assert.That(bannedSessions.TryGetAccount(new PlayerId(1), out _), Is.False);
        });
    }

    [Test]
    public async Task AccountCommandsAreBoundToTheOriginalPlayerSession()
    {
        SqliteVegaDatabase database = await OpenAsync();
        await database.Accounts.CreateAsync("alice", "correct horse battery staple", "default", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle);
        var playerId = new PlayerId(4);
        PlayerSessionId previous = lifecycle.Open(playerId);
        lifecycle.Close(playerId, previous);
        PlayerSessionId current = lifecycle.Open(playerId);
        var stale = await sessions.LoginAsync(playerId, "alice", "correct horse battery staple", expectedSession: previous);
        Assert.That(stale.Code, Is.EqualTo("account.session-changed"));
        var active = await sessions.LoginAsync(playerId, "alice", "correct horse battery staple", expectedSession: current);
        Assert.That(active.Succeeded, Is.True);
        Assert.That(sessions.Logout(playerId, previous).Code, Is.EqualTo("account.session-changed"));
        Assert.That(sessions.TryGetAccount(playerId, out var authenticated), Is.True);
        Assert.That(authenticated!.Name, Is.EqualTo("alice"));
    }

    [Test]
    public async Task AuthenticationObservationSeparatesLogoutDisconnectAndReplacement()
    {
        var database = await OpenAsync();
        await database.Accounts.CreateAsync("alice", "fixture password", "default", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle);
        var player = new PlayerId(4);
        var established = new List<PlayerAccountBinding>();
        var ended = new List<PlayerAuthenticationEnded>();
        var explicitEnds = new List<PlayerAccountBinding>();
        sessions.BindingEstablished += established.Add;
        sessions.AuthenticationEnded += _ => throw new InvalidOperationException("fixture fault");
        sessions.AuthenticationEnded += ended.Add;
        sessions.BindingEnded += explicitEnds.Add;
        var first = lifecycle.Open(player);
        Assert.That((await sessions.LoginAsync(player, "alice", "fixture password", expectedSession: first)).Succeeded, Is.True);
        Assert.That(sessions.Logout(player, first).Succeeded, Is.True);
        Assert.That((await sessions.LoginAsync(player, "alice", "fixture password", expectedSession: first)).Succeeded, Is.True);
        var second = lifecycle.Open(player);
        lifecycle.Close(player, first); // delayed old close must not revoke a new session
        Assert.That((await sessions.LoginAsync(player, "alice", "fixture password", expectedSession: second)).Succeeded, Is.True);
        lifecycle.Close(player, first);
        Assert.That(ended, Has.Count.EqualTo(2));
        lifecycle.Close(player, second);
        lifecycle.Close(player, second);
        Assert.That(ended, Is.EqualTo(new[]
        {
            new PlayerAuthenticationEnded(established[0], PlayerAuthenticationEndReason.Logout),
            new PlayerAuthenticationEnded(established[1], PlayerAuthenticationEndReason.SessionReplaced),
            new PlayerAuthenticationEnded(established[2], PlayerAuthenticationEndReason.Disconnected)
        }));
        Assert.That(explicitEnds, Is.EqualTo(new[] { established[0] }));
        Assert.That(established.Select(binding => binding.AuthenticationId).Distinct().Count(), Is.EqualTo(3));
    }

    [Test]
    public async Task AccountBindingChangesOnSameSocketReloginAndRejectsRetiredOperations()
    {
        var database = await OpenAsync();
        await database.Accounts.CreateAsync("alice", "correct horse battery staple", "default", "Server");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var playerId = new PlayerId(4);
        var sessionId = lifecycle.Open(playerId);
        var player = new PlayerSnapshot(playerId, "alice", false, 100, 100, 20, 20, new(0, 0), false, 0) { SessionId = sessionId };
        long guestEpoch = sessions.GetAuthenticationEpoch(player)!.Value;
        var established = new List<PlayerAccountBinding>();
        sessions.BindingEstablished += binding =>
        {
            if (sessions.TryGetBinding(player, out var current) && binding == current) established.Add(binding);
        };
        Assert.That((await sessions.LoginAsync(playerId, "alice", "correct horse battery staple", expectedSession: sessionId)).Succeeded, Is.True);
        Assert.That(sessions.TryGetBinding(player, out PlayerAccountBinding before), Is.True);
        long loginEpoch = sessions.GetAuthenticationEpoch(player)!.Value;
        Assert.That(loginEpoch, Is.Not.EqualTo(guestEpoch));
        Assert.That(established, Is.EqualTo(new[] { before }));
        Assert.That(sessions.TryRunWithBinding(before, () => 17, out int value), Is.True);
        Assert.That(value, Is.EqualTo(17));
        bool closingBindingValid = false;
        sessions.BindingClosing += binding => closingBindingValid = binding == before && sessions.TryRunWithBinding(binding, () => true, out _);
        PlayerAccountBinding? endedBinding = null;
        bool endedBindingRevoked = false;
        sessions.BindingEnded += binding =>
        {
            endedBinding = binding;
            endedBindingRevoked = !sessions.TryGetBinding(player, out _) && !sessions.TryRunWithBinding(binding, () => true, out _);
        };
        Assert.That(sessions.Logout(playerId, sessionId).Succeeded, Is.True);
        Assert.That(closingBindingValid, Is.True);
        Assert.That(endedBinding, Is.EqualTo(before));
        Assert.That(endedBindingRevoked, Is.True);
        Assert.That(sessions.TryGetBinding(player, out _), Is.False);
        Assert.That(sessions.TryRunWithAuthenticationEpoch(player, guestEpoch, () => Assert.Fail("stale guest")), Is.False);
        Assert.That((await sessions.LoginAsync(playerId, "alice", "correct horse battery staple", expectedSession: sessionId)).Succeeded, Is.True);
        Assert.That(sessions.TryGetBinding(player, out PlayerAccountBinding after), Is.True);
        Assert.That(established, Is.EqualTo(new[] { before, after }));
        Assert.That(after.AccountId, Is.EqualTo(before.AccountId));
        Assert.That(after.AuthenticationId, Is.Not.EqualTo(before.AuthenticationId));
        Assert.That(sessions.TryRunWithAuthenticationEpoch(player, loginEpoch, () => Assert.Fail("stale account")), Is.False);
        bool committed = false;
        Assert.That(sessions.TryRunWithAuthenticationEpoch(player, sessions.GetAuthenticationEpoch(player)!.Value,
            () => committed = true), Is.True);
        Assert.That(committed, Is.True);
        Assert.That(sessions.TryRunWithBinding(before, () => throw new AssertionException("Retired binding executed."), out int _), Is.False);
        Assert.That(sessions.TryRunWithBinding(after, () => 42, out value), Is.True);
        Assert.That(value, Is.EqualTo(42));
        lifecycle.Close(playerId, sessionId);
        Assert.That(sessions.TryRunWithBinding(after, () => 42, out _), Is.False);
    }

    [Test]
    public async Task TrustedTransferAdmissionIsSingleUseEvenAfterExplicitLogoutAndNormalRelogin()
    {
        var database = await OpenAsync();
        var created = await database.Accounts.CreateAsync("alice", "correct horse battery staple", "default", "Server");
        string accountId = created.After!.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var playerId = new PlayerId(4);
        var sessionId = lifecycle.Open(playerId);
        var player = new PlayerSnapshot(playerId, "alice", false, 100, 100, 20, 20, new(0, 0), false, 0) { SessionId = sessionId };
        var transferred = await sessions.EstablishTrustedTransferBindingAsync(player, accountId);
        Assert.That(transferred, Is.Not.Null);
        Assert.That(sessions.TryGetBinding(player, out var current), Is.True);
        Assert.That(current, Is.EqualTo(transferred!.Value));
        Assert.That(sessions.Logout(playerId, sessionId).Succeeded, Is.True);
        Assert.That(await sessions.EstablishTrustedTransferBindingAsync(player, accountId), Is.Null);
        Assert.That(sessions.TryGetAccount(playerId, out _), Is.False);

        Assert.That((await sessions.LoginAsync(playerId, "alice", "correct horse battery staple", expectedSession: sessionId)).Succeeded, Is.True);
        Assert.That(sessions.TryGetBinding(player, out var manual), Is.True);
        Assert.That(manual.AuthenticationId, Is.Not.EqualTo(transferred.Value.AuthenticationId));
        Assert.That(await sessions.EstablishTrustedTransferBindingAsync(player, accountId), Is.Null);
        Assert.That(sessions.TryGetBinding(player, out current), Is.True);
        Assert.That(current, Is.EqualTo(manual));

        lifecycle.Close(playerId, sessionId);
        var replacement = player with { SessionId = lifecycle.Open(playerId) };
        Assert.That(await sessions.EstablishTrustedTransferBindingAsync(replacement, accountId), Is.Not.Null);
    }

    [Test]
    public async Task FailedPasswordBudgetSurvivesReconnectAndExpires()
    {
        var db = await OpenAsync();
        var lifecycle = new FakeLifecycle();
        var clock = new LoginClock();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle, options: new(MaximumLoginAttempts: 2, LoginCooldownSeconds: 30), clock: clock);
        await db.Accounts.CreateAsync("alice", "correct-password", "default", "test");
        await db.Accounts.CreateAsync("bob", "correct-password", "default", "test");
        var id = new PlayerId(1);
        var session = lifecycle.Open(id);
        Assert.That((await sessions.LoginAsync(id, "alice", "bad", expectedSession: session)).Code, Is.EqualTo("account.invalid-credentials"));
        Assert.That((await sessions.LoginAsync(id, "Alice", "bad", expectedSession: session)).Code, Is.EqualTo("account.invalid-credentials"));
        lifecycle.Close(id, session);
        session = lifecycle.Open(id);
        Assert.That((await sessions.LoginAsync(id, "ALICE", "correct-password", expectedSession: session)).Code, Is.EqualTo("account.login-throttled"));
        Assert.That((await sessions.LoginAsync(id, "bob", "correct-password", expectedSession: session)).Succeeded, Is.True);
        sessions.Logout(id, session);
        clock.Seconds = 30;
        Assert.That((await sessions.LoginAsync(id, "alice", "correct-password", expectedSession: session)).Succeeded, Is.True);
    }

    [Test]
    public async Task ReservedSlotRequiresVerifiedConnectionAndCurrentGroup()
    {
        var db = await OpenAsync();
        using var refresh = db.StartAuthorizationRefresh();
        var admin = (await db.Accounts.CreateAsync("Admin", "example password", "admin", "test")).After!;
        admin = (await db.Accounts.RecordLoginWithConnectionAsync(admin.Name, DateTimeOffset.UtcNow, admin.Revision,
            "test", "192.0.2.1", "Admin-UUID")).After!;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var identity = new Vega.Contracts.Networking.ConnectionMetadataSnapshot(new(2), "127.0.0.1", "192.0.2.1:12345",
            Vega.Contracts.Networking.ConnectionForwardingProvenance.TrustedForwarder, Vega.Contracts.Networking.ClientPlatformInfo.Unknown,
            "Admin-UUID", Vega.Contracts.Networking.ConnectionLoginPhase.ProtocolAccepted);
        Assert.That(await sessions.CanUseReservedSlotAsync("Admin", identity, default), Is.True);
        Assert.That(await sessions.CanUseReservedSlotAsync("Admin", identity with { EffectiveEndpoint = "192.0.2.2" }, default), Is.False);
        Assert.That(await sessions.CanUseReservedSlotAsync("Admin", identity with { ClientUuid = "Unknown" }, default), Is.False);
        Assert.That(await sessions.CanUseReservedSlotAsync("Admin", identity with { ForwardingProvenance =
            Vega.Contracts.Networking.ConnectionForwardingProvenance.UntrustedForwardingMetadata }, default), Is.False);
        using var noUuid = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle, uuidLoginEnabled: false);
        Assert.That(await noUuid.CanUseReservedSlotAsync("Admin", identity, default), Is.False);
        var transfer = identity with { TrustedTransferAccountId = admin.Id.Value.ToString(), ClientUuid = null };
        Assert.That(await noUuid.CanUseReservedSlotAsync("Admin", transfer, default), Is.True);
        await db.Accounts.SetGroupAsync(admin.Name, "default", admin.Revision, "test");
        Assert.That(await sessions.CanUseReservedSlotAsync("Admin", identity, default), Is.False);

    }

    [Test]
    public async Task CommandSyntaxHonorsIndependentUsernameSettings()
    {
        var db = await OpenAsync();
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var id = new PlayerId(3);
        var session = lifecycle.Open(id);
        var principal = new TestPlayer(id, session, permissions);
        var invocation = new CommandInvocation("register", ["alternate", "fixture-password"], principal, new Sink());
        var defaults = new AuthenticationOptions();
        var register = new RegisterAccountCommand(sessions, defaults.AllowRegisterAnyUsername);
        Assert.That((await register.ExecuteAsync(invocation, default)).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(await db.Accounts.FindByNameAsync("alternate"), Is.Null);
        Assert.That((await new RegisterAccountCommand(sessions, true).ExecuteAsync(invocation, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        sessions.Logout(id, session);
        var login = invocation with { Name = "login" };
        Assert.That((await new LoginAccountCommand(sessions, false).ExecuteAsync(login, default)).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await new LoginAccountCommand(sessions, defaults.AllowLoginAnyUsername).ExecuteAsync(login, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    private sealed class LoginClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private ValueTask<SqliteVegaDatabase> OpenAsync() => SqliteVegaDatabase.OpenAsync(
        new SqliteVegaDatabaseOptions(Path.Combine(testDirectory, "vega.db")));

    [Test]
    public async Task RelatedAccountsUseWholeAddressOrExactTokenAndReturnOnlyOnePageOfNames()
    {
        var accounts = (await OpenAsync()).Accounts;
        async Task Add(string name, string token, params string[] addresses)
        {
            var current = (await accounts.CreateAsync(name, "example password", "default", "server")).After!;
            foreach (string ip in addresses)
                current = (await accounts.RecordLoginWithConnectionAsync(name, DateTimeOffset.UtcNow, current.Revision,
                    name, ip, token)).After!;
        }
        await Add("Alpha", "token", "192.0.2.1", "192.0.2.4");
        await Add("Beta", "token", "192.0.2.11");
        await Add("Gamma", "TOKEN", "192.0.2.10", "192.0.2.8");
        var address = System.Net.IPAddress.Parse("192.0.2.1");
        Assert.That((await accounts.FindRelatedAccountsAsync(address, null, 1, 8)).Names, Is.EqualTo(new[] { "Alpha" }));
        var first = await accounts.FindRelatedAccountsAsync(address, "token", 1, 1);
        Assert.That(first.Names, Is.EqualTo(new[] { "Alpha" }));
        Assert.That(first.Total, Is.EqualTo(2));
        Assert.That((await accounts.FindRelatedAccountsAsync(address, "token", 2, 1)).Names, Is.EqualTo(new[] { "Beta" }));
        Assert.That((await accounts.FindRelatedAccountsAsync(null, "token", int.MaxValue, 8)).Names, Is.Empty);
        Assert.That((await accounts.FindRelatedAccountsAsync(null, "", 1, 8)).Total, Is.Zero);
    }

    [Test]
    public async Task ReturningPlayerUsesExactUuidAndAnyPreviouslyAuthenticatedIpUntilPasswordReset()
    {
        var database = await OpenAsync();
        var account = (await database.Accounts.CreateAsync("Alice", "example password", "default", "server")).After!;
        const string token = "CaseSensitive-ID";
        var before = account;
        foreach (string ip in new[] { "192.0.2.1", "192.0.2.2", "10.10.11.1" })
            account = (await database.Accounts.RecordLoginWithConnectionAsync(account.Name, DateTimeOffset.UtcNow, account.Revision,
                account.Name, ip, token)).After!;
        Assert.That(await database.Accounts.IsKnownConnectionAsync(account, "192.0.2.1", token), Is.True);
        Assert.That(await database.Accounts.IsKnownConnectionAsync(account, "192.0.2.3", token), Is.False);
        Assert.That(await database.Accounts.IsKnownConnectionAsync(account, "192.0.2.1", token.ToLowerInvariant()), Is.False);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(account, "192.0.255.255", token), Is.True, "earlier network");
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(account, "10.10.1.2", token), Is.True);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(account, "10.1.1.2", token), Is.False);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(account, "192.0.2.3", token.ToLowerInvariant()), Is.False);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(account, "::ffff:192.0.2.1", token), Is.False);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(before, "192.0.2.1", token), Is.False, "stale revision");
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var id = new PlayerId(2);
        var session = lifecycle.Open(id);
        var player = new PlayerSnapshot(id, "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
        {
            SessionId = session, Connection = new(new(2), "127.0.0.1", "192.0.2.1:10000",
                Vega.Contracts.Networking.ConnectionForwardingProvenance.TrustedForwarder,
                Vega.Contracts.Networking.ClientPlatformInfo.Unknown, token, Vega.Contracts.Networking.ConnectionLoginPhase.FullyConnected)
        };
        lifecycle.Enter(player);
        Assert.That(() => sessions.TryGetBinding(player, out _), Is.True.After(5000, 20));
        var current = (await database.Accounts.FindByNameAsync("alice"))!;
        var reset = await database.Accounts.ChangePasswordAsync("alice", "different password", current.Revision, "server");
        Assert.That(reset.Succeeded, Is.True);
        Assert.That(await database.Accounts.IsKnownConnectionAsync(reset.After!, "192.0.2.1", token), Is.False);
        Assert.That(await database.Accounts.IsKnownIpv4NetworkAsync(reset.After!, "192.0.2.1", token), Is.False);
    }

    [Test]
    public async Task TransferredGuestDoesNotAutomaticallyAuthenticateKnownAccount()
    {
        var database = await OpenAsync();
        const string uuid = "Known-UUID", ip = "192.0.2.1";
        var account = (await database.Accounts.CreateAsync("Alice", "fixture password", "default", "server")).After!;
        await database.Accounts.RecordLoginWithConnectionAsync(account.Name, DateTimeOffset.UtcNow,
            account.Revision, account.Name, ip, uuid);
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle);
        var guest = new PlayerSnapshot(new(2), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
        {
            SessionId = lifecycle.Open(new(2)), Connection = new(new(2), ip, ip,
                Vega.Contracts.Networking.ConnectionForwardingProvenance.Direct,
                Vega.Contracts.Networking.ClientPlatformInfo.Unknown, uuid,
                Vega.Contracts.Networking.ConnectionLoginPhase.FullyConnected) { TrustedTransferAccountId = "guest:Alice" }
        };
        lifecycle.Enter(guest);
        var ordinary = guest with { Id = new(3), SessionId = lifecycle.Open(new(3)),
            Connection = guest.Connection! with { ConnectionId = new(3), TrustedTransferAccountId = null } };
        lifecycle.Enter(ordinary);
        Assert.That(() => sessions.TryGetBinding(ordinary, out _), Is.True.After(5000, 20));
        Assert.That(sessions.TryGetBinding(guest, out _), Is.False,
            "An admitted transfer of a logged-out character must remain unauthenticated.");
    }

    [Test]
    public async Task AuthenticationVetoCoversEveryVerifiedBindingPathAndRetiresWithThePlugin()
    {
        var db = await OpenAsync();
        const string password = "fixture password", uuid = "CaseSensitive-ID", ip = "192.0.2.2";
        var account = (await db.Accounts.CreateAsync("alice", password, "default", "server")).After!;
        account = (await db.Accounts.RecordLoginWithConnectionAsync(account.Name, DateTimeOffset.UtcNow,
            account.Revision, account.Name, ip, uuid)).After!;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var player = new PlayerSnapshot(new(2), "alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
        {
            SessionId = lifecycle.Open(new(2)), Connection = new(new(2), ip, ip,
                Vega.Contracts.Networking.ConnectionForwardingProvenance.Direct, Vega.Contracts.Networking.ClientPlatformInfo.Unknown, uuid,
                Vega.Contracts.Networking.ConnectionLoginPhase.FullyConnected)
        };
        var calls = new System.Collections.Concurrent.ConcurrentQueue<PlayerAuthenticationAttempt>();
        lifecycle.Current = player;
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var established = new List<PlayerAccountBinding>();
        sessions.BindingEstablished += established.Add;
        var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new IdentityLogger())
            { World = new(Id: WorldId.Primary), Identity = new(Sessions: sessions) }, new("Plugin.LoginPolicy", Path.GetTempPath()));
        Assert.That(scope.Activity.AuthenticationPolicyAvailable, Is.True);
        scope.Activity.BeforeAuthentication(attempt =>
        {
            calls.Enqueue(attempt);
            if (attempt.Method == PlayerAuthenticationMethod.UuidReconnect) reconnect.TrySetResult();
            return AuthenticationPolicyDecision.Reject;
        });
        try
        {
            Assert.That((await sessions.LoginAsync(player.Id, "alice", "wrong", expectedSession: player.SessionId)).Code, Is.EqualTo("account.invalid-credentials"));
            Assert.That(calls, Is.Empty);
            lifecycle.Enter(player);
            await reconnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That((await sessions.LoginAsync(player.Id, "alice", password, expectedSession: player.SessionId)).Code, Is.EqualTo("account.authentication-denied"));
            Assert.That(await sessions.EstablishTrustedTransferBindingAsync(player, account.Id.Value.ToString()), Is.Null);
            Assert.That(await sessions.EstablishTrustedTransferBindingAsync(player, account.Id.Value.ToString()), Is.Null);
            Assert.That((await sessions.RegisterAsync(player.Id, "new-member", password, expectedSession: player.SessionId)).Code, Is.EqualTo("account.authentication-denied"));
            Assert.That(calls.Select(a => a.Method), Is.EqualTo(new[] { PlayerAuthenticationMethod.UuidReconnect, PlayerAuthenticationMethod.Password,
                PlayerAuthenticationMethod.TrustedTransfer, PlayerAuthenticationMethod.Registration }));
            Assert.That(calls.All(a => a.PlayerId == player.Id && a.SessionId == player.SessionId), Is.True);
            Assert.That(calls.First().AccountId, Is.EqualTo(account.Id));
            Assert.That(calls.First().AccountName, Is.EqualTo(account.Name));
            Assert.That(calls.First().HasConnectionIdentity && calls.First().MatchesLastConnection, Is.True);
            Assert.That(calls.Last().MatchesLastConnection, Is.False);
            Assert.That(calls.Select(a => a.MatchesKnownIpv4Network), Is.EqualTo(new[] { true, true, true, false }));
            Assert.That(typeof(PlayerAuthenticationAttempt).GetProperties().Select(p => p.Name),
                Is.EquivalentTo(new[] { "PlayerId", "SessionId", "AccountId", "AccountName", "Method", "GroupName", "AccountRevision", "HasConnectionIdentity", "MatchesLastConnection", "MatchesKnownIpv4Network" }),
                "The policy payload must not begin exposing credentials or connection metadata.");
            Assert.That((await db.Accounts.FindByNameAsync("alice"))!.Revision, Is.EqualTo(account.Revision));
            Assert.That((await db.Accounts.FindByNameAsync("new-member"))!.LastSeenUtc, Is.Null);
            Assert.That(sessions.TryGetBinding(player, out _), Is.False);
            Assert.That(established, Is.Empty);
        }
        finally { await scope.DisposeAsync(); }
        Assert.That((await sessions.LoginAsync(player.Id, "alice", password, expectedSession: player.SessionId)).Succeeded, Is.True);
        Assert.That(established, Has.Count.EqualTo(1));
        Assert.That(calls, Has.Count.EqualTo(4));
    }

    private sealed class LoginVerifier(Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision> verify) : VegaPlugin
    {
        public override Vega.Contracts.Modules.VegaModuleDescriptor Descriptor { get; } = new("Verifier", "1.0.0", []);
        protected override void Configure() => Authentication.BeforeAuthentication(verify);
    }

    [Test]
    public async Task RequiredPolicyCannotBeBypassedByFailureRetirementOrAnUnrelatedPlugin()
    {
        var db = await OpenAsync();
        const string password = "fixture password";
        var account = (await db.Accounts.CreateAsync("alice", password, "default", "server")).After!;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions,
            new LocalizationService("en-US"), lifecycle, options: new() { RequiredPolicyPlugin = "Verifier" });
        var slot = new PlayerId(5);
        var id = lifecycle.Open(slot);
        var player = new PlayerSnapshot(slot, "alice", false, 100, 100, 20, 20, new(0, 0), false, 0) { SessionId = id };
        HotModuleRegistrationScope Scope(string name) => new(new(new CommandDispatcher([]), new IdentityLogger())
            { World = new(Id: WorldId.Primary), Identity = new(Sessions: sessions) }, new(name, Path.GetTempPath()));
        async Task Denied()
        {
            Assert.That((await sessions.LoginAsync(slot, "alice", password, expectedSession: id)).Code,
                Is.EqualTo("account.authentication-denied"));
            Assert.That(sessions.TryGetAccount(slot, out _), Is.False);
        }

        await Denied();
        Assert.That(await sessions.EstablishTrustedTransferBindingAsync(player, account.Id.Value.ToString()), Is.Null);
        Assert.That((await sessions.RegisterAsync(slot, "new-account", password, expectedSession: id)).Code,
            Is.EqualTo("account.authentication-denied"));
        await using var unrelated = Scope("Different");
        unrelated.Activity.BeforeAuthentication(_ => AuthenticationPolicyDecision.Allow);
        await Denied();
        await using (var broken = Scope("Verifier"))
        {
            await broken.StartModule(new LoginVerifier(_ => throw new InvalidOperationException("test")));
            await Denied();
        }
        await Denied();
        await using (var retiring = Scope("Verifier"))
        {
            await retiring.StartModule(new LoginVerifier(_ => AuthenticationPolicyDecision.Allow));
            await retiring.DrainForRetirementAsync(default);
            await Denied();
        }
        PlayerAuthenticationAttempt observed = default;
        await using var active = Scope("verifier");
        await active.StartModule(new LoginVerifier(value =>
        {
            observed = value;
            return AuthenticationPolicyDecision.Allow;
        }));
        Assert.That((await sessions.LoginAsync(slot, "alice", password, expectedSession: id)).Succeeded, Is.True);
        Assert.That(observed.GroupName, Is.EqualTo(account.GroupName));
        Assert.That(observed.AccountRevision, Is.EqualTo(account.Revision));
        Assert.That(observed.SessionId, Is.EqualTo(id));
    }

    [Test]
    public async Task AuthenticationPolicyCannotBindAReplacementSessionOrSuppressSubsequentVetoAfterFault()
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("alice", "fixture password", "default", "server")).After!;
        var lifecycle = new FakeLifecycle();
        using var permissions = new PlayerSessionAuthorizationService(lifecycle);
        using var sessions = new PlayerAccountSessionService(db.Accounts, db.Authorization, permissions, new LocalizationService("en-US"), lifecycle);
        var slot = new PlayerId(5);
        var original = lifecycle.Open(slot);
        await using var fault = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new IdentityLogger())
            { World = new(Id: WorldId.Primary), Identity = new(Sessions: sessions) }, new("Plugin.Fault", Path.GetTempPath()));
        fault.Activity.BeforeAuthentication(_ => throw new InvalidOperationException("test"));
        await using var second = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new IdentityLogger())
            { World = new(Id: WorldId.Primary), Identity = new(Sessions: sessions) }, new("Plugin.Other", Path.GetTempPath()));
        bool reject = true;
        second.Activity.BeforeAuthentication(attempt =>
        {
            if (reject) return AuthenticationPolicyDecision.Reject;
            lifecycle.Open(attempt.PlayerId);
            return AuthenticationPolicyDecision.Allow;
        });
        Assert.That((await sessions.LoginAsync(slot, "alice", "fixture password", expectedSession: original)).Code, Is.EqualTo("account.authentication-denied"));
        reject = false;
        Assert.That((await sessions.LoginAsync(slot, "alice", "fixture password", expectedSession: original)).Code, Is.EqualTo("account.session-changed"));
        Assert.That(fault.Faults.Count, Is.GreaterThan(0));
        Assert.That(sessions.TryGetAccount(slot, out _), Is.False);
        Assert.That((await db.Accounts.FindByNameAsync("alice"))!.Revision, Is.EqualTo(account.Revision));
    }

    private sealed class FakeLifecycle : IdentityDirectory, IPlayerSessionLifecycle, IPlayerSessionEnteredWorld
    {
        public event Action<PlayerSnapshot>? EnteredWorld;
        public void Enter(PlayerSnapshot player) => EnteredWorld?.Invoke(player);
        public event Action<PlayerSessionOpened>? Opened;
        public event Action<PlayerSessionClosed>? Closed;

        public void Close(PlayerId playerId, PlayerSessionId? sessionId = null) => Closed?.Invoke(new PlayerSessionClosed(
            sessionId ?? PlayerSessionId.New(),
            playerId,
            "Player",
            DateTimeOffset.UtcNow));

        public PlayerSessionId Open(PlayerId playerId)
        {
            PlayerSessionId session = PlayerSessionId.New();
            Opened?.Invoke(new PlayerSessionOpened(session, playerId, "Player", DateTimeOffset.UtcNow));
            return session;
        }
    }
}
