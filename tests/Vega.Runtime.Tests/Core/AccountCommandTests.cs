using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Modules.Administration;
using Vega.Persistence.Sqlite;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class AccountCommandTests
{
    private string directory = null!;

    [SetUp]
    public void SetUp() => directory = Path.Combine(
        Path.GetTempPath(), "Vega.AccountCommand.Tests", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Test]
    public async Task RunningDatabaseSeesRemoteGroupPermissionChanges()
    {
        var options = new SqliteVegaDatabaseOptions(Path.Combine(directory, "shared.db"));
        var primary = SqliteVegaDatabase.Create(options);
        var backend = SqliteVegaDatabase.Create(options);
        await primary.InitializeAsync();
        await backend.InitializeAsync();
        Assert.That(backend.Authorization.TryGetGroup("remote", out _), Is.False);
        var created = await primary.Authorization.CreateGroupAsync("remote", "default", "server");
        var granted = await primary.Authorization.SetPermissionAsync("remote", "audit.view", PermissionEffect.Grant, created.After!.Revision, "server");
        Assert.That(granted.Succeeded, Is.True);
        Assert.That(() => backend.Authorization.HasPermission("remote", "audit.view"), Is.True.After(3000, 50));
        var revoked = await primary.Authorization.SetPermissionAsync("remote", "audit.view", null, granted.After!.Revision, "server");
        Assert.That(revoked.Succeeded, Is.True);
        Assert.That(() => backend.Authorization.HasPermission("remote", "audit.view"), Is.False.After(3000, 50));
    }

    [Test]
    public async Task RunningDatabaseSeesRemoteLeaseAndRegionChanges()
    {
        var options = new SqliteVegaDatabaseOptions(Path.Combine(directory, "shared.db"));
        var primary = await SqliteVegaDatabase.OpenAsync(options);
        var backend = await SqliteVegaDatabase.OpenAsync(options);
        AccountId account = (await primary.Accounts.CreateAsync("Alice", "correct horse battery staple", "default", "server")).After!.Id;
        var now = DateTimeOffset.UtcNow;
        Assert.That(backend.RoleLeases.FindActive(account, now), Is.Null);
        Assert.That(backend.Regions.FindTopRegion(10, 10), Is.Null);
        var lease = await primary.RoleLeases.GrantAsync(account, "default", now, now.AddHours(1), "server");
        await primary.Regions.CreateAsync(Vega.Contracts.Worlds.WorldId.Primary, "Arena", 5, 5, 20, 20, 1, null, "server");
        Assert.That(() => backend.RoleLeases.FindActive(account, now), Is.Not.Null.After(3000, 50));
        Assert.That(() => backend.Regions.FindTopRegion(10, 10), Is.Not.Null.After(3000, 50));
        await primary.RoleLeases.RevokeAsync(lease.After!.Id, lease.After.Revision, "server");
        Assert.That(() => backend.RoleLeases.FindActive(account, now), Is.Null.After(3000, 50));
    }

    [Test]
    public async Task LegacyUserAddDelAndHelpReuseExistingAccountAuthority()
    {
        var database = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(directory, "vega.db")));
        var command = new AccountCommand(database.Accounts, database.Authorization);
        var dispatcher = new CommandDispatcher([command, new UserCommand(command)]);
        var create = new CommandInvocation("user", ["add", "Alice", "correct horse battery staple", "default"], ServerPrincipal.Instance, NullOutput.Instance);
        Assert.That((await dispatcher.DispatchAsync(create)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await database.Accounts.FindByNameAsync("Alice"))!.DisplayName, Is.EqualTo("Alice"));
        Assert.That((await dispatcher.DispatchAsync(create with { Arguments = ["list"] })).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(create with { Arguments = ["help"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(create with { Arguments = ["del", "Alice"], Principal = new InspectorPrincipal() })).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await dispatcher.DispatchAsync(create with { Arguments = ["del", "Alice"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(await database.Accounts.FindByNameAsync("Alice"), Is.Null);
    }

    [Test]
    public async Task UserCommandPublishesCredentialFreePoliciesAndCommittedResultsThroughPluginActivation()
    {
        var database = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(directory, "vega.db")));
        var command = new UserCommand(new AccountCommand(database.Accounts, database.Authorization));
        var dispatcher = new CommandDispatcher([command]);
        var game = new ObservationQueue();
        await using var scope = new HotModuleRegistrationScope(
            new(dispatcher, new QuietLogger()) {
                Identity = new() { UserCommands = command }, World = new(WorldId.Primary), Players = new(GameThread: game)
            }, new("UserAudit", directory));
        var before = new List<UserCommandContext>();
        var completed = new List<UserCommandCompleted>();
        bool vetoDeletion = true;
        scope.Activity.BeforeUserCommand(context =>
        {
            before.Add(context);
            return context.Action == UserCommandAction.Delete && vetoDeletion
                ? CommandPolicyDecision.Reject("protected") : CommandPolicyDecision.Allow;
        });
        scope.Activity.OnUserCommandCompleted(completed.Add);
        var request = new CommandInvocation("user", [], ServerPrincipal.Instance, NullOutput.Instance);
        ValueTask<CommandExecutionResult> Run(params string[] args) =>
            dispatcher.DispatchAsync(request with { Arguments = args });
        const string first = "private initial user password", next = "private replacement password";

        Assert.That((await Run()).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await Run("password", "Alice")).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await Run("list")).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(request with { Principal = new InspectorPrincipal(),
            Arguments = ["del", "Alice"] })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(before, Is.Empty);
        Assert.That((await Run("help")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await Run("add", "Alice", first, "default")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await Run("password", "Alice", next)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(await database.Accounts.VerifyPasswordAsync("Alice", next), Is.True);
        Assert.That(await database.Accounts.VerifyPasswordAsync("Alice", first), Is.False);
        Assert.That((await Run("group", "Alice", "admin")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await database.Accounts.FindByNameAsync("Alice"))?.GroupName, Is.EqualTo("admin"));
        Assert.That((await Run("del", "Alice")).ErrorCode, Is.EqualTo("command.policy_rejected"));
        Assert.That(await database.Accounts.FindByNameAsync("Alice"), Is.Not.Null);
        vetoDeletion = false;
        Assert.That((await Run("del", "Alice")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(await database.Accounts.FindByNameAsync("Alice"), Is.Null);
        var missing = await Run("del", "Alice");
        Assert.That(missing.Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(completed, Is.Empty);
        game.Drain();
        Assert.That(completed.Select(value => value.Command), Is.EqualTo(before));
        Assert.That(before.Select(value => (value.Action, value.TargetAccount, value.TargetGroup)), Is.EqualTo(new[]
        {
            (UserCommandAction.Help, (string?)null, (string?)null), (UserCommandAction.Add, "Alice", "default"),
            (UserCommandAction.Password, "Alice", null), (UserCommandAction.Group, "Alice", "admin"),
            (UserCommandAction.Delete, "Alice", null), (UserCommandAction.Delete, "Alice", null),
            (UserCommandAction.Delete, "Alice", null)
        }));
        Assert.That(completed[4].Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(completed[4].ErrorCode, Is.EqualTo("command.policy_rejected"));
        Assert.That(completed[6].ErrorCode, Is.EqualTo(missing.ErrorCode));
        Assert.That(completed.All(value => value.Command.IsServer && value.Command.ActorName == "Server"), Is.True);
        var visible = System.Text.Json.JsonSerializer.Serialize(completed);
        Assert.That(visible, Does.Not.Contain(first).And.Not.Contain(next));

        await Run("help");
        await scope.DisposeAsync();
        await Run("help");
        game.Drain();
        Assert.That(before, Has.Count.EqualTo(8));
        Assert.That(completed, Has.Count.EqualTo(7));
    }

    private sealed class QuietLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }

    private sealed class ObservationQueue : IGameThreadDispatcher
    {
        private readonly Queue<Action> pending = new();
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => false;
        public void AssertGameThread() => throw new NotSupportedException();
        public bool TryPost(string name, Action action) { pending.Enqueue(action); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
        public void Drain() { while (pending.TryDequeue(out var action)) action(); }
    }

    [Test]
    public async Task TemporaryGroupCommandsGrantListAndRevokePersistentLeaseFromModule()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-23T12:00:00Z");
        var time = new FixedTimeProvider(now);
        SqliteVegaDatabase database = await SqliteVegaDatabase.OpenAsync(
            new SqliteVegaDatabaseOptions(Path.Combine(directory, "vega.db")));
        await database.Authorization.CreateGroupAsync("moderator", "default", "Server");
        AccountMutationResult account = await database.Accounts.CreateAsync(
            "Alice", "correct horse battery staple", "default", "Server");
        var command = new AccountCommand(
            database.Accounts, database.Authorization, database.RoleLeases, time);

        CommandExecutionResult granted = await ExecuteAsync(command, "temp", "Alice", "moderator", "90m");
        RoleLeaseSnapshot? lease = database.RoleLeases.FindActive(account.After!.Id, now);
        CommandExecutionResult listed = await ExecuteAsync(command, "temp-list");
        CommandExecutionResult revoked = await ExecuteAsync(command, "temp-clear", "Alice");

        Assert.Multiple(() =>
        {
            Assert.That(granted.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(lease!.GroupName, Is.EqualTo("moderator"));
            Assert.That(lease.ExpiresAt, Is.EqualTo(now.AddMinutes(90)));
            Assert.That(listed.Messages, Has.Count.EqualTo(1));
            Assert.That(revoked.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(database.RoleLeases.FindActive(account.After.Id, now), Is.Null);
        });
    }

    [Test]
    public async Task CompatibilityCommandsReuseAccountInspectionAndRoleLeaseAuthority()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-08-23T12:00:00Z");
        SqliteVegaDatabase database = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(directory, "vega.db")));
        await database.Authorization.CreateGroupAsync("moderator", "default", "Server");
        var created = await database.Accounts.CreateAsync("Alice", "correct horse battery staple", "default", "Server");
        Assert.That(created.After!.RegisteredUtc, Is.Not.Null);
        var recorded = await database.Accounts.RecordLoginWithConnectionAsync("Alice", now, created.After.Revision, "Alice", "192.0.2.12", "0123456789abcdefghij");
        Assert.That(recorded.After?.LastKnownIp, Is.EqualTo("192.0.2.12"));
        Assert.That((await database.Accounts.FindByNameAsync("Alice"))?.LastKnownUuid, Is.EqualTo("0123456789abcdefghij"));
        var account = new AccountCommand(database.Accounts, database.Authorization, database.RoleLeases, new FixedTimeProvider(now));
        var dispatcher = new CommandDispatcher([new AccountInfoCommand(account), new AccountInfoCommand(account, byId: true),
            new TempGroupCommand(account), new TempGroupCommand(account, extended: true)]);
        var info = new CommandInvocation("ai", ["Alice"], new InspectorPrincipal(), NullOutput.Instance);
        Assert.That((await dispatcher.DispatchAsync(info)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(info with { Name = "tempgroup", Arguments = ["Alice", "moderator", "1h"] })).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        var grant = info with { Name = "tempgroup", Arguments = ["Alice", "moderator", "1h"], Principal = ServerPrincipal.Instance };
        Assert.That((await dispatcher.DispatchAsync(grant)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(database.RoleLeases.FindActive(created.After!.Id, now)?.GroupName, Is.EqualTo("moderator"));
        Assert.That((await dispatcher.DispatchAsync(grant with { Arguments = ["Alice", "clear"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(database.RoleLeases.FindActive(created.After.Id, now), Is.Null);
        string id = created.After.Id.Value.ToString();
        Assert.That((await dispatcher.DispatchAsync(info with { Name = "ai-id", Arguments = [id] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(grant with { Name = "tg", Arguments = ["add", id, "moderator"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(database.RoleLeases.FindActive(created.After.Id, now)?.ExpiresAt, Is.EqualTo(DateTimeOffset.MaxValue));
        Assert.That((await dispatcher.DispatchAsync(grant with { Name = "tg", Arguments = ["info", id] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(grant with { Name = "tg", Arguments = ["del", id] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(database.RoleLeases.FindActive(created.After.Id, now), Is.Null);
        Assert.That((await dispatcher.DispatchAsync(grant with { Name = "tg", Arguments = ["add", id, "moderator", "10h-30m+2m"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(database.RoleLeases.FindActive(created.After.Id, now)?.ExpiresAt, Is.EqualTo(now.AddMinutes(572)));
    }

    [Test]
    public async Task GroupOptionsAlsoProtectDeletionAndPasswordChangesThroughBothCommands()
    {
        var database = await SqliteVegaDatabase.OpenAsync(new(Path.Combine(directory, "vega.db")));
        var protectedUser = (await database.Accounts.CreateAsync("Bob", "original password", "admin", "Server")).After!;
        await database.Accounts.CreateAsync("Alice", "original password", "default", "Server");
        var principal = new DelegatingPrincipal();
        var accounts = new AccountCommand(database.Accounts, database.Authorization, playerAuthorization: principal,
            groupAssignments: new Dictionary<string, HashSet<string>> { ["moderator"] = ["default"] });
        var dispatcher = new CommandDispatcher([accounts, new UserCommand(accounts)]);
        foreach (var name in new[] { "user", "account" })
        {
            var change = new CommandInvocation(name, ["password", "Bob", "replacement password"], principal, NullOutput.Instance);
            var remove = change with { Arguments = [name == "user" ? "del" : "delete", "Bob"] };
            Assert.That((await dispatcher.DispatchAsync(change)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
            Assert.That((await dispatcher.DispatchAsync(remove)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
        }
        Assert.That((await database.Accounts.FindByNameAsync("Bob"))?.Revision, Is.EqualTo(protectedUser.Revision));
        var permitted = new CommandInvocation("user", ["password", "Alice", "replacement password"], principal, NullOutput.Instance);
        Assert.That((await dispatcher.DispatchAsync(permitted)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(permitted with { Arguments = ["del", "Alice"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    [Test]
    public async Task DelegatedChangesCheckTheTemporaryGroupAndRejectANewerGrantFromAnotherHost()
    {
        var database = await SqliteVegaDatabase.OpenAsync(new(Path.Combine(directory, "vega.db")));
        var other = await SqliteVegaDatabase.OpenAsync(new(database.DatabasePath));
        var user = (await database.Accounts.CreateAsync("Alice", "original password", "default", "Server")).After!;
        var now = DateTimeOffset.UtcNow;
        var absent = new AccountGroupCheck(user.Id, now, null, null);
        var later = now.AddSeconds(1);
        var grant = await other.RoleLeases.GrantAsync(user.Id, "admin", later, later.AddHours(1), "Server");
        Assert.That(grant.Succeeded, Is.True);
        var principal = new DelegatingPrincipal();
        var accounts = new AccountCommand(other.Accounts, other.Authorization, other.RoleLeases,
            new FixedTimeProvider(later), new Dictionary<string, HashSet<string>> { ["moderator"] = ["default"] }, principal);
        var dispatcher = new CommandDispatcher([accounts, new UserCommand(accounts)]);
        string[][] blocked = [["password", "Alice", "new password"], ["group", "Alice", "default"], ["del", "Alice"]];
        foreach (var args in blocked)
        {
            var invocation = new CommandInvocation("user", args, principal, NullOutput.Instance);
            Assert.That((await dispatcher.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
        }

        // The first host saw no lease. A new grant between authorization and commit invalidates all four operations.
        const string conflict = "role-lease.revision-conflict";
        Assert.That((await database.Accounts.ChangePasswordAsync(user.Name, "new password", user.Revision, "Op", groupCheck: absent)).Code, Is.EqualTo(conflict));
        Assert.That((await database.Accounts.SetGroupAsync(user.Name, "default", user.Revision, "Op", groupCheck: absent)).Code, Is.EqualTo(conflict));
        Assert.That((await database.Accounts.DeleteAsync(user.Name, user.Revision, "Op", groupCheck: absent)).Code, Is.EqualTo(conflict));
        Assert.That((await database.RoleLeases.GrantConditionalAsync(user.Id, "default", now, now.AddHours(1),
            "Op", user.Revision, null, null)).Code, Is.EqualTo(conflict));
        Assert.That((await database.Accounts.FindByNameAsync(user.Name))?.Revision, Is.EqualTo(user.Revision));
        Assert.That(await database.Accounts.VerifyPasswordAsync(user.Name, "original password"), Is.True);
        // Read the committed assignment independently of either process's one-second local cache.
        var reopened = await SqliteVegaDatabase.OpenAsync(new(database.DatabasePath));
        Assert.That(reopened.RoleLeases.FindActive(user.Id, later)?.Id, Is.EqualTo(grant.After!.Id));
    }

    [Test]
    public async Task GroupOptionsRestrictPermanentAndTemporaryAssignmentsEvenWithDelegationPermission()
    {
        var database = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(directory, "vega.db")));
        await database.Authorization.CreateGroupAsync("moderator", "default", "Server");
        await database.Accounts.CreateAsync("Op", "correct horse battery staple", "moderator", "Server");
        await database.Accounts.CreateAsync("Alice", "correct horse battery staple", "default", "Server");
        var principal = new DelegatingPrincipal();
        var command = new AccountCommand(database.Accounts, database.Authorization, database.RoleLeases,
            playerAuthorization: principal, groupAssignments: new Dictionary<string, HashSet<string>> { ["moderator"] = ["default"] });
        var invocation = new CommandInvocation("account", ["group", "Alice", "vip"], principal, NullOutput.Instance);
        Assert.That((await command.ExecuteAsync(invocation, default)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
        Assert.That((await command.ExecuteAsync(invocation with { Arguments = ["temp", "Alice", "vip", "1h"] }, default)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
        Assert.That((await command.ExecuteAsync(invocation with { Arguments = ["temp", "Alice", "default", "1h"] }, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));

        // Another process replaces the lease while this command host may still cache the old one.
        var other = await SqliteVegaDatabase.OpenAsync(new(database.DatabasePath));
        var alice = (await other.Accounts.FindByNameAsync("Alice"))!;
        var now = DateTimeOffset.UtcNow;
        var replacement = await other.RoleLeases.GrantAsync(alice.Id, "moderator", now, now.AddHours(1), "Server");
        Assert.That(replacement.Succeeded, Is.True);
        var denied = await command.ExecuteAsync(invocation with { Arguments = ["temp", "Alice", "default", "1h"] }, default);
        Assert.That(denied.Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await other.RoleLeases.RevokeAsync(replacement.After!.Id, replacement.After.Revision, "Server")).Succeeded, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GroupAssignmentsDoNotRequireTheOperatorsOwnPermissions(bool configured)
    {
        var db = await SqliteVegaDatabase.OpenAsync(new(Path.Combine(directory, "vega.db")));
        var group = (await db.Authorization.CreateGroupAsync("staff", "default", "Server")).After!;
        const string marker = "server.staff.moderator";
        Assert.That((await db.Authorization.SetPermissionAsync(group.Name, marker, PermissionEffect.Grant,
            group.Revision, "Server")).Succeeded, Is.True);
        await db.Accounts.CreateAsync("Alice", "original password", "default", "Server");

        var player = new DelegatingPrincipal(marker);
        var rules = configured ? new Dictionary<string, HashSet<string>> { ["moderator"] = ["default", "staff"] } : null;
        var account = new AccountCommand(db.Accounts, db.Authorization, db.RoleLeases,
            groupAssignments: rules, playerAuthorization: player);
        var dispatcher = new CommandDispatcher([account, new UserCommand(account)]);
        var assign = new CommandInvocation("user", ["group", "Alice", "staff"], player, NullOutput.Instance);
        Assert.That((await dispatcher.DispatchAsync(assign)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await db.Accounts.FindByNameAsync("Alice"))!.GroupName, Is.EqualTo("staff"));

        var remove = assign with { Arguments = ["group", "Alice", "default"] };
        if (rules is not null)
        {
            rules["moderator"].Remove("staff");
            Assert.That((await dispatcher.DispatchAsync(remove)).ErrorCode, Is.EqualTo("command.account.delegation-denied"));
            rules["moderator"].Add("staff");
        }

        Assert.That((await dispatcher.DispatchAsync(remove)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var temp = assign with { Name = "account", Arguments = ["temp", "Alice", "staff", "1h"] };
        Assert.That((await dispatcher.DispatchAsync(temp)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(temp with { Arguments = ["temp-clear", "Alice"] })).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
    }

    private sealed class DelegatingPrincipal(string? excluded = null) : IPlayerCommandPrincipal, IPlayerAuthorizationService
    {
        public Vega.Contracts.Players.PlayerSessionId? SessionId { get; } = Vega.Contracts.Players.PlayerSessionId.New();
        public string? GetAssignedGroupName(Vega.Contracts.Players.PlayerId player, Vega.Contracts.Players.PlayerSessionId session) =>
            session == SessionId ? "moderator" : null;
        public bool HasPermission(Vega.Contracts.Players.PlayerId player, string permission) => HasPermission(permission);
        public string Name => "Op";
        public bool IsServer => false;
        public bool HasPermission(string permission) => permission != excluded;
        public string CultureSubjectId => "Op";
        public Vega.Contracts.Players.PlayerId PlayerId => new(0);
        public string PlayerName => "Op";
        public string? AccountName => "Op";
    }

    private static ValueTask<CommandExecutionResult> ExecuteAsync(
        AccountCommand command,
        params string[] arguments) => command.ExecuteAsync(
        new CommandInvocation("account", arguments, ServerPrincipal.Instance, NullOutput.Instance),
        CancellationToken.None);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ServerPrincipal : ICommandPrincipal
    {
        public static ServerPrincipal Instance { get; } = new();
        public string Name => "Server";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed class InspectorPrincipal : ICommandPrincipal
    {
        public string Name => "Inspector";
        public bool IsServer => false;
        public bool HasPermission(string permission) => permission == "vega.accounts.inspect";
    }

    private sealed class NullOutput : ICommandOutput
    {
        public static NullOutput Instance { get; } = new();
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
