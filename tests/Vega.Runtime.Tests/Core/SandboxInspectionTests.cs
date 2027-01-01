using System.Diagnostics;
using NUnit.Framework;
using Vega.Contracts.Accounts;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Core.Modules;
using Vega.Core.Bans;
using Vega.Contracts.Regions;
using Vega.Contracts.Cluster.Events;
using Vega.Persistence.Sqlite;
using Vega.Operations;
using Vega.Operations.Logging;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SandboxInspectionTests
{
    [Test]
    public void OnlyCommittedMembershipChangesInvalidateOtherWorlds()
    {
        var user = new AccountSnapshot(new AccountId(1), "Fixture", "default", null);
        var helper = user with { GroupName = "helper" };
        AccountChange[] changes =
        [
            new("account.created", "Fixture", null, user),
            new("account.login", "Fixture", user, user with { LastSeenUtc = DateTimeOffset.UtcNow }),
            new("account.culture", "Fixture", user, user with { Culture = "en-US" }),
            new("account.password", "Fixture", user, user with { Revision = 2 }),
            new("account.refreshed", "database", user, helper),
            new("account.deleted", "database", user, null),
            new("account.group", "database", user, helper),
            new("account.delete", "Server", helper, null)
        ];
        Assert.That(changes.Where(PersistenceChangeRelay.ChangesMembership).Select(change => change.Operation),
            Is.EqualTo(new[] { "account.group", "account.delete" }));
    }

    [Test]
    public async Task OnlyTheCurrentSandboxCanReadItsParentRoster()
    {
        var root = Directory.CreateTempSubdirectory("vega-roster-");
        try
        {
            var world = new WorldId("arena");
            var generation = Guid.NewGuid();
            var descriptor = new SandboxDescriptor(world, "Arena", "template.wld", "arena.wld",
                SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
                SandboxSscMode.Disabled, new HashSet<string>(), 7780, 1, default, "");
            var directory = new DirectoryStub(new(descriptor, SandboxLifecycleState.Ready,
                new("127.0.0.1", 7780), 123, null, null, null, 0, 60, new(0, 0, 0), 0, null, true)
            { InstanceId = generation });
            var logger = new StructuredOperationsLogger([]);
            using var primary = new SandboxPipeTransport(root.FullName, SandboxBackendLaunchOptions.Parse([]), directory,
                new PluginClusterRegistry(), logger, rosters: caller => [new("Survival", caller == world ? ["Alice"] : ["Bob"])]);
            byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(root.FullName, "data", "sandboxes", "control.key")).Trim());
            var launch = new SandboxBackendLaunchOptions(true, world, generation, Path.Combine(root.FullName, "status.json"), key,
                new HashSet<string>(), SandboxSscMode.Disabled, "", []);
            using var backend = new SandboxPipeTransport(root.FullName, launch, directory, new PluginClusterRegistry(), logger);
            using var stale = new SandboxPipeTransport(root.FullName, launch with { InstanceId = Guid.NewGuid() }, directory,
                new PluginClusterRegistry(), logger);
            Assert.That((await primary.ReadRostersAsync(default)).Single().Names, Is.EqualTo(new[] { "Bob" }));
            Assert.That((await backend.ReadRostersAsync(default)).Single().Names, Is.EqualTo(new[] { "Alice" }));
            Assert.That(await stale.ReadRostersAsync(default), Is.Empty);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task PersistenceListenerSurvivesAFailedRefreshCallback()
    {
        var root = Directory.CreateTempSubdirectory("vega-persistence-retry-");
        try
        {
            var world = new WorldId("arena");
            var generation = Guid.NewGuid();
            var descriptor = new SandboxDescriptor(world, "Arena", "template.wld", "arena.wld",
                SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
                SandboxSscMode.Disabled, new HashSet<string>(), 7780, 1, default, "");
            var directory = new DirectoryStub(new(descriptor, SandboxLifecycleState.Ready,
                new("127.0.0.1", 7780), 123, null, null, null, 0, 60, new(0, 0, 0), 0, null, true)
            { InstanceId = generation });
            var logger = new StructuredOperationsLogger([]);
            using var primary = new SandboxPipeTransport(root.FullName, SandboxBackendLaunchOptions.Parse([]), directory,
                new PluginClusterRegistry(), logger);
            byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(root.FullName, "data", "sandboxes", "control.key")).Trim());
            var launch = new SandboxBackendLaunchOptions(true, world, generation, Path.Combine(root.FullName, "status.json"), key,
                new HashSet<string>(), SandboxSscMode.Disabled, "", []);
            var received = new List<SandboxPersistenceChange>();
            using var backend = new SandboxPipeTransport(root.FullName, launch, directory, new PluginClusterRegistry(), logger,
                persistenceChanged: change =>
                {
                    received.Add(change);
                    if (received.Count == 1) throw new FormatException("Refresh provider failed.");
                });

            await primary.BroadcastPersistenceChangeAsync(SandboxPersistenceChange.Regions, default);
            await primary.BroadcastPersistenceChangeAsync(SandboxPersistenceChange.Bans, default);
            Assert.That(received, Is.EqualTo(new[] { SandboxPersistenceChange.Regions, SandboxPersistenceChange.Bans }));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task CommittedPersistenceChangesNotifyOtherProcessesWithoutPluginTopics()
    {
        var root = Directory.CreateTempSubdirectory("vega-persistence-ipc-");
        try
        {
            var world = new WorldId("arena");
            var generation = Guid.NewGuid();
            var descriptor = new SandboxDescriptor(world, "Arena", "template.wld", "arena.wld",
                SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
                SandboxSscMode.Disabled, new HashSet<string>(), 7780, 1, default, "");
            var directory = new DirectoryStub(new(descriptor, SandboxLifecycleState.Ready,
                new("127.0.0.1", 7780), 123, null, null, null, 0, 60, new(0, 0, 0), 0, null, true)
            { InstanceId = generation });
            var logger = new StructuredOperationsLogger([new BoundedOperationsLogStore()]);
            var dbPath = Path.Combine(root.FullName, "shared.sqlite");
            var primaryDb = await SqliteVegaDatabase.OpenAsync(new(dbPath));
            var backendDb = await SqliteVegaDatabase.OpenAsync(new(dbPath));
            using var primaryAuth = primaryDb.StartAuthorizationRefresh();
            using var backendAuth = backendDb.StartAuthorizationRefresh();
            using var backendRegions = backendDb.StartRegionRefresh(world);
            var primaryBans = new GlobalBanService(primaryDb.GlobalBans);
            var backendBans = new GlobalBanService(backendDb.GlobalBans);
            var primaryHint = new TaskCompletionSource<SandboxPersistenceChange>(TaskCreationOptions.RunContinuationsAsynchronously);
            var regionHint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var banHint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var primary = new SandboxPipeTransport(root.FullName, SandboxBackendLaunchOptions.Parse([]), directory,
                new PluginClusterRegistry(), logger, persistenceChanged: change =>
                {
                    Vega.Runtime.PersistenceChangeRelay.Receive(primaryDb, primaryBans, change);
                    primaryHint.TrySetResult(change);
                });
            byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(root.FullName, "data", "sandboxes", "control.key")).Trim());
            var launch = new SandboxBackendLaunchOptions(true, world, generation, Path.Combine(root.FullName, "status.json"), key,
                new HashSet<string>(), SandboxSscMode.Disabled, "", []);
            using var backend = new SandboxPipeTransport(root.FullName, launch, directory,
                new PluginClusterRegistry(), logger, persistenceChanged: change =>
                {
                    Vega.Runtime.PersistenceChangeRelay.Receive(backendDb, backendBans, change);
                    if ((change & SandboxPersistenceChange.Regions) != 0) regionHint.TrySetResult();
                    if ((change & SandboxPersistenceChange.Bans) != 0) banHint.TrySetResult();
                });
            using var primaryRelay = new Vega.Runtime.PersistenceChangeRelay(primaryDb, primaryBans, primary);
            using var backendRelay = new Vega.Runtime.PersistenceChangeRelay(backendDb, backendBans, backend);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Assert.That((await backendDb.Authorization.CreateGroupAsync("ipc-role", "default", "Server")).Succeeded, Is.True);
            Assert.That(await primaryHint.Task.WaitAsync(deadline.Token), Is.EqualTo(SandboxPersistenceChange.Authorization));
            Assert.That(() => primaryDb.Authorization.TryGetGroup("ipc-role", out _), Is.True.After(3000, 20));

            var created = await primaryDb.Regions.CreateAsync(world, "ipc-zone", 1, 1, 5, 5, 0, null, "Server");
            Assert.That(created.Succeeded, Is.True);
            await regionHint.Task.WaitAsync(deadline.Token);
            Assert.That(() => backendDb.Regions.TrySnapshotRegions(world, out var snapshot) &&
                snapshot.Any(region => region.Id == created.After!.Id), Is.True.After(3000, 20));

            var ban = new GlobalBanCreated(GlobalBanId.New(), new(GlobalBanSubjectKind.PlayerName, "fixture"),
                "fixture", "Server", DateTimeOffset.UtcNow, null, 1);
            Assert.That(await primaryBans.CreateAsync(ban), Is.True);
            await banHint.Task.WaitAsync(deadline.Token);
            Assert.That(backendDb.GlobalBans.SnapshotActive(DateTimeOffset.UtcNow).Any(entry => entry.BanId == ban.BanId), Is.True);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReadOnlyInspectionReturnsOnlyRequestedWorldAndPageWithBoundedLogs()
    {
        var root = Directory.CreateTempSubdirectory("vega-inspection-");
        try
        {
            var world = new WorldId("arena");
            var generation = Guid.NewGuid();
            var descriptor = new SandboxDescriptor(world, "Arena", "template.wld", "arena.wld",
                SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
                SandboxSscMode.Disabled, new HashSet<string>(), 7780, 1, default, "");
            var directory = new DirectoryStub(new(descriptor, SandboxLifecycleState.Ready,
                new("127.0.0.1", 7780), 123, null, null, null, 0, 60, new(0, 0, 0), 0, null, true)
            { InstanceId = generation });
            var logs = new BoundedOperationsLogStore();
            var logger = new StructuredOperationsLogger([logs]);
            using var primary = new SandboxPipeTransport(root.FullName, SandboxBackendLaunchOptions.Parse([]), directory,
                new PluginClusterRegistry(), logger);
            byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(root.FullName, "data", "sandboxes", "control.key")).Trim());
            var launch = new SandboxBackendLaunchOptions(true, world, generation, Path.Combine(root.FullName, "status.json"), key,
                new HashSet<string>(), SandboxSscMode.Disabled, "", []);
            var lifecycle = new RuntimeLifecycleTracker(Stopwatch.GetTimestamp());
            for (int stage = 1; stage <= (int)RuntimeLifecycleStage.NetworkReady; stage++)
                lifecycle.Advance((RuntimeLifecycleStage)stage);
            int worldReads = 0, npcReads = 0;
            OperatorPage[] pages = [
                new("World", () => { worldReads++; return "Arena dimensions 4200x1200"; }, []) { InspectionKind = WorldInspectionKind.World },
                new("NPCs", () => { npcReads++; return "Arena NPCs"; }, []) { InspectionKind = WorldInspectionKind.Npcs }
            ];
            using var reporter = new SandboxBackendReporter(launch, lifecycle, new State(), new Players(), logs, pages);
            using var backend = new SandboxPipeTransport(root.FullName, launch, directory,
                new PluginClusterRegistry(), logger, reporter.Snapshot, inspect: reporter.Inspect);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = reporter.Snapshot();
            Assert.That(worldReads + npcReads, Is.Zero);
            var view = await primary.ReadInspectionAsync(world, generation, new(WorldInspectionKind.World), deadline.Token);
            Assert.That(view?.Text, Is.EqualTo("Arena dimensions 4200x1200"));
            Assert.That(view?.InstanceId, Is.EqualTo(generation));
            Assert.That(worldReads, Is.EqualTo(1));
            Assert.That(npcReads, Is.Zero);
            Assert.That(await primary.ReadInspectionAsync(world, Guid.NewGuid(), new(WorldInspectionKind.World), deadline.Token), Is.Null);
            Assert.That(await primary.ReadInspectionAsync(world, generation, new((WorldInspectionKind)99), deadline.Token), Is.Null);
            Assert.That(await backend.ReadInspectionAsync(world, generation, new(WorldInspectionKind.World), deadline.Token), Is.Null);

            for (int i = 0; i < 500; i++)
                logger.Log(OperationsLogLevel.Information, "fixture", new string('Ж', 4_000));
            logger.Log(OperationsLogLevel.Warning, "fixture", "newest arena log");
            var logView = await primary.ReadInspectionAsync(world, generation,
                new(WorldInspectionKind.Console, new OperationsLogFilter(Source: "fixture", Limit: 2_000)), deadline.Token);
            Assert.That(logView?.Logs, Is.Not.Empty);
            Assert.That(logView!.Logs!.Last().Text, Is.EqualTo("newest arena log"));
            Assert.That(logView.Logs.Count, Is.LessThan(256));
            Assert.That(logView.Logs.All(r => r.Source == "fixture" && r.Text.Length <= 2_048), Is.True);
            var warningOnly = await primary.ReadInspectionAsync(world, generation,
                new(WorldInspectionKind.Console, new OperationsLogFilter(MinimumLevel: OperationsLogLevel.Warning)), deadline.Token);
            Assert.That(warningOnly!.Logs!.Select(l => l.Text), Is.EqualTo(new[] { "newest arena log" }));
            Assert.That(worldReads, Is.EqualTo(1));
            Assert.That(npcReads, Is.Zero);
        }
        finally { root.Delete(true); }
    }

    private sealed class DirectoryStub(SandboxStatus value) : ISandboxDirectory
    {
        public IReadOnlyList<SandboxStatus> Snapshot() => [value];
    }

    private sealed class State : IServerRuntimeStateReader
    {
        public ServerRuntimeStateSnapshot Read() => new("Arena", 8, 7780, true, 60, DateTimeOffset.UtcNow);
    }

    private sealed class Players : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [];
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) { player = null; return false; }
        public bool TryFindExact(string name, out PlayerSnapshot? player) { player = null; return false; }
    }
}
