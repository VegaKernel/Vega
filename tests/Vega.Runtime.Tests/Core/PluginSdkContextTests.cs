using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Items;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Modules;
using Vega.Core.Commands;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PluginSdkContextTests
{

    [Test]
    public async Task GroupPagesRecoveryAndPersonalLocksAreScopedToTrustedPrimaryProvider()
    {
        var tmp = Directory.CreateTempSubdirectory("vega-owner-");
        try
        {
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(Path.Combine(tmp.FullName, "db.sqlite")));
            await db.Accounts.CreateAsync("Beta", "original password", "default", "Server");
            await db.Accounts.CreateAsync("Alpha", "original password", "default", "Server");
            await db.Accounts.CreateAsync("Owner", "original password", "superadmin", "Server");
            var bans = new Vega.Core.Bans.GlobalBanService(db.GlobalBans);
            var host = new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger())
            {
                World = new(WorldId.Primary),
                Identity = new(Accounts: db.Accounts, Groups: db.Authorization, RoleLeases: db.RoleLeases) { RecoveryBans = bans }
            };
            var plugin = new PluginActivation("Security", tmp.FullName);
            await using var untrusted = new HotModuleRegistrationScope(host, plugin);
            var user = (await untrusted.Identity.FindAccountAsync("Beta"))!;
            Assert.Throws<NotSupportedException>(() => { _ = untrusted.Identity.ToggleSelfBanAsync(user); });
            Assert.Throws<NotSupportedException>(() => { _ = untrusted.Identity.ResetPasswordAsync(user, "new password"); });
            plugin = plugin with { AllowAccountRecovery = true };
            await using var isolated = new HotModuleRegistrationScope(host with { World = new(new WorldId("arena")) }, plugin);
            Assert.That(isolated.Identity.AccountRecoveryAvailable, Is.False);
            await using var trusted = new HotModuleRegistrationScope(host, plugin);
            var identity = trusted.Identity;
            var page = await identity.ReadGroupMembersAsync("DEFAULT", 2, 1);
            Assert.That(page.Total, Is.EqualTo(2));
            Assert.That(page.Names.Single(), Is.EqualTo("beta").IgnoreCase);
            Assert.That((await identity.ReadGroupMembersAsync("default", int.MaxValue)).Names, Is.Empty);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await identity.ReadGroupMembersAsync("default", 1, 101));
            Assert.That((await identity.ResetPasswordAsync(user, "new strong password")).Succeeded, Is.True);
            Assert.That((await identity.ResetPasswordAsync(user, "stale password")).Succeeded, Is.False);
            Assert.That(await db.Accounts.VerifyPasswordAsync("Beta", "new strong password"), Is.True);
            Assert.That((await identity.ToggleSelfBanAsync(user)).Succeeded, Is.False);
            user = (await identity.FindAccountAsync("Beta"))!;
            var now = DateTimeOffset.UtcNow;
            var adminBan = new Vega.Contracts.Cluster.Events.GlobalBanCreated(
                Vega.Contracts.Cluster.Events.GlobalBanId.New(), new(Vega.Contracts.Cluster.Events.GlobalBanSubjectKind.Account, user.Name),
                "admin ban", "operator", now, null, 1);
            Assert.That(await bans.CreateAsync(adminBan), Is.True);
            Assert.That((await identity.ToggleSelfBanAsync(user)).Code, Is.EqualTo("account.locked"));
            Assert.That((await identity.ToggleSelfBanAsync(user)).Code, Is.EqualTo("account.unlocked"));
            Assert.That(bans.SnapshotActive(DateTimeOffset.UtcNow).Single().Id, Is.EqualTo(adminBan.BanId));
            trusted.Commands.Register("ownerprobe", "owner.test", ctx => ctx.Reply("ok"));
            Assert.That(trusted.Commands.Snapshot().Single().PluginName, Is.EqualTo("Security"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            tmp.Delete(true);
        }
    }

    [Test]
    public async Task ImportedPermissionNamesNeverGrantServerManagementOrOverrideADenial()
    {
        var tmp = Directory.CreateTempSubdirectory("vega-roles-");
        try
        {
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(Path.Combine(tmp.FullName, "db.sqlite")));
            var groups = db.Authorization;
            var old = new Dictionary<string, PermissionEffect?>();
            foreach (var key in new[] { "vega.admin.viewlogs", "vega.godmode.other", "vega.respawn", "vega.annoy",
                "vega.cfg.reload", "vega.world.save", "vega.npc.spawnmob", "vega.buff.others", "vega.clear" })
                old[key] = PermissionEffect.Grant;
            old["vega.players.rocket"] = PermissionEffect.Deny;
            old["vega.world.*"] = PermissionEffect.Deny;
            Assert.That((await groups.CreateGroupWithPermissionsAsync("staff41", old, "Server")).Succeeded, Is.True);
            Assert.That((await groups.CreateGroupAsync("junior41", "staff41", "Server")).Succeeded, Is.True);
            foreach (var key in new[] { "vega.operations.logs", "vega.players.godmode.others", "vega.players.respawn",
                "vega.players.firework", "vega.players.buff.others", "vega.world.save" })
                Assert.That(groups.HasPermission("junior41", key), Is.True, key);
            foreach (var key in new[] { "vega.players.rocket", "vega.players.respawn.others", "vega.world.spawnmob",
                "vega.world.clear", "vega.world.clear.all", "vega.cfg.maintenance", "vega.cfg.maintenance.nosave", "vega.config.manage" })
                Assert.That(groups.HasPermission("junior41", key), Is.False, key);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            tmp.Delete(true);
        }
    }

    [Test]
    public async Task BuiltInInspectorSeparatesGrantDenialAndInheritanceWithoutChangingTheRules()
    {
        var tmp = Directory.CreateTempSubdirectory("vega-inspector-");
        try
        {
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(Path.Combine(tmp.FullName, "db.sqlite")));
            var groups = db.Authorization;
            await groups.CreateGroupWithPermissionsAsync("aa", new Dictionary<string, PermissionEffect?> { ["*"] = PermissionEffect.Grant, ["tool.edit"] = PermissionEffect.Deny,
                ["vega.heal"] = PermissionEffect.Deny }, "Server");
            Assert.That(groups.HasPermission("aa", "vega.players.heal"), Is.False);
            await groups.CreateGroupAsync("ab", "aa", "Server");
            await groups.CreateGroupAsync("ac", null, "Server");
            await db.Accounts.CreateAsync("Alice", "new strong password", "ab", "Server");
            var before = groups.SnapshotGroups().Select(g => (g.Name, g.Revision)).ToArray();
            var commands = new CommandDispatcher([]);
            using var registration = commands.RegisterBatch(Vega.Core.Commands.Administration.PermissionInspector.Commands(groups, db.Accounts, commands));
            var host = new ServerPluginHostServices(commands, new RecordingLogger()) { World = new(WorldId.Primary) };
            await using var plugin = new HotModuleRegistrationScope(host, new("Tools", tmp.FullName));
            plugin.Commands.Register("edit", "tool.edit", cmd => cmd.Reply("ok"));
            async Task<IReadOnlyList<MessageDescriptor>> Run(string name, params string[] args) =>
                (await commands.DispatchAsync(new(name, args, Principal.Instance, Output.Instance))).Messages!;
            var explain = await Run("perm", "tool.edit");
            Assert.That(explain.Any(m => m.Key == "inspector.command" && m.Arguments.Contains("Tools")), Is.True);
            Assert.That(explain.Count(m => m.Key == "inspector.denied" && m.Arguments[0] is "aa" or "ab"), Is.EqualTo(2));
            var issues = await Run("checkperms");
            Assert.That(issues.Any(m => m.Key == "inspector.full" && m.Arguments.Contains("ab")), Is.True);
            Assert.That(issues.Any(m => m.Key == "inspector.empty" && m.Arguments.Contains("ac")), Is.True);
            Assert.That((await Run("gu", "ab")).Single().Arguments.Last(), Is.EqualTo("alice").IgnoreCase);
            Assert.That((await Run("groupusers", "ab", "999")).Single().Arguments[1], Is.EqualTo(1));
            Assert.That((await Run("grouphierarchy")).Any(m => m.Key == "inspector.node" && m.Arguments.Contains("  ab")), Is.True);
            Assert.That((await Run("checkperms", "0")).Single().Key, Is.EqualTo("inspector.usage"));
            Assert.That(groups.SnapshotGroups().Select(g => (g.Name, g.Revision)), Is.EqualTo(before));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            tmp.Delete(true);
        }
    }

    private sealed record BridgeRequest(int AccountId, string Name, string GroupName, string Command);

    [Test]
    public async Task AccountBridgeChecksCallerWorldCanonicalCommandAndCurrentGroup()
    {
        var tmp = Directory.CreateTempSubdirectory("vega-commands-");
        try
        {
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(Path.Combine(tmp.FullName, "db.sqlite")));
            using var refresh = db.StartAuthorizationRefresh();
            await db.Accounts.CreateAsync("Test", "test strong password", "default", "Server");
            var user = (await db.Accounts.FindByNameAsync("test"))!;
            var registry = new PluginServiceRegistry();
            var host = new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger())
            {
                Localization = new Vega.Core.Localization.LocalizationService("en-US"),
                World = new(WorldId.Primary), Identity = new(Accounts: db.Accounts, Groups: db.Authorization)
            };
            var options = ServerPluginHotReloadOptions.Normalize(new(true, 500, 2000)
            {
                AccountCommands = new() { ["Bridge"] = ["players", "staff", "console", "ingame", "*"] }
            });
            AccountCommandService.Register(registry, host, options.AccountCommands, default);
            await using var bridge = new HotModuleRegistrationScope(host, new("Bridge", tmp.FullName), registry);
            int calls = 0;
            foreach (var command in new CommandDescriptor[]
            {
                new("players", ["online"], ["vega.canchat"]),
                new("staff", [], ["vega.admin.kick"]),
                new("console", [], []) { AllowPlayer = false },
                new("ingame", [], [], AllowServer: false),
                new("notgranted", [], [])
            })
            {
                bridge.Commands.Register(command, (ctx, _) =>
                {
                    calls++;
                    Assert.That(ctx.Player, Is.Null);
                    Assert.That(ctx.IsServer, Is.False);
                    Assert.That(ctx.HasPermission("vega.canchat"), Is.True);
                    Assert.That(ctx.HasPermission("vega.admin.kick"), Is.False);
                    Assert.That(ctx.Principal.Name, Is.EqualTo(user.Name));
                    return ValueTask.FromResult(CommandExecutionResult.WithMessages(
                        MessageDescriptor.Info("test.response").WithDefaultText("approved")));
                });
            }
            var request = new BridgeRequest(user.Id.Value, user.Name, user.GroupName, "online");
            var service = bridge.Services.Bind<BridgeRequest, string>(AccountCommandService.Address);
            var reply = await service.CallAsync(request, default);
            Assert.That(reply.Status, Is.EqualTo(PluginServiceStatus.Success));
            Assert.That(reply.Value, Is.EqualTo("approved"));
            foreach (var denied in new[]{ "staff", "console", "ingame", "notgranted", "online\noff" })
                Assert.That((await service.CallAsync(request with { Command = denied }, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            Assert.That((await service.CallAsync(request with { GroupName = "superadmin" }, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            foreach (var (name, world) in new[] { ("Other", "primary"), ("Bridge", "other") })
            {
                await using var other = new HotModuleRegistrationScope(host with { World = new(new WorldId(world)) }, new(name, tmp.FullName), registry);
                var untrusted = other.Services.Bind<BridgeRequest, string>(AccountCommandService.Address);
                Assert.That((await untrusted.CallAsync(request, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            }
            await db.Accounts.SetGroupAsync(user.Name, "guest", user.Revision, "Server");
            Assert.That((await service.CallAsync(request, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            Assert.That(calls, Is.EqualTo(1));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            tmp.Delete(true);
        }
    }

    [Test]
    public async Task CommandPermissionsFollowTheCallerAndDoNotCacheGrants()
    {
        var session = PlayerSessionId.New();
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, default, false, 0)
            { SessionId = session, WorldId = WorldId.Primary };
        var caller = new ActivityPrincipal(player.Id, session);
        var dispatcher = new CommandDispatcher([]);
        await using var scope = new HotModuleRegistrationScope(new(dispatcher, new RecordingLogger())
        {
            Players = new(Directory: new RecordingPlayers { Current = player }),
            World = new(WorldId.Primary)
        }, new("Permissions", Path.GetTempPath()));
        scope.Commands.Register("test", "", cmd =>
        {
            Assert.That(cmd.HasPermission(" "), Is.False);
            Assert.That(cmd.HasPermission("test.edit"), Is.True);
            if (cmd.IsServer)
                Assert.That(cmd.Player, Is.Null);
            else
            {
                Assert.That(cmd.Player?.SessionId, Is.EqualTo(session));
                caller.Denied = "test.edit";
                Assert.That(cmd.HasPermission("test.edit"), Is.False);
            }
            return CommandExecutionResult.Success;
        });
        foreach (var principal in new ICommandPrincipal[] { caller, Principal.Instance })
            Assert.That((await dispatcher.DispatchAsync(new("test", [], principal, Output.Instance))).Status,
                Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(caller.Denied, Is.EqualTo("test.edit"));
    }

    [Test]
    public async Task BridgeUsesSignedAccountIdsAndEnforcesUserGroupRules()
    {
        var tmp = Directory.CreateTempSubdirectory("vega-bridge-group-");
        try
        {
            var path = Path.Combine(tmp.FullName, "bridge.sqlite");
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(path));
            var created = await db.Authorization.CreateGroupWithPermissionsAsync("operator", new Dictionary<string, PermissionEffect?>
            {
                ["vega.superadmin.user"] = PermissionEffect.Grant,
                ["vega.superadmin.user.group"] = PermissionEffect.Grant
            }, "Server");
            Assert.That(created.Succeeded, Is.True);
            Assert.That(db.Authorization.HasPermission("operator", "*"), Is.False);
            await db.Accounts.CreateAsync("Manager", "test strong password", "operator", "Server");
            await db.Accounts.CreateAsync("Target", "test strong password", "default", "Server");
            using (var sql = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + path))
            {
                await sql.OpenAsync();
                using var update = sql.CreateCommand();
                update.CommandText = "UPDATE vega_accounts SET id=-19 WHERE name='manager'";
                Assert.That(await update.ExecuteNonQueryAsync(), Is.EqualTo(1));
            }
            db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(new(path));
            using var refresh = db.StartAuthorizationRefresh();
            var manager = (await db.Accounts.FindByIdAsync(new(-19)))!;
            var target = (await db.Accounts.FindByNameAsync("Target"))!;
            var rules = new Dictionary<string, HashSet<string>> { ["operator"] = ["default"] };
            var users = new Vega.Modules.Administration.UserCommand(new(db.Accounts, db.Authorization, db.RoleLeases, groupAssignments: rules));
            var host = new ServerPluginHostServices(new CommandDispatcher([users]), new RecordingLogger())
            {
                Localization = new Vega.Core.Localization.LocalizationService("en-US"),
                World = new(WorldId.Primary), Identity = new(Accounts: db.Accounts, Groups: db.Authorization)
            };
            var registry = new PluginServiceRegistry();
            var options = ServerPluginHotReloadOptions.Normalize(new(true, 500, 2000)
            {
                AccountCommands = new() { ["Bridge"] = ["*"] }
            });
            AccountCommandService.Register(registry, host, options.AccountCommands, default);
            await using var bridge = new HotModuleRegistrationScope(host, new("Bridge", tmp.FullName), registry);
            var service = bridge.Services.Bind<BridgeRequest, string>(AccountCommandService.Address);
            var request = new BridgeRequest(-19, manager.Name, "operator", "user group Target superadmin");
            var ordinary = request with { AccountId = target.Id.Value, Name = target.Name, GroupName = "default" };
            Assert.That((await service.CallAsync(ordinary, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            Assert.That((await service.CallAsync(request with { AccountId = 0 }, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            await service.CallAsync(request, default);
            Assert.That((await db.Accounts.FindByNameAsync("Target"))!.GroupName, Is.EqualTo("default"));
            rules["operator"].Add("superadmin");
            var result = await service.CallAsync(request, default);
            Assert.That(result.Status, Is.EqualTo(PluginServiceStatus.Success), result.Value);
            Assert.That((await db.Accounts.FindByNameAsync("Target"))!.GroupName, Is.EqualTo("superadmin"), result.Value);
            await db.Accounts.SetGroupAsync(manager.Name, "default", manager.Revision, "Server");
            Assert.That((await service.CallAsync(request, default)).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            tmp.Delete(true);
        }
    }

    [Test]
    public async Task ScopedOperationsShareProcessBudgetAndReleaseAfterCompletion()
    {
        var limit = new PluginTaskLimit(2);
        var logger = new RecordingLogger();
        using var first = new PluginActivationWork(new object(), new PluginExecutionGuard(logger, "First"), limit);
        using var second = new PluginActivationWork(new object(), new PluginExecutionGuard(logger, "Second"), limit);
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = first.RunTrackedOperationAsync(_ => new ValueTask<int>(gate.Task), default, false, false);
        var b = second.RunTrackedOperationAsync(_ => new ValueTask<int>(gate.Task), default, false, false);
        Assert.Throws<PluginScopeBusyException>(() => first.RunTrackedOperationAsync(_ => ValueTask.FromResult(1), default, false, false));
        gate.SetResult(1);
        Assert.That(await a, Is.EqualTo(1));
        Assert.That(await b, Is.EqualTo(1));
        Assert.That(await second.RunTrackedOperationAsync(_ => ValueTask.FromResult(2), default, false, false), Is.EqualTo(2));
    }

    [Test]
    public async Task AsyncConfigPreservesAtomicValidationAndCancellation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "vega-config-async-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger()), new("AsyncConfig", directory));
            var config = scope.Configuration.Use("settings.json", () => 1, value => value > 0 ? null : "positive required");
            await config.SaveAsync(2);
            Assert.That(await config.ReloadAsync(), Is.EqualTo(2));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await config.SaveAsync(-1));
            Assert.That(config.Current, Is.EqualTo(2));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await config.SaveAsync(3, cancelled.Token));
            Assert.That(await config.ReloadAsync(), Is.EqualTo(2));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    public async Task AsyncNotificationAndBackgroundWorkUseLifetimeWithoutDispatcher()
    {
        var player = new PlayerSnapshot(new(1), "Player", false, 100, 100, 20, 20, default, false, 0)
            { WorldId = WorldId.Primary, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var dispatcher = new QueuedDispatcher();
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { Players = new(Directory: players, Lifecycle: players, GameThread: dispatcher) }, new("AsyncEvents", Path.GetTempPath()));
        Assert.Throws<ArgumentException>(() => scope.Players.OnEnteredWorld(async _ => await Task.Yield()));
        Assert.Throws<ArgumentException>(() => scope.Tasks.Post(async () => await Task.Yield()));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Players.OnEnteredWorldAsync(async (observed, token) =>
        {
            Assert.That(observed.SessionId, Is.EqualTo(player.SessionId));
            entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { ended.SetResult(); }
        });
        players.RaiseEntered();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(await scope.Tasks.RunIoAsync(_ => ValueTask.CompletedTask), Is.EqualTo(PluginTaskOutcome.Completed));
        Assert.That(dispatcher.Count, Is.Zero);
        await scope.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(ended.Task.IsCompletedSuccessfully, Is.True);
        Assert.That(players.EnteredSubscribers, Is.Zero);
    }

    [Test]
    public async Task CommandReceivesActivationCancellationOnRetirement()
    {
        var registry = new RecordingCommandRegistry();
        await using var scope = new HotModuleRegistrationScope(new(registry, new RecordingLogger()), new("CommandLifetime", Path.GetTempPath()));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Commands.Register("wait", "", async (cmd, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return cmd.Success("done");
        });
        var invocation = new CommandInvocation("wait", [], new Principal(), new Output());
        var command = registry.Handler!.ExecuteAsync(invocation, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await scope.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That((await command).Status, Is.Not.EqualTo(CommandExecutionStatus.Success));
        Assert.That(scope.Faults.Count, Is.Zero);
    }

    [Test]
    public async Task ReadyAndPeriodicWorkWaitForRuntimeAndNeverOverlap()
    {
        var lifecycle = new Vega.Operations.RuntimeLifecycleTracker(System.Diagnostics.Stopwatch.GetTimestamp());
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { Lifecycle = lifecycle, Players = new(GameThread: new ImmediateDispatcher()) }, new("Plugin.Ready", Path.GetTempPath()));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0, running = 0, overlaps = 0, calls = 0;
        scope.Tasks.WhenReady("initial", _ => { Interlocked.Increment(ref count); ready.TrySetResult(); return ValueTask.CompletedTask; });
        scope.Tasks.EveryAsync("periodic", TimeSpan.FromMilliseconds(5), async token =>
        {
            if (Interlocked.Increment(ref running) != 1) Interlocked.Increment(ref overlaps);
            try { await Task.Delay(15, token); if (Interlocked.Increment(ref calls) >= 2) repeated.TrySetResult(); }
            finally { Interlocked.Decrement(ref running); }
        }, runImmediately: true);
        await Task.Delay(30);
        Assert.That(count, Is.Zero);
        Assert.That(calls, Is.Zero);
        for (int stage = 1; stage <= (int)Vega.Contracts.Runtime.RuntimeLifecycleStage.NetworkReady; stage++)
            lifecycle.Advance((Vega.Contracts.Runtime.RuntimeLifecycleStage)stage);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await repeated.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(count, Is.EqualTo(1));
        Assert.That(overlaps, Is.Zero);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Tasks.WhenReady("hot-reload", _ => { late.TrySetResult(); return ValueTask.CompletedTask; });
        await late.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await scope.DisposeAsync();
        Assert.That(running, Is.Zero);
    }

    [Test]
    public async Task TileSelectionConsumesOneExactSingleCellAndCancelsOnRetirement()
    {
        var world = WorldId.Primary;
        var player = new PlayerSnapshot(new(1), "Editor", false, 100, 100, 20, 20, default, false, 0)
        { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var events = new Vega.Core.Events.WorldGameplayEventHub();
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        {
            Players = new(Directory: players, Operations: players, Lifecycle: players, GameThread: new ImmediateDispatcher()),
            World = new(Id: world, Events: events)
        }, new("Plugin.Selection", Path.GetTempPath()));
        Assert.That(scope.Players.TryGet(player.Id, out var selectionPlayer), Is.True);
        var selected = new List<WorldTilePosition>();
        var intent = new PlayerTileInteractionEvent(world, player.Id, player.SessionId!.Value, TileInteractionKind.Tile, TileInteractionAccess.Build,
            new(10, 20), new(10, 20), TileEditOperation.BreakTile);
        Assert.That(scope.World.Tiles.Events.SelectNextTile(selectionPlayer!, selected.Add), Is.True);
        Assert.That(events.Allows(intent with { End = new(11, 20) }), Is.True);
        Assert.That(events.Allows(intent with { SessionId = PlayerSessionId.New() }), Is.True);
        Assert.That(events.Allows(intent), Is.False);
        Assert.That(selected, Is.EqualTo(new[] { intent.Start }));
        Assert.That(players.TileRefreshes, Is.EqualTo(new[] { (player, 10, 20) }));
        Assert.That(events.Allows(intent), Is.True);
        Assert.That(scope.World.Tiles.Events.SelectNextTile(selectionPlayer!, selected.Add), Is.True);
        Assert.That(scope.World.Tiles.Events.CancelTileSelection(selectionPlayer!), Is.True);
        Assert.That(events.Allows(intent), Is.True);
        Assert.That(scope.World.Tiles.Events.SelectNextTile(selectionPlayer!, selected.Add), Is.True);
        await scope.DisposeAsync();
        Assert.That(events.Allows(intent), Is.True);
        Assert.That(selected, Has.Count.EqualTo(1));
    }

    private sealed class SecondGreeting : VegaPlugin
    {
        public override VegaModuleDescriptor Descriptor { get; } = new("SecondGreeting", "1", []);
        protected override void Configure() =>
            Commands.Register("othergreet", "fixture.greet", cmd => cmd.Reply(GetString("Hello, {0}!", cmd.Principal.Name)));
    }

    [Test]
    public async Task EmbeddedGreetingsResolveInTheSendingPluginForEachCultureAndRetireOnUnload()
    {
        var commands = new CommandDispatcher([]);
        var language = new Vega.Core.Localization.LocalizationService("ru-RU");
        var greeting = new Vega.LocalizedGreeting.GreetingPlugin();
        var other = new SecondGreeting();
        var host = new ServerPluginHostServices(commands, new RecordingLogger()) { Localization = language };
        await using var first = new HotModuleRegistrationScope(host, new(greeting.Descriptor.Name, Path.GetTempPath()));
        await using var second = new HotModuleRegistrationScope(host, new(other.Descriptor.Name, Path.GetTempPath()));
        Assert.That(second.ActivationId, Is.Not.EqualTo(first.ActivationId));
        await first.StartModule(greeting);
        await second.StartModule(other);
        async Task<MessageDescriptor> Reply(string command) =>
            (await commands.DispatchAsync(new(command, [], Principal.Instance, Output.Instance))).Messages!.Single();
        var reply = await Reply("greet");
        Assert.That(reply.Key, Is.EqualTo("Hello, {0}!"));
        Assert.That(language.Format(reply, new("ru-RU")), Is.EqualTo("Привет, server!"));
        Assert.That(language.Format(reply, new("de-DE")), Is.EqualTo("Hallo, server!"));
        Assert.That(language.Format(reply, new("es-ES")), Is.EqualTo("¡Hola, server!"));
        Assert.That(language.Format(reply, new("fr-FR")), Is.EqualTo("Bonjour, server !"));
        Assert.That(language.Format(reply, new("en-US")), Is.EqualTo("Hello, server!"));
        var otherReply = await Reply("othergreet");
        Assert.That(language.Format(otherReply, new("ru-RU")), Is.EqualTo("Другой модуль: server"));
        Assert.That(language.Format(second.Localization.GetString("Pending"), new("ru-RU")), Is.EqualTo("Pending"));
        await first.DisposeAsync();
        Assert.That(language.AvailableCultures.Select(c => c.Name), Does.Not.Contain("de-DE"));
        Assert.That(language.Format(otherReply, new("ru-RU")), Is.EqualTo("Другой модуль: server"));
    }

    [Test]
    public async Task TranslatorPublishesToAcceptedSessionsAndUsesOwnedLanguageCatalogs()
    {
        var world = WorldId.Primary;
        var sender = new PlayerSnapshot(new(1), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = sender };
        var pipeline = new Vega.Core.Messaging.ChatPipeline();
        var language = new Vega.Core.Localization.LocalizationService("en-US");
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Messenger: players, GameThread: new ImmediateDispatcher()),
                World = new(Id: world, Chat: pipeline),
                Localization = language
            },
            new("Translator", Path.GetTempPath()));
        await using (scope)
        {
            scope.Localization.Register("fr-FR", new Dictionary<string, string> { ["ready"] = "Bonjour {0}" });
            Assert.That(language.TrySetSession("player:1", "fr", out _), Is.True);
            Assert.That(scope.Localization.Format(sender, MessageDescriptor.Info("ready", sender.Name)), Is.EqualTo("Bonjour Alice"));
            var observations = new List<PublicChatAcceptedObservation>();
            scope.Activity.OnPublicChatAccepted(observations.Add);
            Assert.That((await scope.Activity.PublishPublicChatAsync(sender, "Hello")).IsSuccess, Is.True);
            Assert.That(observations.Single().Recipients, Is.EqualTo(new[] { new ChatRecipientSession(sender.Id, sender.SessionId.Value) }));
            Assert.That(players.ExactMessages, Is.EqualTo(new[] { sender }));
            pipeline.BeforePublicChat += _ => ChatTextPolicyDecision.Reject();
            Assert.That((await scope.Activity.PublishPublicChatAsync(sender, "Another")).IsSuccess, Is.False);
            players.Current = sender with { SessionId = PlayerSessionId.New() };
            Assert.That((await scope.Activity.PublishPublicChatAsync(sender, "Late")).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That(scope.Localization.Format(sender, MessageDescriptor.Info("ready")), Is.Null);
            Assert.That(observations.Count, Is.EqualTo(1));
        }
        Assert.That(language.AvailableCultures.Any(c => c.Name == "fr-FR"), Is.False);
    }

    [Test]
    public async Task OperatorWindowBelongsToOnePluginActivation()
    {
        var registry = new PluginWindowRegistry();
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger()) { Extensions = new(Windows: registry) },
            new("Arena", Path.GetTempPath()));
        var buttons = new[] { new OperatorPageCommand("Status", "arena status") };
        var window = scope.Windows.Register("round", "Round", buttons);
        window.SetText("Round 2");
        var page = registry.Pages.Single();
        Assert.That(page.Title, Is.EqualTo("Arena / Round"));
        Assert.That(page.ReadText(), Is.EqualTo("Round 2"));
        buttons[0] = new("Other", "other");
        Assert.That(page.Commands[0].Command, Is.EqualTo("arena status"));
        Assert.Throws<InvalidOperationException>(() => scope.Windows.Register("ROUND", "Duplicate"));
        await scope.DisposeAsync();
        Assert.That(registry.Pages, Is.Empty);
    }

    [Test]
    public async Task ConciseCommandsUseExistingGuardAuthorizationWorldAndRetirement()
    {
        var world = new WorldId("convenience");
        var player = new PlayerSnapshot(new(2), "alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { SessionId = PlayerSessionId.New(), WorldId = world };
        var directory = new RecordingPlayers { Current = player };
        var commands = new CommandDispatcher([]);
        var scope = new HotModuleRegistrationScope(
            new(commands, new RecordingLogger())
            {
                Players = new(Directory: directory),
                World = new(Id: world)
            },
            new("Plugin.Convenience", Path.GetTempPath()));
        scope.Commands.Register("hello", "fixture.hello", invocation => invocation.Player is { } current
            ? invocation.Success($"Hello, {current.Name}!") : invocation.Error("Player is no longer connected.", "fixture.stale"), aliases: ["hi"], allowServer: false);
        var invocation = new CommandInvocation("hi", [], new ActivityPrincipal(player.Id, player.SessionId!.Value), Output.Instance) { WorldId = world };
        var result = await commands.DispatchAsync(invocation);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(result.Messages!.Single().Arguments, Does.Contain("Hello, alice!"));
        directory.Current = player with { SessionId = PlayerSessionId.New() };
        Assert.That((await commands.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("fixture.stale"));
        await scope.DisposeAsync();
        Assert.That((await commands.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("command.not_found"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RetiredActivationCannotPublishCommandsOrPlayerSubscriptions(bool disposed)
    {
        var registry = new RecordingCommandRegistry();
        var players = new RecordingPlayers();
        await using var scope = new HotModuleRegistrationScope(
            new(registry, new RecordingLogger()) { Players = new(Lifecycle: players) },
            new("Plugin.Retiring", Path.GetTempPath()));
        if (disposed) await scope.DisposeAsync();
        else await scope.DrainForRetirementAsync(CancellationToken.None);

        Assert.Catch<InvalidOperationException>(() => scope.Commands.Register(new ProbeCommand()));
        Assert.Catch<InvalidOperationException>(() => scope.RegisterCommand(new ProbeCommand()));
        Assert.Catch<InvalidOperationException>(() => scope.Players.OnJoined(_ => { }));
        Assert.Catch<InvalidOperationException>(() => scope.Players.OnLeft(_ => { }));
        Assert.Catch<InvalidOperationException>(() => scope.Players.OnEnteredWorld(_ => { }));
        Assert.Catch<InvalidOperationException>(() => scope.Players.OnClosing(_ => { }));
        Assert.That(registry.Active, Is.Zero);
        Assert.That(players.OpenedSubscribers + players.ClosedSubscribers + players.EnteredSubscribers + players.ClosingSubscribers, Is.Zero);
    }

    [Test]
    public async Task ReadOnlyWarpCapabilityCancelsPendingReadsDuringRetirementAndRejectsForeignCatalog()
    {
        var world = new WorldId("warp-test");
        var reader = new WarpReadFixture();
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger()) { World = new(Id: world, Warps: reader) },
            new("Plugin.Warps", Path.GetTempPath()));
        var catalog = new WorldWarpCatalogSnapshot(world, Guid.NewGuid(), [new("Home", new(10, 20))]);
        Assert.That(scope.Warps.IsAvailable, Is.True);
        reader.Immediate = catalog with { WorldId = new("foreign") };
        Assert.That(await scope.Warps.SnapshotAsync(), Is.Null);
        reader.Immediate = catalog;
        Assert.That((await scope.Warps.SnapshotAsync())!.Warps, Is.EqualTo(catalog.Warps));
        Assert.That(reader.RequestedWorld, Is.EqualTo(world));
        reader.Immediate = null;
        try
        {
            Task<WorldWarpCatalogSnapshot?> pending = scope.Warps.SnapshotAsync().AsTask();
            Task retirement = scope.DrainForRetirementAsync(CancellationToken.None);
            Assert.That(reader.Cancellation.IsCancellationRequested, Is.True);
            Assert.That(retirement.IsCompleted, Is.False);
            reader.Complete(catalog);
            await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
            await retirement;
        }
        finally { reader.Complete(catalog); await scope.DisposeAsync(); }
        await Assert.CatchAsync<OperationCanceledException>(async () => await scope.Warps.SnapshotAsync());
    }

    private sealed class WarpReadFixture : IWorldPublicWarpReader
    {
        private readonly TaskCompletionSource<WorldWarpCatalogSnapshot?> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WorldWarpCatalogSnapshot? Immediate { get; set; }
        public WorldId? RequestedWorld { get; private set; }
        public CancellationToken Cancellation { get; private set; }
        public ValueTask<WorldWarpCatalogSnapshot?> ReadAsync(WorldId worldId, CancellationToken cancellationToken = default)
        {
            RequestedWorld = worldId;
            Cancellation = cancellationToken;
            return Immediate is { } value ? ValueTask.FromResult<WorldWarpCatalogSnapshot?>(value) : new(pending.Task);
        }
        public void Complete(WorldWarpCatalogSnapshot? value) => pending.TrySetResult(value);
    }

    [Test]
    public async Task PlayerActionsUseExactSnapshotNativeValidationAndActivationLifetime()
    {
        var world = new WorldId("actions");
        var original = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = original };
        var native = new PlayerActionsFixture(players);
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Operations: native),
                World = new(Id: world)
            },
            new("Plugin.Actions", Path.GetTempPath()));
        IVegaPluginContext context = scope;
        IPluginPlayerActions actions = context.Players.Actions;
        Assert.That(context.Players.TryGet(original.Id, out var handle), Is.True);
        Assert.That(handle!.Snapshot, Is.EqualTo(original));
        try
        {
            Assert.That(actions.VitalsAvailable && actions.ItemDeliveryAvailable, Is.True);
            Assert.That((await handle!.HealAsync(10)).IsSuccess, Is.True);
            Assert.That((await handle!.BuffAsync("1", 10)).IsSuccess, Is.True);
            Assert.That((await handle!.KillAsync()).IsSuccess, Is.True);
            Assert.That((await handle!.SlapAsync(1)).IsSuccess, Is.True);
            Assert.That((await handle!.RespawnAsync()).IsSuccess, Is.True);
            Assert.That((await handle!.GiveAsync("1", 2, 0)).IsSuccess, Is.True);
            Assert.That((await handle!.GiveAsync("1", -1)).ErrorCode, Is.EqualTo("item.invalid_request"));
            Assert.That(native.Delivered, Is.EqualTo(new[] { "heal:10", "buff:1:10", "kill", "slap:1", "respawn", "give:1:2:0" }));
            Assert.That((await handle.SetTeamAsync(2)).IsSuccess, Is.True);
            Assert.That(native.Delivered.Last(), Is.EqualTo("team:2"));
            Assert.That((await handle.TogglePvpAsync()).IsSuccess, Is.True);
            Assert.That(native.Delivered.Last(), Is.EqualTo("pvp"));
            int accepted = native.Accepted;
            Assert.That((await actions.HealAsync(original with { SessionId = null }, 1)).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await actions.HealAsync(original with { WorldId = new("other") }, 1)).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Assert.That((await actions.HealAsync(original, 1, cancelled.Token)).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
            }
            Assert.That(native.Accepted, Is.EqualTo(accepted));

            native.Defer = true;
            Task<PlayerOperationResult> queued = handle!.GiveAsync("1").AsTask();
            var replacement = original with { SessionId = PlayerSessionId.New() };
            players.Current = replacement;
            native.Flush();
            Assert.That((await queued).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await handle.SetTeamAsync(1)).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await handle.TogglePvpAsync()).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await actions.HealAsync(original, 1)).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));

            Task<PlayerOperationResult> committed = actions.HealAsync(replacement, 15).AsTask();
            native.Flush(); // service already applied this operation, even if its continuation is still pending
            using var caller = new CancellationTokenSource();
            Task<PlayerOperationResult> pending = actions.HealAsync(replacement, 20).AsTask();
            Task<PlayerOperationResult> linkedPending = actions.GiveAsync(replacement, "1", cancellationToken: caller.Token).AsTask();
            Task retirement = scope.DrainForRetirementAsync(CancellationToken.None);
            Assert.That((await actions.GiveAsync(replacement, "1")).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
            Assert.That(retirement.IsCompleted, Is.False);
            native.Flush();
            Assert.That((await pending).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
            Assert.That((await linkedPending).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
            Assert.That((await committed).Status, Is.EqualTo(PlayerOperationStatus.Applied));
            await retirement;
            Assert.That(native.Delivered, Has.Count.EqualTo(9));
        }
        finally { native.Flush(); await scope.DisposeAsync(); }
        Assert.That((await actions.HealAsync(original, 1)).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
    }

    [Test]
    public async Task NamedCustomItemRecipesAreActivationLocalAndReuseSessionBoundDelivery()
    {
        var world = new WorldId("recipes");
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var native = new PlayerActionsFixture(players);
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Operations: native),
                World = new(Id: world)
            },
            new("Plugin.Recipes", Path.GetTempPath()));
        await using var other = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Operations: native),
                World = new(Id: world)
            },
            new("Plugin.OtherRecipes", Path.GetTempPath()));
        IPluginCustomItems recipes = scope.Players.Actions.CustomItems;
        try
        {
            Assert.That(recipes.IsAvailable, Is.True);
            Assert.Throws<ArgumentException>(() => recipes.Register(new("invalid", 0)));
            Assert.Throws<ArgumentException>(() => recipes.Register(new("invalid", 1, -1)));
            Assert.Throws<ArgumentException>(() => recipes.Register(new("invalid", 1, Prefix: 256)));
            recipes.Register(new("Starter Sword", 24, 1, 3));
            Assert.Throws<ArgumentException>(() => recipes.Register(new("starter sword", 5)));
            other.Players.Actions.CustomItems.Register(new("Starter Sword", 5, 2));
            Assert.That(recipes.Snapshot().Single(), Is.EqualTo(new CustomItemRecipe("Starter Sword", 24, 1, 3)));
            Assert.That(other.Players.Actions.CustomItems.Snapshot().Single().ItemType, Is.EqualTo(5));
            Assert.That((await recipes.GiveAsync(player, "missing")).ErrorCode, Is.EqualTo("custom_item.recipe_not_found"));
            Assert.That((await recipes.GiveAsync(player with { WorldId = new("foreign") }, "Starter Sword")).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await recipes.GiveAsync(player, "STARTER SWORD")).IsSuccess, Is.True);
            Assert.That(native.Delivered, Is.EqualTo(new[] { "give:24:1:3" }));

            native.Defer = true;
            Task<PlayerOperationResult> stale = recipes.GiveAsync(player, "Starter Sword").AsTask();
            var replacement = player with { SessionId = PlayerSessionId.New() };
            players.Current = replacement;
            native.Flush();
            Assert.That((await stale).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Task<PlayerOperationResult> pending = recipes.GiveAsync(replacement, "Starter Sword").AsTask();
            Task retiring = scope.DrainForRetirementAsync(CancellationToken.None);
            Assert.That(retiring.IsCompleted, Is.False);
            native.Flush();
            Assert.That((await pending).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
            await retiring;
        }
        finally { native.Flush(); await scope.DisposeAsync(); }
        Assert.That(recipes.IsAvailable, Is.False);
        Assert.That(recipes.Snapshot(), Is.Empty);
        Assert.That((await recipes.GiveAsync(player, "Starter Sword")).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
        Assert.Throws<ObjectDisposedException>(() => recipes.Register(new("retired", 1)));
        Assert.That(other.Players.Actions.CustomItems.Snapshot(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task NativeWorldStatsRecipesHaveExplicitCapabilityAndRetirePendingExactSessionDelivery()
    {
        var world = new WorldId("world-stats");
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var native = new PlayerActionsFixture(players);
        await using var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Operations: native),
                World = new(Id: world)
            },
            new("Plugin.WorldStats", Path.GetTempPath()));
        var recipes = scope.Players.Actions.CustomItems;
        Assert.That(recipes.SupportsWorldItemStats, Is.True);
        Assert.Throws<ArgumentException>(() => recipes.Register(new("bad", 24) { WorldStats = new() { UseTime = 0 } }));
        recipes.Register(new("world-sword", 24) { WorldStats = new() { Damage = 60 } });
        Assert.That((await recipes.GiveAsync(player, "world-sword")).IsSuccess, Is.True);
        Assert.That(native.Delivered.Single(), Is.EqualTo("world:24:1:0:60"));
        native.Defer = true;
        var pending = recipes.GiveAsync(player, "world-sword").AsTask();
        players.Current = player with { SessionId = PlayerSessionId.New() };
        native.Flush();
        Assert.That((await pending).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
        pending = recipes.GiveAsync(players.Current!, "world-sword").AsTask();
        Task retiring = scope.DrainForRetirementAsync(CancellationToken.None);
        native.Flush();
        Assert.That((await pending).Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
        await retiring;
    }

    [Test]
    public async Task PlayerActionCapabilityDoesNotFallBackToNumericSlotOperations()
    {
        var players = new RecordingPlayers();
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { SessionId = PlayerSessionId.New() };
        players.Current = player;
        await using var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Operations: players)
            },
            new("Plugin.NoActions", Path.GetTempPath()));
        var actions = scope.Players.Actions;
        Assert.That(actions.VitalsAvailable || actions.ItemDeliveryAvailable, Is.False);
        Assert.That((await actions.HealAsync(player, 1)).Status, Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
        Assert.That((await actions.GiveAsync(player, "1")).Status, Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
        Assert.That(actions.CustomItems.IsAvailable, Is.False);
        Assert.That((await actions.CustomItems.GiveAsync(player, "anything")).Status, Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
    }

    private sealed class PlayerActionsFixture(RecordingPlayers players) : IPlayerOperations, IPlayerVitalOperations, IPlayerPvpOperations, IPlayerItemDelivery, IPlayerCustomWorldItemDelivery
    {
        public bool Defer { get; set; }
        public int Accepted { get; private set; }
        public List<string> Delivered { get; } = [];
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> pending = new();
        internal int Count => pending.Count;
        public void Flush() { while (pending.TryDequeue(out Action? deliver)) deliver(); }
        private ValueTask<PlayerOperationResult> Deliver(PlayerSnapshot player, string name, CancellationToken token, bool valid = true)
        {
            Accepted++;
            PlayerOperationResult Apply()
            {
                if (token.IsCancellationRequested) return PlayerOperationResult.Cancelled();
                if (players.Current?.SessionId != player.SessionId || players.Current?.WorldId != player.WorldId) return PlayerOperationResult.NotFound();
                if (!valid) return PlayerOperationResult.Failed("item.invalid_request");
                Delivered.Add(name);
                return PlayerOperationResult.Applied();
            }
            if (!Defer) return ValueTask.FromResult(Apply());
            var completion = new TaskCompletionSource<PlayerOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Enqueue(() => completion.TrySetResult(Apply()));
            return new(completion.Task);
        }
        public ValueTask<PlayerOperationResult> HealAsync(PlayerSnapshot p, int amount, CancellationToken t = default) => Deliver(p, $"heal:{amount}", t);
        public ValueTask<PlayerOperationResult> SetTeamAsync(PlayerSnapshot p, int team, CancellationToken t = default) => Deliver(p, $"team:{team}", t);
        public ValueTask<PlayerOperationResult> TogglePvpAsync(PlayerSnapshot p, CancellationToken t = default) => Deliver(p, "pvp", t);
        public ValueTask<PlayerOperationResult> BuffAsync(PlayerSnapshot p, string buff, int seconds, CancellationToken t = default) => Deliver(p, $"buff:{buff}:{seconds}", t);
        public ValueTask<PlayerOperationResult> KillAsync(PlayerSnapshot p, CancellationToken t = default) => Deliver(p, "kill", t);
        public ValueTask<PlayerOperationResult> SlapAsync(PlayerSnapshot p, int damage, CancellationToken t = default) => Deliver(p, $"slap:{damage}", t);
        public ValueTask<PlayerOperationResult> RespawnAsync(PlayerSnapshot p, CancellationToken t = default) => Deliver(p, "respawn", t);
        public ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot p, string item, int stack, int prefix, CancellationToken t = default) => Deliver(p, $"give:{item}:{stack}:{prefix}", t, stack > 0);
        public ValueTask<PlayerOperationResult> GiveWorldItemAsync(PlayerSnapshot p, int item, int stack, int prefix, CustomWorldItemStats stats, CancellationToken t = default) =>
            Deliver(p, $"world:{item}:{stack}:{prefix}:{stats.Damage}", t, stats.IsValid);
        public ValueTask<PlayerOperationResult> KickAsync(PlayerId player, string reason, CancellationToken t = default) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> TeleportAsync(PlayerId player, PlayerPosition destination, CancellationToken t = default) => throw new NotSupportedException();
    }

    [Test]
    public async Task CommandCompletionObserverRetainsOnlyExactInvocationSessionAndGuardedStatus()
    {
        var world = new WorldId("fixture");
        var handler = new DeferredCommand();
        var commands = new CommandDispatcher([handler]);
        var dispatcher = new QueuedDispatcher();
        await using var scope = new HotModuleRegistrationScope(
            new(commands, new RecordingLogger())
            {
                Players = new(GameThread: dispatcher),
                World = new(Id: world)
            },
            new("Plugin.CommandActivity", Path.GetTempPath()));
        Assert.That(scope.Activity.CommandCompletionAvailable, Is.True);
        var observed = new List<CommandCompletedObservation>();
        scope.Activity.OnCommandCompleted(observed.Add);
        var principal = new ActivityPrincipal(new PlayerId(4), PlayerSessionId.New());
        var invocation = new CommandInvocation("deferred", ["private"], principal, Output.Instance) { WorldId = world };
        Task<CommandExecutionResult> execution = commands.DispatchAsync(invocation).AsTask();
        dispatcher.Drain();
        Assert.That(observed, Is.Empty);
        handler.Complete();
        Assert.That((await execution).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        await commands.DispatchAsync(invocation with { WorldId = new("other") });
        dispatcher.Drain();
        Assert.That(observed, Is.EqualTo(new[] { new CommandCompletedObservation(world, "deferred", principal.PlayerId,
            principal.SessionId, false, CommandExecutionStatus.Failed) }));
        await scope.DisposeAsync();
        await commands.DispatchAsync(invocation);
        dispatcher.Drain();
        Assert.That(observed, Has.Count.EqualTo(1));
    }

    private sealed class ActivityPrincipal(PlayerId playerId, PlayerSessionId sessionId) : IPlayerCommandPrincipal
    {
        public bool CanDeferCommands { get; set; }
        public string? Denied { get; set; }
        public PlayerId PlayerId => playerId;
        public PlayerSessionId? SessionId => sessionId;
        public string PlayerName => "fixture";
        public string? AccountName => CanDeferCommands ? "fixture" : null;
        public string Name => PlayerName;
        public string CultureSubjectId => "fixture";
        public bool IsServer => false;
        public bool HasPermission(string permission) => Denied != permission;
    }

    private sealed class DeferredPermissions : Vega.Contracts.Authorization.IPlayerAuthorizationService
    {
        public string Group = "staff";
        public bool Elevated;
        public bool HasPermission(PlayerId id, string permission) => true;
        public string? GetAssignedGroupName(PlayerId id, PlayerSessionId session) => Group;
        public string? GetEffectiveGroupName(PlayerId id) => Elevated ? "superadmin" : Group;
    }

    [Test]
    public async Task DeferredCommandsRecheckActorRegistrationAndPolicies()
    {
        var session = PlayerSessionId.New();
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = WorldId.Primary, SessionId = session };
        var dispatcher = new CommandDispatcher([]);
        var caller = new ActivityPrincipal(player.Id, session) { CanDeferCommands = true };
        var roles = new DeferredPermissions();
        var auth = new ActivityAuth();
        var binding = new PlayerAccountBinding(player.Id, session, new(22), Guid.NewGuid());
        auth.Establish(binding);
        await using var scope = new HotModuleRegistrationScope(
            new(dispatcher, new RecordingLogger())
            {
                Players = new(Directory: new RecordingPlayers { Current = player }, GameThread: new ImmediateDispatcher()),
                World = new(Id: WorldId.Primary), Identity = new(Sessions: auth, Permissions: roles)
            }, new("Fixture.Timer", Path.GetTempPath()));
        DeferredPlayerCommand? deferred = null;
        scope.Commands.Register("timer", "fixture.timer", cmd =>
        {
            deferred = cmd.PrepareDeferredCommand(1);
            return CommandExecutionResult.Success;
        });
        int fired = 0;
        scope.Commands.Register("go", "fixture.go", cmd =>
        {
            Assert.That(cmd.Arguments, Is.EqualTo(new[] { "two words" }));
            Assert.That(cmd.Player?.SessionId, Is.EqualTo(session));
            fired++;
            return CommandExecutionResult.Success;
        }, ["travel"]);
        scope.Commands.Register("sudo", "fixture.go", _ => CommandExecutionResult.Success, ["elevate"]);
        async Task Queue(string command) => await dispatcher.DispatchAsync(
            new("timer", ["1s", command, "two words"], caller, Output.Instance));
        await Queue("/elevate");
        Assert.That(deferred, Is.Null);
        await Queue("/timer");
        Assert.That(deferred, Is.Null);
        caller.CanDeferCommands = false;
        await Queue("/go");
        Assert.That(deferred, Is.Null);
        caller.CanDeferCommands = true;
        await Queue(new string('x', 2049));
        Assert.That(deferred, Is.Null);
        var firstRegistration = dispatcher.Register(new ProbeCommand());
        await Queue(".sdkprobe");
        var originalCommand = deferred!;
        firstRegistration.Dispose();
        using var secondRegistration = dispatcher.Register(new ProbeCommand());
        Assert.That(await originalCommand(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        await Queue("/travel");
        var run = deferred!;
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Success));
        roles.Elevated = true;
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        roles.Elevated = false;
        roles.Group = "helper";
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        roles.Group = "staff";
        caller.Denied = "fixture.timer";
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        caller.Denied = "fixture.go";
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        caller.Denied = null;
        dispatcher.BeforePlayerCommand += _ =>
        {
            auth.Establish(binding with { AuthenticationId = Guid.NewGuid() });
            return CommandPolicyDecision.Allow;
        };
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(await run(), Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(fired, Is.EqualTo(1));
        await scope.DisposeAsync();
        Assert.That(await run(), Is.Not.EqualTo(CommandExecutionStatus.Success));
    }

    private sealed class DeferredCommand : ICommandHandler
    {
        private readonly TaskCompletionSource<CommandExecutionResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CommandDescriptor Descriptor { get; } = new("deferred", [], []);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token) => new(completion.Task);
        public void Complete() => completion.SetResult(CommandExecutionResult.Failed("fixture"));
    }

    [Test]
    public async Task ActivityObserversAreWorldScopedExactSessionGuardedAndAutomaticallyRetired()
    {
        var world = new WorldId("fixture");
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var auth = new ActivityAuth();
        var chat = new ActivityChat();
        var dispatcher = new QueuedDispatcher();
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, GameThread: dispatcher),
                World = new(Id: world, Chat: chat),
                Identity = new(Sessions: auth)
            },
            new("Plugin.Activity", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;
        Assert.That(plugin.Activity.AuthenticationAvailable, Is.True);
        Assert.That(plugin.Activity.PublicChatAvailable, Is.True);
        Assert.That(plugin.Activity.CommandCompletionAvailable, Is.False);
        var established = new List<PlayerAccountBinding>();
        var ended = new List<PlayerAuthenticationEnded>();
        var observed = new List<PublicChatAcceptedObservation>();
        plugin.Activity.OnAuthenticationEstablished(established.Add);
        plugin.Activity.OnAuthenticationEnded(ended.Add);
        plugin.Activity.OnPublicChatAccepted(_ => throw new InvalidOperationException("fixture callback fault"));
        plugin.Activity.OnPublicChatAccepted(observed.Add);
        var old = new PlayerAccountBinding(player.Id, player.SessionId!.Value, new(7), Guid.NewGuid());
        auth.Establish(old);
        Assert.That(plugin.Activity.TryGetAuthentication(player, out var current), Is.True);
        Assert.That(current, Is.EqualTo(old));
        auth.End(old);
        var next = player with { SessionId = PlayerSessionId.New() };
        players.Current = next;
        var active = old with { SessionId = next.SessionId!.Value, AuthenticationId = Guid.NewGuid() };
        auth.Establish(active);
        var message = new PublicChatAcceptedObservation(world, next.Id, next.SessionId!.Value, "hi", 1, false);
        chat.Publish(message with { WorldId = new("other") });
        chat.Publish(message);
        Assert.That(established, Is.Empty);
        Assert.That(plugin.Activity.TryGetAuthentication(player, out _), Is.False);
        dispatcher.Drain();
        Assert.That(established, Is.EqualTo(new[] { active }));
        Assert.That(ended, Is.EqualTo(new[] { new PlayerAuthenticationEnded(old, PlayerAuthenticationEndReason.Disconnected) }));
        Assert.That(observed, Is.EqualTo(new[] { message }));
        Assert.That(scope.Faults.Count, Is.EqualTo(1));
        chat.Publish(message);
        await scope.DisposeAsync();
        dispatcher.Drain();
        Assert.That(auth.Subscribers + chat.Subscribers, Is.Zero);
        Assert.That(observed, Has.Count.EqualTo(1));
        Assert.That(plugin.Activity.TryGetAuthentication(next, out _), Is.False);
    }

    private sealed class ActivityAuth : IPlayerAccountSessionService
    {
        public event Action<PlayerAccountBinding>? BindingEstablished;
        public event Action<PlayerAuthenticationEnded>? AuthenticationEnded;
        private PlayerAccountBinding? binding;
        public int Subscribers => (BindingEstablished?.GetInvocationList().Length ?? 0) + (AuthenticationEnded?.GetInvocationList().Length ?? 0);
        public void Establish(PlayerAccountBinding value) { binding = value; BindingEstablished?.Invoke(value); }
        public void End(PlayerAccountBinding value) { binding = null; AuthenticationEnded?.Invoke(new(value, PlayerAuthenticationEndReason.Disconnected)); }
        public bool TryGetBinding(PlayerSnapshot player, out PlayerAccountBinding current)
        {
            current = binding.GetValueOrDefault();
            return binding.HasValue && current.PlayerId == player.Id && current.SessionId == player.SessionId;
        }
        public bool TryRunWithBinding<T>(PlayerAccountBinding expected, Func<T> action, out T result)
        {
            if (binding != expected) { result = default!; return false; }
            result = action(); return true;
        }
        public bool TryGetAccount(PlayerId playerId, out AccountSnapshot? account) { account = null; return false; }
        public ValueTask<bool> SetCultureAsync(PlayerId playerId, string? culture, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
    }

    private sealed class ActivityChat : IPublicChatObservations
    {
        public event Action<PublicChatAcceptedObservation>? Accepted;
        public int Subscribers => Accepted?.GetInvocationList().Length ?? 0;
        public void Publish(PublicChatAcceptedObservation value) => Accepted?.Invoke(value);
    }

    private sealed class QueuedDispatcher(int initialRejections = 0) : IGameThreadDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> pending = new();
        internal int Count => pending.Count;
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => false;
        public void AssertGameThread() => throw new NotSupportedException();
        public bool TryPost(string name, Action action)
        {
            if (Interlocked.Decrement(ref initialRejections) >= 0) return false;
            pending.Enqueue(action);
            return true;
        }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
        public void Drain() { while (pending.TryDequeue(out Action? action)) action(); }
    }

    [Test]
    public async Task NativeEntryAndClosingEventsAreGuardedAndOwnedResourcesRetireInReverseOrder()
    {
        var players = new RecordingPlayers
        {
            Current = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
                { SessionId = PlayerSessionId.New() }
        };
        var logger = new RecordingLogger();
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), logger) { Players = new(Directory: players, Lifecycle: players) },
            new("Plugin.Resources", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;
        int entered = 0, closing = 0;
        plugin.Players.OnEnteredWorld(player => { Assert.That(player.SessionId, Is.EqualTo(players.Current!.SessionId)); entered++; });
        plugin.Players.OnClosing(_ => throw new InvalidOperationException("fixture callback failure"));
        plugin.Players.OnClosing(_ => closing++);
        Assert.DoesNotThrow(players.RaiseEntered);
        Assert.DoesNotThrow(players.RaiseClosing);
        Assert.That(entered, Is.EqualTo(1)); Assert.That(closing, Is.EqualTo(1));
        Assert.That(scope.Faults.Count, Is.EqualTo(1));
        Assert.That(scope.Faults.Operation, Is.EqualTo("players.closing"));

        var order = new List<string>();
        var resource = new DisposableProbe(() => order.Add("sync"));
        Assert.That(plugin.Resources.Own(resource), Is.SameAs(resource));
        plugin.Resources.OwnAsync(new AsyncDisposableProbe(() => order.Add("async")));
        plugin.Resources.OnCleanup(() => { order.Add("cleanup"); throw new InvalidOperationException("fixture cleanup fault"); });
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await scope.DisposeAsync());
        Assert.That(error!.Flatten().InnerExceptions.Any(ex => ex.Message == "fixture cleanup fault"), Is.True);
        Assert.That(order, Is.EqualTo(new[] { "cleanup", "async", "sync" }));
        players.RaiseEntered(); players.RaiseClosing();
        Assert.That(entered, Is.EqualTo(1)); Assert.That(closing, Is.EqualTo(1));
        Assert.That(players.EnteredSubscribers + players.ClosingSubscribers, Is.Zero);
    }

    [TestCase("192.0.2.10:7777", "192.0.2.10")]
    [TestCase("192.0.2.10", "192.0.2.10")]
    [TestCase("[2001:db8::1]:7777", "2001:db8::1")]
    [TestCase("2001:db8::1", "2001:db8::1")]
    [TestCase("[::ffff:192.0.2.10]:7777", "192.0.2.10")]
    [TestCase("not-an-address", null)]
    [TestCase(null, null)]
    public async Task PlayerIpDoesNotRequireGeoIpDatabases(string? endpoint, string? expected)
    {
        var world = new WorldId("ip-test");
        var snapshot = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, default, false, 0)
        { WorldId = world, SessionId = PlayerSessionId.New(), RemoteEndpoint = endpoint };
        var players = new RecordingPlayers { Current = snapshot };
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { Players = new(Directory: players), World = new(Id: world) }, new("IpTest", Path.GetTempPath()));
        Assert.That(scope.GeoIp.IsAvailable, Is.False);
        Assert.That(scope.Players.TryGet(snapshot.Id, out var player), Is.True);
        Assert.That(player!.GetIpAddress(), Is.EqualTo(expected));

        players.Current = snapshot with { RemoteEndpoint = "198.51.100.1:7777" };
        Assert.That(player.GetIpAddress(), Is.EqualTo("198.51.100.1"));
        players.Current = snapshot with { SessionId = PlayerSessionId.New(), RemoteEndpoint = "203.0.113.2" };
        Assert.That(player.GetIpAddress(), Is.Null);
        players.Current = snapshot with { WorldId = WorldId.Primary };
        Assert.That(player.GetIpAddress(), Is.Null);
        players.Current = null;
        Assert.That(player.GetIpAddress(), Is.Null);
        players.Current = snapshot with { SessionId = null };
        Assert.That(scope.Players.TryGet(snapshot.Id, out var sessionless), Is.True);
        Assert.That(sessionless!.GetIpAddress(), Is.Null);
        players.Current = snapshot with { RemoteEndpoint = "198.51.100.1" };
        await scope.DisposeAsync();
        Assert.That(player.GetIpAddress(), Is.Null);
    }

    [TestCase(ConnectionForwardingProvenance.TrustedForwarder, "198.51.100.42")]
    [TestCase(ConnectionForwardingProvenance.Direct, "192.0.2.1")]
    [TestCase(ConnectionForwardingProvenance.UntrustedForwardingMetadata, "192.0.2.1")]
    public async Task PlayerIpOnlyUsesForwardedAddressFromTrustedForwarders(ConnectionForwardingProvenance provenance, string expected)
    {
        var snapshot = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, default, false, 0)
        {
            SessionId = PlayerSessionId.New(), RemoteEndpoint = "198.51.100.42",
            Connection = new(new(1), "192.0.2.1:7777", "[::ffff:198.51.100.42]:7777",
                provenance, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var players = new RecordingPlayers { Current = snapshot };
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { Players = new(Directory: players), World = new(Id: WorldId.Primary) }, new("IpTest", Path.GetTempPath()));
        Assert.That(scope.Players.TryGet(snapshot.Id, out var player), Is.True);
        Assert.That(player!.GetIpAddress(), Is.EqualTo(expected));
        players.Current = snapshot with { Connection = snapshot.Connection! with { TransportEndpoint = null, EffectiveEndpoint = null }, RemoteEndpoint = null };
        Assert.That(player.GetIpAddress(), Is.Null);
    }

    [Test]
    public async Task GeoIpUsesSharedDatabasesAndExactCurrentSession()
    {
        string data = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "MaxMind");
        using var provider = new Vega.Core.GeoIP.MmdbIpMetadataProvider(
            Path.Combine(data, "GeoIP2-Country-Test.mmdb"), Path.Combine(data, "GeoLite2-ASN-Test.mmdb"));
        var world = new WorldId("geoip-test");
        var snapshot = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, default, false, 0)
        {
            WorldId = world, SessionId = PlayerSessionId.New(), RemoteEndpoint = "192.0.2.1:7777",
            Connection = new(new(1), "192.0.2.1:7777", "[::ffff:81.2.69.160]:7777",
                ConnectionForwardingProvenance.TrustedForwarder, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var players = new RecordingPlayers { Current = snapshot };
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
        { GeoIp = provider, Players = new(Directory: players), World = new(Id: world) };
        await using var scope = new HotModuleRegistrationScope(host, new("GeoIp", Path.GetTempPath()));
        Assert.That(scope.GeoIp.IsAvailable, Is.True);
        Assert.That(scope.GeoIp.Lookup("81.2.69.160")?.CountryCode, Is.EqualTo("GB"));
        Assert.That(scope.GeoIp.Lookup("1.128.0.0")?.Asn, Is.EqualTo(1221));
        Assert.That(scope.GeoIp.Lookup("not-an-ip"), Is.Null);
        Assert.That(scope.GeoIp.Lookup("192.168.1.1"), Is.Null);
        Assert.That(scope.Players.TryGet(snapshot.Id, out var player), Is.True);
        Assert.That(player!.GetGeoIp()?.CountryCode, Is.EqualTo("GB"));

        players.Current = snapshot with { SessionId = PlayerSessionId.New() };
        Assert.That(player.GetGeoIp(), Is.Null);
        Assert.That(scope.Players.TryGet(snapshot.Id, out var replacement), Is.True);
        players.Current = players.Current! with { WorldId = WorldId.Primary };
        Assert.That(replacement!.GetGeoIp(), Is.Null);
        players.Current = snapshot with { Connection = null, RemoteEndpoint = "1.128.0.0:7777" };
        Assert.That(player.GetGeoIp()?.Asn, Is.EqualTo(1221));

        var oldGeoIp = scope.GeoIp;
        await scope.DisposeAsync();
        await using var next = new HotModuleRegistrationScope(host, new("GeoIp", Path.GetTempPath()));
        Assert.That(oldGeoIp.IsAvailable, Is.False);
        Assert.That(oldGeoIp.Lookup("81.2.69.160"), Is.Null);
        Assert.That(player.GetGeoIp(), Is.Null);
        Assert.That(next.GeoIp.Lookup("81.2.69.160")?.CountryCode, Is.EqualTo("GB"));
    }

    [Test]
    public async Task GeoIpWithoutDatabasesReturnsNoData()
    {
        using var missing = new Vega.Core.GeoIP.MmdbIpMetadataProvider(null, null);
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { GeoIp = missing }, new("GeoIp", Path.GetTempPath()));
        Assert.That(scope.GeoIp.IsAvailable, Is.False);
        Assert.That(scope.GeoIp.Lookup("81.2.69.160"), Is.Null);
    }

    [Test]
    public async Task GeoIpDiscardsLookupIfTheSlotChangesDuringTheRead()
    {
        var snapshot = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, default, false, 0)
        { SessionId = PlayerSessionId.New(), RemoteEndpoint = "81.2.69.160" };
        var players = new RecordingPlayers { Current = snapshot };
        var provider = new CallbackGeoIpProvider(() => players.Current = snapshot with { SessionId = PlayerSessionId.New() });
        await using var scope = new HotModuleRegistrationScope(new(new RecordingCommandRegistry(), new RecordingLogger())
        { GeoIp = provider, Players = new(Directory: players), World = new(Id: WorldId.Primary) }, new("GeoIp", Path.GetTempPath()));
        Assert.That(scope.Players.TryGet(snapshot.Id, out var player), Is.True);
        Assert.That(player!.GetGeoIp(), Is.Null);
        Assert.That(provider.Calls, Is.EqualTo(1));
    }

    private sealed class CallbackGeoIpProvider(Action onLookup) : IIpMetadataProvider
    {
        public bool IsAvailable => true;
        public int Calls { get; private set; }
        public bool TryLookup(string ipAddress, out IpMetadata metadata)
        {
            Calls++;
            onLookup();
            metadata = new("United Kingdom", "GB", "Europe", null, null);
            return true;
        }
    }

    [Test]
    public async Task PlatformMetadataUsesExactWorldSessionAndNeverGuessesPc()
    {
        var now = DateTimeOffset.UtcNow;
        var world = new WorldId("platform-test");
        var player = new PlayerSnapshot(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
        {
            WorldId = world, SessionId = PlayerSessionId.New(), ConnectedAt = now.AddMinutes(-2),
            RemoteEndpoint = "192.0.2.1", Platform = ClientPlatformInfo.Unknown
        };
        var players = new RecordingPlayers { Current = player };
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger()) { Players = new(Directory: players) },
            new("Plugin.Platform", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;
        try
        {
            Assert.That(plugin.Players.TryGetConnectionSummary(player, out var summary), Is.True);
            Assert.That(summary!.Platform, Is.EqualTo(ClientPlatformInfo.Unknown));
            Assert.That(summary.ConnectionAge(now), Is.EqualTo(TimeSpan.FromMinutes(2)));
            Assert.That(summary.ConnectionAge(now.AddMinutes(-3)), Is.EqualTo(TimeSpan.Zero));
            Assert.That(plugin.Players.SnapshotPlatformCounts(world), Is.EqualTo(new[] { new PlayerPlatformCount(ClientPlatformKind.Unknown, 1) }));
            Assert.That(plugin.Players.SnapshotPlatformCounts(WorldId.Primary), Is.Empty);
            var replacementPlayer = player with { SessionId = PlayerSessionId.New(), Platform = new(ClientPlatformKind.GameCenter, 7) };
            players.Current = replacementPlayer;
            Assert.That(plugin.Players.TryGetConnectionSummary(player, out _), Is.False);
            Assert.That(plugin.Players.TryGetConnectionSummary(replacementPlayer with { WorldId = WorldId.Primary }, out _), Is.False);
            Assert.That(plugin.Players.TryGetConnectionSummary(replacementPlayer, out var replacement), Is.True);
            Assert.That(replacement!.Platform.Kind, Is.EqualTo(ClientPlatformKind.GameCenter));
            Assert.That(plugin.Players.SnapshotPlatformCounts(world).Single().Platform, Is.EqualTo(ClientPlatformKind.GameCenter));
        }
        finally { await scope.DisposeAsync(); }
    }

    [Test]
    public async Task SessionBoundMessageNeverFallsBackToReusedPlayerSlot()
    {
        var players = new RecordingPlayers();
        var first = new PlayerSnapshot(new(1), "Viewer", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { SessionId = PlayerSessionId.New() };
        players.Current = first;
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Messenger: players)
            },
            new("Plugin.SessionMessages", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;
        try
        {
            Assert.That((await plugin.Players.SendMessageAsync(first, "Welcome")).IsSuccess, Is.True);
            Assert.That(players.ExactMessages, Is.EqualTo(new[] { first }));
            var replacement = first with { SessionId = PlayerSessionId.New() };
            players.Current = replacement;
            plugin.Players.SendMessage(replacement, "New session");
            Assert.That((await plugin.Players.SendMessageAsync(first, "Old session")).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            Assert.That((await plugin.Players.SendMessageAsync(replacement with { WorldId = new("other") }, "Other world")).IsSuccess, Is.False);
            players.SupportsSessionBoundMessages = false;
            Assert.That((await plugin.Players.SendMessageAsync(replacement, "Unsupported host")).Status,
                Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
            Assert.That(players.ExactMessages, Is.EqualTo(new[] { first, replacement }));
            Assert.That(players.RawMessages, Is.Zero);
        }
        finally { await scope.DisposeAsync(); }
    }

    [Test]
    public async Task CommandOutputUsesDistinctServerMessageColors()
    {
        var player = new PlayerSnapshot(new(1), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { SessionId = PlayerSessionId.New() };
        var messenger = new RecordingPlayers { Current = player };
        ICommandOutput output = new Vega.Terraria.Hooking.NativePlayerCommandHooks.PlayerCommandOutput(messenger, player);
        await output.InfoAsync("Info");
        await output.SuccessAsync("Success");
        await output.WarningAsync("Warning");
        await output.ErrorAsync("Error");
        Assert.That(messenger.RenderedMessages, Is.EqualTo(new[]
        {
            ("Info", (ChatColor?)new ChatColor(255, 235, 128)),
            ("Success", (ChatColor?)new ChatColor(120, 220, 125)),
            ("Warning", (ChatColor?)new ChatColor(255, 170, 70)),
            ("Error", (ChatColor?)new ChatColor(255, 105, 105))
        }));
        Assert.That(messenger.ExactMessages, Is.EqualTo(Enumerable.Repeat(player, 4)));
        Assert.That(messenger.RawMessages, Is.Zero);
        Assert.That(PluginReply.Warning("Warning").Messages!.Single().Severity, Is.EqualTo(MessageSeverity.Warning));
    }

    [Test]
    public async Task LocalizedColoredMessagesAreRenderedForTheExactRecipient()
    {
        var world = WorldId.Primary;
        var player = new PlayerSnapshot(new(1), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var players = new RecordingPlayers { Current = player };
        var language = new Vega.Core.Localization.LocalizationService("en-US");
        await using var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(Directory: players, Messenger: players, Operations: players), World = new(Id: world), Localization = language
            }, new("Plugin.ColoredMessages", Path.GetTempPath()));
        scope.Localization.Register("fr-FR", new Dictionary<string, string> { ["Welcome {0}"] = "Bonjour {0}" });
        Assert.That(language.TrySetSession("player:1", "fr", out _), Is.True);
        var descriptor = scope.Localization.GetString($"Welcome {player.Name}");
        var color = new ChatColor(12, 34, 56);
        Assert.That((await scope.Players.SendMessageAsync(player, descriptor, color)).IsSuccess, Is.True);
        Assert.That(players.RenderedMessages, Is.EqualTo(new[] { ("Bonjour Alice", (ChatColor?)color) }));
        Assert.That((await scope.Players.SendMessageAsync(player, descriptor with { Severity = MessageSeverity.Warning })).IsSuccess, Is.True);
        Assert.That((await scope.Players.SendMessageAsync(player, "Plain text")).IsSuccess, Is.True);
        Assert.That(players.RenderedMessages, Is.EqualTo(new[]
        {
            ("Bonjour Alice", (ChatColor?)color),
            ("Bonjour Alice", (ChatColor?)ChatColor.ForSeverity(MessageSeverity.Warning)),
            ("Plain text", (ChatColor?)null)
        }));
        Assert.That((await scope.Players.SetStatusTextAsync(player, descriptor)).IsSuccess, Is.True);
        Assert.That(players.StatusTexts, Is.EqualTo(new[] { ("Bonjour Alice", true) }));
        players.Current = player with { SessionId = PlayerSessionId.New() };
        Assert.That((await scope.Players.SendMessageAsync(player, descriptor, color)).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
        Assert.That((await scope.Players.SetStatusTextAsync(player, "stale")).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
        Assert.That(players.StatusTexts, Has.Count.EqualTo(1));
        Assert.That(players.ExactMessages, Is.EqualTo(Enumerable.Repeat(player, 3)));
        Assert.That(players.RawMessages, Is.Zero);
    }

    [Test]
    public async Task ScopeOwnsCommandsHooksTasksAndStorageUntilUnload()
    {
        string dataDirectory = Path.Combine(
            Path.GetTempPath(), "vega-plugin-sdk-tests", Guid.NewGuid().ToString("N"));
        var commands = new RecordingCommandRegistry();
        var players = new RecordingPlayers();
        var dispatcher = new ImmediateDispatcher();
        var scope = new HotModuleRegistrationScope(
            new(commands, new RecordingLogger())
            {
                Players = new(Directory: players, Messenger: players, Operations: players, Lifecycle: players, GameThread: dispatcher)
            },
            new("Vega.Test.PluginSdk", dataDirectory));
        IVegaPluginContext plugin = scope;
        var joins = 0;
        var leaves = 0;
        var repeats = 0;
        var applied = 0;

        plugin.Commands.Register(new ProbeCommand());
        plugin.Players.OnJoined(_ => Interlocked.Increment(ref joins));
        plugin.Players.OnLeft(_ => Interlocked.Increment(ref leaves));
        plugin.Tasks.Every("probe-repeat", TimeSpan.FromMilliseconds(5),
            () => Interlocked.Increment(ref repeats));
        _ = plugin.Tasks.RunIoAsync("probe-io",
            _ => ValueTask.FromResult(42),
            value => Volatile.Write(ref applied, value));
        plugin.Storage.SaveJson("settings.json", new ProbeSettings("ready"));

        players.RaiseOpened();
        players.RaiseClosed();
        await WaitUntilAsync(() => Volatile.Read(ref repeats) > 0 && Volatile.Read(ref applied) == 42);
        ProbeSettings stored = plugin.Storage.LoadJson(
            "settings.json",
            () => new ProbeSettings("missing"),
            value => value.Value.Length == 0 ? "value is required" : null);

        Assert.Multiple(() =>
        {
            Assert.That(commands.Active, Is.EqualTo(1));
            Assert.That(players.OpenedSubscribers, Is.EqualTo(1));
            Assert.That(players.ClosedSubscribers, Is.EqualTo(1));
            Assert.That(joins, Is.EqualTo(1));
            Assert.That(leaves, Is.EqualTo(1));
            Assert.That(stored.Value, Is.EqualTo("ready"));
            Assert.That(
                () => plugin.Storage.LoadJson("../escape.json", () => new ProbeSettings("bad")),
                Throws.TypeOf<ArgumentException>());
        });

        await scope.DisposeAsync();
        int repeatsAfterUnload = Volatile.Read(ref repeats);
        players.RaiseOpened();
        players.RaiseClosed();
        await Task.Delay(20);

        Assert.Multiple(() =>
        {
            Assert.That(commands.Active, Is.Zero);
            Assert.That(players.OpenedSubscribers, Is.Zero);
            Assert.That(players.ClosedSubscribers, Is.Zero);
            Assert.That(joins, Is.EqualTo(1));
            Assert.That(leaves, Is.EqualTo(1));
            Assert.That(repeats, Is.EqualTo(repeatsAfterUnload));
        });
    }


    [Test]
    public async Task PluginCallbackFaultsAreContainedAndAttributed()
    {
        string dataDirectory = Path.Combine(
            Path.GetTempPath(), "vega-plugin-sdk-fault-tests", Guid.NewGuid().ToString("N"));
        var commands = new RecordingCommandRegistry();
        var players = new RecordingPlayers();
        var dispatcher = new ImmediateDispatcher();
        var logger = new RecordingLogger();
        var scope = new HotModuleRegistrationScope(
            new(commands, logger)
            {
                Players = new(Directory: players, Messenger: players, Operations: players, Lifecycle: players, GameThread: dispatcher)
            },
            new("Vega.Test.FaultyPlugin", dataDirectory));
        IVegaPluginContext plugin = scope;

        plugin.Commands.Register(new ThrowingCommand());
        plugin.Players.OnJoined(_ => throw new InvalidOperationException("join boom"));
        plugin.Players.OnLeft(_ => throw new InvalidOperationException("left boom"));

        Assert.DoesNotThrow(players.RaiseOpened);
        Assert.DoesNotThrow(players.RaiseClosed);
        Assert.That(
            () => plugin.Tasks.Post("throw-post", () => throw new InvalidOperationException("post boom")),
            Throws.Nothing);

        Assert.That(commands.Handler, Is.Not.Null);
        CommandExecutionResult command = await commands.Handler!.ExecuteAsync(
            new CommandInvocation("sdkboom", [], Principal.Instance, Output.Instance),
            CancellationToken.None);

        var faults = logger.Entries.Where(entry => entry.Source == "plugin:Vega.Test.FaultyPlugin").ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(command.Status, Is.EqualTo(CommandExecutionStatus.Failed));
            Assert.That(command.ErrorCode, Is.EqualTo("plugin.callback_failed"));
            Assert.That(faults, Has.Length.EqualTo(4));
            Assert.That(faults.All(entry => entry.Level == OperationsLogLevel.Error), Is.True);
            Assert.That(faults.All(entry => entry.Exception is InvalidOperationException), Is.True);
            Assert.That(faults.Any(entry => entry.Text.Contains("players.joined", StringComparison.Ordinal)), Is.True);
            Assert.That(faults.Any(entry => entry.Text.Contains("players.left", StringComparison.Ordinal)), Is.True);
            Assert.That(faults.Any(entry => entry.Text.Contains("task:throw-post", StringComparison.Ordinal)), Is.True);
            Assert.That(faults.Any(entry => entry.Text.Contains("command:sdkboom", StringComparison.Ordinal)), Is.True);
        });

        await scope.DisposeAsync();
    }

    [Test]
    public async Task BreakerUsesRollingWindowAndWaitsForAlreadyRunningCallbacks()
    {
        var logger = new RecordingLogger();
        var clock = new ManualFaultClock();
        int trips = 0;
        var guard = new PluginExecutionGuard(logger, "faulting", 2, TimeSpan.FromSeconds(1), () => trips++, clock);
        var healthy = new PluginExecutionGuard(logger, "healthy");
        Assert.That(guard.TryInvoke("first", () => throw new InvalidOperationException("test one")), Is.False);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(guard.TryInvoke("second", () => throw new InvalidOperationException("test two")), Is.False);
        Assert.That(guard.IsQuarantined, Is.False);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task active = Task.Run(() => guard.TryInvoke("in-flight", () => { entered.Set(); release.Wait(); }));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(guard.TryInvoke("third", () => throw new InvalidOperationException("test three")), Is.False);
            Assert.That(guard.IsQuarantined, Is.True);
            Assert.That(trips, Is.EqualTo(1));
            bool called = false;
            Assert.That(guard.TryInvoke("suppressed", () => called = true), Is.False);
            Assert.That(called, Is.False);
            Assert.That(healthy.TryInvoke("ordinary", () => called = true), Is.True);
            Assert.That(called, Is.True);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task drain = guard.WaitForIdleAsync(deadline.Token);
            Assert.That(drain.IsCompleted, Is.False);
            release.Set();
            await drain;
        }
        finally { release.Set(); await active; }
    }

    private sealed class ManualFaultClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }

    [Test]
    public async Task ManagedConfigurationDiagnosticsCountPluginFaultsButNotOrdinaryValidationFailures()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-config-guard-" + Guid.NewGuid().ToString("N"));
        string plugin = "Vega.Test.ConfigGuard." + Guid.NewGuid().ToString("N");
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger()),
            new(plugin, root) { ConfigurationRoot = root, FaultThreshold = 2 });
        try
        {
            var config = scope.Configuration.Use("settings.json", () => 1,
                value => value == 2 ? throw new InvalidOperationException("Test-only validator fault") : value < 1 ? "Invalid value" : null);
            Assert.That(VegaManagedConfigurationDiagnostics.Replace(plugin, "settings.json", "0").Succeeded, Is.False);
            Assert.That(scope.Faults.Count, Is.Zero);
            Assert.That(VegaManagedConfigurationDiagnostics.Replace(plugin, "settings.json", "2").Succeeded, Is.False);
            Assert.That(scope.Faults.Count, Is.EqualTo(1));
            Assert.That(VegaManagedConfigurationDiagnostics.Replace(plugin, "settings.json", "3").Succeeded, Is.True);
            Assert.That(config.Current, Is.EqualTo(3));
            Assert.That(VegaManagedConfigurationDiagnostics.Replace(plugin, "settings.json", "2").Succeeded, Is.False);
            Assert.That(scope.Faults.Quarantined, Is.True);
            Assert.That(VegaManagedConfigurationDiagnostics.Replace(plugin, "settings.json", "4").Succeeded, Is.False);
            Assert.That(config.Current, Is.EqualTo(3));
        }
        finally { await scope.DisposeAsync(); if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task CompletedPluginIoIsNotRetainedAndUnloadStillWaitsForActiveWork()
    {
        string dataDirectory = Path.Combine(Path.GetTempPath(), "vega-plugin-task-tests", Guid.NewGuid().ToString("N"));
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(GameThread: new ImmediateDispatcher())
            },
            new("Vega.Test.TaskLifetime", dataDirectory));
        var io = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0;

        for (int index = 0; index < 2000; index++)
            while (!scope.Tasks.TryRunIo("completed", _ => ValueTask.FromResult(1), _ => Interlocked.Increment(ref applied)))
                await Task.Yield();
        await WaitUntilAsync(() => Volatile.Read(ref applied) == 2000 && scope.TrackedTaskCount == 0);

        _ = scope.Tasks.RunIoAsync("async-completed", _ => new ValueTask<int>(io.Task), _ => Interlocked.Increment(ref applied));
        Assert.That(scope.TrackedTaskCount, Is.EqualTo(1));
        io.SetResult(1);
        await WaitUntilAsync(() => scope.TrackedTaskCount == 0);
        Assert.That(applied, Is.EqualTo(2001));

        var active = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = scope.Tasks.RunIoAsync("active", _ => { started.TrySetResult(); return new ValueTask<int>(active.Task); }, _ => Interlocked.Increment(ref applied));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task unload = scope.DisposeAsync().AsTask();
        Assert.That(unload.IsCompleted, Is.False);
        active.SetResult(1);
        await unload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(applied, Is.EqualTo(2001));
    }

    [Test]
    public async Task SaturationRetriesOnlyDeliveryAndReportsTerminalOutcomes()
    {
        var dispatcher = new QueuedDispatcher(initialRejections: 2);
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
            { Players = new(GameThread: dispatcher) };
        await using var scope = new HotModuleRegistrationScope(host, new("Delivery", Path.GetTempPath()));
        int computations = 0, applications = 0;
        var delivered = scope.Tasks.RunIoAsync("write", _ => ValueTask.FromResult(Interlocked.Increment(ref computations)),
            value => applications += value);
        await WaitUntilAsync(() => dispatcher.Count == 1);
        dispatcher.Drain();
        Assert.That(await delivered, Is.EqualTo(PluginTaskOutcome.Applied));
        Assert.That((computations, applications), Is.EqualTo((1, 1)));

        var failed = scope.Tasks.RunCpuAsync("bad-apply", _ => 1, _ => throw new InvalidOperationException("apply"));
        await WaitUntilAsync(() => dispatcher.Count == 1);
        dispatcher.Drain();
        Assert.That(await failed, Is.EqualTo(PluginTaskOutcome.Failed));

        var retiring = scope.Tasks.RunIoAsync("late", _ => ValueTask.FromResult(2), value => applications += value);
        await WaitUntilAsync(() => dispatcher.Count == 1);
        await scope.DisposeAsync();
        Assert.That(await retiring, Is.EqualTo(PluginTaskOutcome.Retired));
        dispatcher.Drain();
        Assert.That(applications, Is.EqualTo(1));
        Assert.That(await scope.Tasks.RunCpuAsync("closed", _ => 1, _ => { }), Is.EqualTo(PluginTaskOutcome.NotAdmitted));
    }

    [Test]
    public async Task PermanentDispatcherRejectionReportsUnappliedResultAndReleasesBudget()
    {
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
            { Players = new(GameThread: new QueuedDispatcher(int.MaxValue)) };
        await using var scope = new HotModuleRegistrationScope(host, new("Rejected", Path.GetTempPath()));
        var status = await scope.Tasks.RunCpuAsync("saturated", _ => 1, _ => Assert.Fail());
        Assert.That(status, Is.EqualTo(PluginTaskOutcome.DeliveryUnavailable));
        Assert.That(scope.TrackedTaskCount, Is.Zero);
    }

    [Test]
    public async Task ConcurrentDisposalWaitsForTheExecutingCallbackBeforeReleasingResources()
    {
        var dispatcher = new QueuedDispatcher();
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
            { Players = new(GameThread: dispatcher) };
        var scope = new HotModuleRegistrationScope(host, new("Retiring", Path.GetTempPath()));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleaned = false;
        scope.RegisterCleanup(() => cleaned = true);
        scope.Tasks.Post("hold", () => { entered.SetResult(); release.Wait(); });
        var drain = Task.Run(dispatcher.Drain);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var first = scope.DisposeAsync().AsTask();
            var second = scope.DisposeAsync().AsTask();
            Assert.That(first, Is.SameAs(second));
            Assert.That(first.IsCompleted || cleaned, Is.False);
        }
        finally { release.Set(); }
        await drain;
        await scope.DisposeAsync();
        Assert.That(cleaned, Is.True);
    }

    [Test]
    public async Task UndeliveredIoResultsRetainAdmissionUntilTheGameThreadDrains()
    {
        var dispatcher = new QueuedDispatcher();
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
            { Players = new(GameThread: dispatcher) };
        await using var scope = new HotModuleRegistrationScope(host, new("Backpressure", Path.GetTempPath()));
        int applied = 0;
        for (int i = 0; i < 8; i++)
            Assert.That(scope.Tasks.TryRunIo("result", _ => ValueTask.FromResult(1), v => applied += v), Is.True);
        await WaitUntilAsync(() => dispatcher.Count == 8);
        Assert.That(scope.Tasks.TryRunIo("overflow", _ => ValueTask.FromResult(1), _ => { }), Is.False);
        dispatcher.Drain();
        await WaitUntilAsync(() => scope.TrackedTaskCount == 0);
        Assert.That(applied, Is.EqualTo(8));
        Assert.That(scope.Tasks.TryRunIo("resumed", _ => ValueTask.FromResult(1), _ => { }), Is.True);
    }

    [Test]
    public async Task IoAndResultQueuesHaveBothActivationAndHostLimits()
    {
        var dispatcher = new QueuedDispatcher();
        var host = new ServerPluginHostServices(new RecordingCommandRegistry(), new RecordingLogger())
            { Players = new(GameThread: dispatcher) };
        var scopes = Enumerable.Range(0, 9).Select(i => new HotModuleRegistrationScope(
            host, new($"Budget{i}", Path.GetTempPath()))).ToArray();
        int calls = 0;
        async ValueTask<int> Wait(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        }
        try
        {
            foreach (var scope in scopes.Take(8))
            {
                for (int i = 0; i < 8; i++) Assert.That(scope.Tasks.TryRunIo("io", Wait, _ => { }), Is.True);
                Assert.That(scope.Tasks.TryRunIo("io", Wait, _ => { }), Is.False);
                for (int i = 0; i < 32; i++) Assert.That(scope.Tasks.Post("apply", () => calls++), Is.True);
                Assert.That(scope.Tasks.Post("apply", () => calls++), Is.False);
            }
            Assert.That(scopes[8].Tasks.TryRunIo("io", Wait, _ => { }), Is.False);
            Assert.That(scopes[8].Tasks.Post("apply", () => calls++), Is.False);
            await scopes[0].DisposeAsync();
            Assert.That(scopes[8].Tasks.TryRunIo("io", Wait, _ => { }), Is.True);
            Assert.That(scopes[8].Tasks.Post("apply", () => calls++), Is.True);
            dispatcher.Drain();
            Assert.That(calls, Is.EqualTo(7 * 32 + 1));
        }
        finally { foreach (var scope in scopes) await scope.DisposeAsync(); }
    }

    [Test]
    public async Task CompletedFaultedTaskRemainsVisibleToUnload()
    {
        string dataDirectory = Path.Combine(Path.GetTempPath(), "vega-plugin-task-fault-tests", Guid.NewGuid().ToString("N"));
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new FaultingIoLogger())
            {
                Players = new(GameThread: new ImmediateDispatcher())
            },
            new("Vega.Test.TaskFault", dataDirectory));
        // Plugin operation exceptions are normally logged inside the task. A logging fault is
        // an example of the remaining task fault that existing unload aggregation must retain.
        for (int i = 0; i < 2; i++)
            _ = scope.Tasks.RunIoAsync("fault", _ => ValueTask.FromException<int>(new InvalidOperationException("io")), _ => { });
        _ = scope.Tasks.RunIoAsync("completed", _ => ValueTask.FromResult(1), _ => { });
        await WaitUntilAsync(() => scope.Faults.Count == 2 && scope.TrackedTaskCount == 1);
        var failure = await Assert.ThrowsAsync<AggregateException>(async () => await scope.DisposeAsync());
        Assert.That(failure!.InnerExceptions, Has.Some.TypeOf<IOException>());
    }

    [Test]
    public async Task CpuLaneBoundsWorkAndNeverRunsComputeInlineWithScheduling()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-plugin-cpu-tests", Guid.NewGuid().ToString("N"));
        var scope = new HotModuleRegistrationScope(
            new(new RecordingCommandRegistry(), new RecordingLogger())
            {
                Players = new(GameThread: new ImmediateDispatcher())
            },
            new("Vega.Test.CpuLane", root));
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int workerThread = 0, applied = 0;
        try
        {
            int callerThread = Environment.CurrentManagedThreadId;
            for (int i = 0; i < 4; i++)
                Assert.That(scope.Tasks.TryRunCpu("cpu", token =>
                {
                    Interlocked.CompareExchange(ref workerThread, Environment.CurrentManagedThreadId, 0);
                    ready.Set();
                    release.Wait(token);
                    return 1;
                }, value => Interlocked.Add(ref applied, value)), Is.True);
            Assert.That(ready.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(workerThread, Is.Not.EqualTo(callerThread));
            Assert.That(scope.Tasks.TryRunCpu("cpu-overflow", _ => 1, _ => { }), Is.False);
            Assert.That(applied, Is.Zero);
            release.Set();
            await WaitUntilAsync(() => Volatile.Read(ref applied) == 4 && scope.TrackedTaskCount == 0);

            Assert.That(scope.Tasks.TryRunCpu<int>("fault", _ => throw new InvalidOperationException("fixture"),
                value => Interlocked.Add(ref applied, value)), Is.True);
            await WaitUntilAsync(() => scope.Faults.Count == 1 && scope.TrackedTaskCount == 0);
            Assert.That(applied, Is.EqualTo(4));

            var computeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.That(scope.Tasks.TryRunCpu("cancel", token =>
            {
                computeStarted.SetResult();
                token.WaitHandle.WaitOne();
                return 100;
            }, value => Interlocked.Add(ref applied, value)), Is.True);
            await computeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await scope.DisposeAsync();
            Assert.That(applied, Is.EqualTo(4));
            Assert.That(scope.Tasks.TryRunCpu("retired", _ => 1, _ => { }), Is.False);
        }
        finally { release.Set(); await scope.DisposeAsync(); }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    private sealed record ProbeSettings(string Value);

    private sealed class ProbeCommand : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("sdkprobe", [], []);

        public ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }


    private sealed class ThrowingCommand : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("sdkboom", [], []);

        public ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("command boom");
    }

    private sealed class RecordingCommandRegistry : ICommandRegistry
    {
        public int Active { get; private set; }
        public ICommandHandler? Handler { get; private set; }

        public IDisposable Register(ICommandHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            Active++;
            Handler = handler;
            return new Registration(this, handler);
        }

        private sealed class Registration(RecordingCommandRegistry owner, ICommandHandler handler) : IDisposable
        {
            private RecordingCommandRegistry? owner = owner;
            private ICommandHandler? handler = handler;

            public void Dispose()
            {
                RecordingCommandRegistry? current = Interlocked.Exchange(ref owner, null);
                ICommandHandler? currentHandler = Interlocked.Exchange(ref handler, null);
                if (current is not null)
                {
                    current.Active--;
                    if (ReferenceEquals(current.Handler, currentHandler))
                    {
                        current.Handler = null;
                    }
                }
            }
        }
    }

    private sealed class RecordingPlayers :
        IPlayerDirectory,
        IPlayerMessenger,
        IPlayerOperations,
        IPlayerStatusText,
        IPlayerTileRefresh,
        IPlayerSessionLifecycle, IPlayerSessionEnteredWorld, IPlayerSessionClosing
    {
        public event Action<PlayerSessionOpened>? Opened;
        public event Action<PlayerSessionClosed>? Closed;
        public event Action<PlayerSnapshot>? EnteredWorld;
        public event Action<PlayerSessionClosed>? Closing;

        public int OpenedSubscribers => Opened?.GetInvocationList().Length ?? 0;
        public int ClosedSubscribers => Closed?.GetInvocationList().Length ?? 0;
        public int EnteredSubscribers => EnteredWorld?.GetInvocationList().Length ?? 0;
        public int ClosingSubscribers => Closing?.GetInvocationList().Length ?? 0;
        public void RaiseEntered() { if (Current is { } player) EnteredWorld?.Invoke(player); }
        public void RaiseClosing() { if (Current is { SessionId: { } session } player) Closing?.Invoke(new(session, player.Id, player.Name, DateTimeOffset.UtcNow)); }

        public PlayerSnapshot? Current { get; set; }
        public bool SupportsSessionBoundMessages { get; set; } = true;
        public List<PlayerSnapshot> ExactMessages { get; } = [];
        public List<(string Text, ChatColor? Color)> RenderedMessages { get; } = [];
        public List<(string Text, bool Shadows)> StatusTexts { get; } = [];
        public List<(PlayerSnapshot Player, int X, int Y)> TileRefreshes { get; } = [];
        public ValueTask<PlayerOperationResult> RefreshTileAsync(PlayerSnapshot player, int x, int y, CancellationToken cancellationToken = default)
        { TileRefreshes.Add((player, x, y)); return ValueTask.FromResult(PlayerOperationResult.Applied()); }
        public ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, string text, bool shadows = true, CancellationToken cancellationToken = default)
        {
            StatusTexts.Add((text, shadows));
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
        public int RawMessages { get; private set; }
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Current is { } player ? [player] : [];

        public bool TryGet(PlayerId id, out PlayerSnapshot? player)
        {
            player = Current is { } current && current.Id == id ? current : null;
            return player is not null;
        }

        public bool TryFindExact(string name, out PlayerSnapshot? player)
        {
            player = Current is { } current && current.Name == name ? current : null;
            return player is not null;
        }

        public ValueTask<PlayerOperationResult> SendMessageAsync(
            PlayerId id,
            string message,
            CancellationToken cancellationToken = default)
        {
            RawMessages++;
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }

        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, string message, CancellationToken cancellationToken = default)
        {
            ExactMessages.Add(player);
            RenderedMessages.Add((message, null));
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }

        public ValueTask<PlayerOperationResult> SendChatMessageAsync(PlayerSnapshot player, string message, ChatColor? color,
            CancellationToken cancellationToken = default)
        {
            ExactMessages.Add(player);
            RenderedMessages.Add((message, color));
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }

        public ValueTask<PlayerOperationResult> KickAsync(
            PlayerId id,
            string reason,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlayerOperationResult.Applied());

        public ValueTask<PlayerOperationResult> TeleportAsync(
            PlayerId id,
            PlayerPosition destination,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlayerOperationResult.Applied());

        public void RaiseOpened() => Opened?.Invoke(new PlayerSessionOpened(
            new PlayerSessionId(Guid.NewGuid()),
            new PlayerId(1),
            "player",
            DateTimeOffset.UtcNow));

        public void RaiseClosed() => Closed?.Invoke(new PlayerSessionClosed(
            PlayerSessionId.New(),
            new PlayerId(1),
            "player",
            DateTimeOffset.UtcNow));
    }

    private sealed class DisposableProbe(Action dispose) : IDisposable { public void Dispose() => dispose(); }
    private sealed class AsyncDisposableProbe(Action dispose) : IAsyncDisposable
    { public async ValueTask DisposeAsync() { await Task.Yield(); dispose(); } }

    private sealed class ImmediateDispatcher : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }

        public bool TryPost(string name, Action action)
        {
            action();
            return true;
        }

        public bool TrySchedule(string name, Func<bool> step)
        {
            step();
            return true;
        }
    }

    private sealed class RecordingLogger : IOperationsLogger
    {
        private readonly List<LogEntry> entries = [];

        public IReadOnlyList<LogEntry> Entries => entries;

        public void Log(
            OperationsLogLevel level,
            string source,
            string text,
            Exception? exception = null,
            string? correlationId = null)
        {
            entries.Add(new LogEntry(level, source, text, exception));
        }
    }

    private sealed class FaultingIoLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text,
            Exception? exception = null, string? correlationId = null)
        {
            if (text.Contains("Plugin callback 'io:fault' failed", StringComparison.Ordinal))
                throw new IOException("Logging fault");
        }
    }

    private sealed record LogEntry(
        OperationsLogLevel Level,
        string Source,
        string Text,
        Exception? Exception);

    private sealed class Principal : ICommandPrincipal
    {
        public static Principal Instance { get; } = new();
        public string Name => "server";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed class Output : ICommandOutput
    {
        public static Output Instance { get; } = new();
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
