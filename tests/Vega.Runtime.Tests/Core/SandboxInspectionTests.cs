using System.Diagnostics;
using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Core.Modules;
using Vega.Operations;
using Vega.Operations.Logging;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SandboxInspectionTests
{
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
