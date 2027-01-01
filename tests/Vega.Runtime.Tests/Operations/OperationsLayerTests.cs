using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Bans;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Core.Commands;
using Vega.Contracts.Runtime;
using Vega.Contracts.Regions;
using Vega.Contracts.Moderation;
using Vega.Contracts.Worlds;
using Vega.Operations.Actions;
using Vega.Operations.Logging;
using Vega.Operations.Metrics;
using Vega.Operations.ReadModels;
using Vega.Core.Localization;
using Vega.TerminalUI;
using Vega.Terraria.Operations;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class BoundedOperationsLogStoreTests
{
    [Test]
    public void RetentionIsBoundedAndKeepsNewestRecords()
    {
        var store = new BoundedOperationsLogStore(3);
        var logger = new StructuredOperationsLogger([store]);

        for (int index = 1; index <= 5; index++)
        {
            logger.Log(OperationsLogLevel.Information, "test", $"message {index}");
        }

        IReadOnlyList<OperationsLogRecord> records = store.Query(new OperationsLogFilter());

        Assert.That(records.Select(static record => record.Text), Is.EqualTo(new[]
        {
            "message 3",
            "message 4",
            "message 5"
        }));
    }

    [Test]
    public void QueryFiltersLevelSourceTextAndLimit()
    {
        var store = new BoundedOperationsLogStore(10);
        var logger = new StructuredOperationsLogger([store]);
        logger.Log(OperationsLogLevel.Warning, "network", "slow peer alpha");
        logger.Log(OperationsLogLevel.Error, "network", "failed peer beta");
        logger.Log(OperationsLogLevel.Error, "storage", "failed save beta");

        IReadOnlyList<OperationsLogRecord> records = store.Query(new OperationsLogFilter(
            OperationsLogLevel.Error,
            "network",
            "beta",
            1));

        Assert.That(records.Select(static record => record.Text), Is.EqualTo(new[] { "failed peer beta" }));
    }

    [Test]
    public void ConcurrentWritersCannotExceedCapacity()
    {
        var store = new BoundedOperationsLogStore(64);

        Parallel.For(0, 1_000, index => store.Emit(new OperationsLogRecord(
            index,
            DateTimeOffset.UtcNow,
            OperationsLogLevel.Debug,
            "parallel",
            index.ToString())));

        Assert.That(store.Query(new OperationsLogFilter(Limit: 1_000)), Has.Count.EqualTo(64));
    }

    [Test]
    public void FailingSinkDoesNotBlockIndependentSinks()
    {
        var store = new BoundedOperationsLogStore(4);
        var logger = new StructuredOperationsLogger([new ThrowingSink(), store]);

        logger.Log(OperationsLogLevel.Error, "test", "still recorded");

        Assert.That(store.Query(new OperationsLogFilter()).Single().Text, Is.EqualTo("still recorded"));
    }

    private sealed class ThrowingSink : IOperationsLogSink
    {
        public void Emit(OperationsLogRecord record) => throw new IOException("sink unavailable");
    }
}

[TestFixture]
public sealed class OperationsCommandServiceTests
{
    [Test]
    public async Task CommandsUseTheNormalDispatcherAuthorizationBoundary()
    {
        var handler = new RecordingCommandHandler();
        var localization = new LocalizationService("en-US");
        var service = new OperationsCommandService(
            new CommandDispatcher([handler]),
            localization,
            localization,
            new WorldId("arena"));

        OperationsActionResult result = await service.ExecuteAsync("/operate now");

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Messages, Is.EqualTo(new[] { "operation now" }));
            Assert.That(handler.SawServerPrincipal, Is.True);
            Assert.That(handler.SawPermission, Is.True);
            Assert.That(handler.World, Is.EqualTo(new WorldId("arena")));
        });
    }

    private sealed class RecordingCommandHandler : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new(
            "operate",
            Array.Empty<string>(),
            ["vega.operations"]);

        public bool SawServerPrincipal { get; private set; }

        public bool SawPermission { get; private set; }
        public WorldId World { get; private set; }

        public ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken)
        {
            SawServerPrincipal = invocation.Principal.IsServer;
            SawPermission = invocation.Principal.HasPermission("vega.operations");
            World = invocation.WorldId;
            return ValueTask.FromResult(CommandExecutionResult.WithMessages(
                MessageDescriptor.Success("operation.done", invocation.Arguments[0])
                    .WithDefaultText("operation {0}")));
        }
    }
}

[TestFixture]
public sealed class OperationsReadModelTests
{
    [Test]
    public void SnapshotCombinesImmutablePlayersModulesLogsAndCheapMetrics()
    {
        var lifecycle = new FakeLifecycle(RuntimeLifecycleStage.NetworkReady, TimeSpan.FromMinutes(2));
        var player = new PlayerSnapshot(
            new PlayerId(4),
            "VegaPlayer",
            false,
            100,
            100,
            20,
            20,
            new PlayerPosition(10, 20),
            false,
            1)
        {
            RemoteEndpoint = "203.0.113.8:7777",
            Connection = new ConnectionMetadataSnapshot(
                new ConnectionId(4),
                "203.0.113.8:7777",
                "203.0.113.8:7777",
                ConnectionForwardingProvenance.Direct,
                new ClientPlatformInfo(ClientPlatformKind.Pc, 233),
                "755a3c87-6f2b-4ec9-aed4-b8eeaf855c81",
                ConnectionLoginPhase.FullyConnected)
        };
        var playerDirectory = new MutablePlayerDirectory([player]);
        var modules = new StaticModuleOperationsCatalog([
            new ModuleOperationsSnapshot(
                "healthy",
                "1.0",
                ModuleLoadState.Loaded,
                Array.Empty<string>(),
                TimeSpan.FromMilliseconds(2)),
            new ModuleOperationsSnapshot(
                "optional",
                "1.0",
                ModuleLoadState.Degraded,
                ["external"],
                TimeSpan.FromMilliseconds(3),
                "offline")
        ]);
        var logs = new BoundedOperationsLogStore(5);
        logs.Emit(new OperationsLogRecord(
            1,
            DateTimeOffset.UtcNow,
            OperationsLogLevel.Information,
            "test",
            "ready"));
        bool visible = false;
        var bans = new FixedBans();
        var provider = new OperationsSnapshotProvider(
            "Vega",
            "6.0",
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2),
            lifecycle,
            playerDirectory,
            new FixedServerState(),
            modules,
            logs,
            new FixedRuntimeMetrics(),
            new FixedNetworkMetrics(),
            regions: new FixedRegions(),
            bans: bans,
            mutes: new FixedMutes()) { IncludeModeration = () => visible };

        var hidden = provider.Capture();
        Assert.That(hidden.Bans, Is.Empty);
        Assert.That(hidden.Mutes, Is.Empty);
        Assert.That(bans.Reads, Is.Zero);
        visible = true;
        OperationsSnapshot snapshot = provider.Capture();
        OperationsSnapshot sensitive = provider.Capture(
            exposure: OperationsSnapshotExposure.Sensitive);
        Assert.That(bans.Reads, Is.EqualTo(2));
        playerDirectory.Players.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Server.LifecycleStage, Is.EqualTo(RuntimeLifecycleStage.NetworkReady));
            Assert.That(snapshot.Server.WorldName, Is.EqualTo("Test World"));
            Assert.That(snapshot.Server.OnlinePlayers, Is.EqualTo(1));
            Assert.That(snapshot.Server.TickRate.AverageOneMinute, Is.EqualTo(59));
            Assert.That(snapshot.Server.Warnings.Single(), Does.Contain("optional"));
            Assert.That(snapshot.Players.Single().Name, Is.EqualTo("VegaPlayer"));
            Assert.That(snapshot.Players.Single().RemoteEndpoint, Is.Null);
            Assert.That(snapshot.Players.Single().Connection?.ClientUuid, Is.Null);
            Assert.That(sensitive.Players.Single().RemoteEndpoint, Is.EqualTo("203.0.113.8:7777"));
            Assert.That(sensitive.Players.Single().Connection?.ClientUuid, Is.Not.Null);
            Assert.That(snapshot.Modules, Has.Count.EqualTo(2));
            Assert.That(snapshot.Logs.Single().Text, Is.EqualTo("ready"));
            Assert.That(snapshot.Runtime.ManagedMemoryBytes, Is.EqualTo(200));
            Assert.That(snapshot.Network.InboundPackets, Is.EqualTo(7));
            Assert.That(snapshot.Regions, Has.Count.EqualTo(1));
            Assert.That(snapshot.Regions[0].Name, Is.EqualTo("spawn"));
            Assert.That(snapshot.Regions[0].Members, Does.Contain("alice"));
            Assert.That(snapshot.Bans.Single().Subject.Value, Is.EqualTo("<redacted>"));
            Assert.That(sensitive.Bans.Single().Subject.Value, Is.EqualTo("203.0.113.8"));
            Assert.That(snapshot.Mutes.Single().SubjectValue, Is.EqualTo("Alice"));
        });
    }

    [Test]
    public void WorldCleanupStatusIsSurfacedAndFailuresBecomeWarnings()
    {
        var lifecycle = new FakeLifecycle(RuntimeLifecycleStage.NetworkReady, TimeSpan.Zero);
        var provider = new OperationsSnapshotProvider(
            "Vega",
            "6.0",
            DateTimeOffset.UtcNow,
            lifecycle,
            new MutablePlayerDirectory([]),
            new FixedServerState(),
            new StaticModuleOperationsCatalog([]),
            new BoundedOperationsLogStore(5),
            new FixedRuntimeMetrics(),
            new FixedNetworkMetrics(),
            worldCleanup: new FixedWorldCleanupStatus(),
            localWorldId: new WorldId("arena"));

        OperationsSnapshot snapshot = provider.Capture();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.WorldCleanup.Enabled, Is.True);
            Assert.That(snapshot.WorldCleanup.State, Is.EqualTo(WorldCleanupRunState.Failed));
            Assert.That(snapshot.WorldCleanup.Detail, Is.EqualTo("auto_world_cleaner.failed"));
            Assert.That(snapshot.Server.Warnings, Has.Some.Contains("AutoWorldCleaner failed"));
            Assert.That(snapshot.WorldContexts.Single().Id, Is.EqualTo(new WorldId("arena")));
            Assert.That(snapshot.WorldContexts.Single().Kind, Is.EqualTo(WorldContextKind.Sandbox));
        });
    }

    [Test]
    public void NetworkCountersAreAtomicSnapshots()
    {
        var metrics = new NetworkMetricsCounter();
        metrics.RecordInbound(10);
        metrics.RecordInbound(20);
        metrics.RecordOutbound(30);
        metrics.RecordSecurityDecision(PacketProcessingDecision.Reject("packet.invalid_payload"));
        metrics.RecordSecurityDecision(PacketProcessingDecision.Violation("packet.player_identity_mismatch"));
        metrics.RecordSecurityDecision(PacketProcessingDecision.Violation("packet.player_identity_mismatch"));

        NetworkMetricsSnapshot snapshot = metrics.Read();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.InboundPackets, Is.EqualTo(2));
            Assert.That(snapshot.InboundBytes, Is.EqualTo(30));
            Assert.That(snapshot.OutboundPackets, Is.EqualTo(1));
            Assert.That(snapshot.OutboundBytes, Is.EqualTo(30));
            Assert.That(snapshot.RejectedInboundPackets, Is.EqualTo(1));
            Assert.That(snapshot.SecurityViolations, Is.EqualTo(2));
            Assert.That(snapshot.SecurityRuleCounts["packet.player_identity_mismatch"], Is.EqualTo(2));
        });
    }

    [Test]
    public void OutboundCountersPreserveEveryPacketWithConcurrentSenders()
    {
        var metrics = new NetworkMetricsCounter();
        const int writers = 8, packets = 20000;
        metrics.RecordOutbound(7);
        Parallel.For(0, writers, writer =>
        {
            for (int i = 0; i < packets; i++) metrics.RecordOutbound(writer + 1);
        });
        var snapshot = metrics.Read();
        Assert.That(snapshot.OutboundPackets, Is.EqualTo(1L + writers * packets));
        Assert.That(snapshot.OutboundBytes, Is.EqualTo(7L + (long)packets * writers * (writers + 1) / 2));
        metrics.RecordOutbound(11);
        Assert.That(metrics.Read().OutboundBytes, Is.EqualTo(snapshot.OutboundBytes + 11));
    }

    [Test]
    public void SecurityRuleCountersStayBounded()
    {
        var metrics = new NetworkMetricsCounter();
        for (int index = 0; index < 70; index++)
        {
            metrics.RecordSecurityDecision(PacketProcessingDecision.Violation($"packet.rule.{index}"));
        }

        NetworkMetricsSnapshot snapshot = metrics.Read();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.SecurityRuleCounts, Has.Count.EqualTo(64));
            Assert.That(snapshot.SecurityRuleCounts["other"], Is.EqualTo(7));
        });
    }

    private sealed class FakeLifecycle(RuntimeLifecycleStage stage, TimeSpan elapsed) : IRuntimeLifecycle
    {
        public RuntimeLifecycleStage CurrentStage => stage;

        public TimeSpan Elapsed => elapsed;

        public event Action<RuntimeLifecycleTransition>? Transitioned
        {
            add { }
            remove { }
        }
    }

    private sealed class MutablePlayerDirectory(List<PlayerSnapshot> players) : IPlayerDirectory
    {
        public List<PlayerSnapshot> Players { get; } = players;

        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Players;

        public bool TryGet(PlayerId id, out PlayerSnapshot? player)
        {
            player = Players.FirstOrDefault(candidate => candidate.Id == id);
            return player is not null;
        }

        public bool TryFindExact(string name, out PlayerSnapshot? player)
        {
            player = Players.FirstOrDefault(candidate => candidate.Name == name);
            return player is not null;
        }
    }

    private sealed class FixedServerState : IServerRuntimeStateReader
    {
        public ServerRuntimeStateSnapshot Read()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ServerRuntimeStateSnapshot(
                "Test World",
                16,
                7777,
                true,
                60,
                now)
            {
                TickRate = new TickRateStatisticsSnapshot(
                    60,
                    59,
                    50,
                    now.AddSeconds(-30),
                    60,
                    now,
                    60,
                    16.5,
                    18,
                    20)
            };
        }
    }

    private sealed class FixedRuntimeMetrics : IRuntimeMetricsReader
    {
        public RuntimeMetricsSnapshot Read() => new(
            new HostMetricsSnapshot(100, 1_000, TimeSpan.FromSeconds(1), "test", 4, "host"),
            200,
            300,
            10,
            400,
            1,
            2,
            3,
            8,
            16,
            DateTimeOffset.UtcNow);
    }

    private sealed class FixedNetworkMetrics : INetworkMetricsReader
    {
        public NetworkMetricsSnapshot Read() => new(7, 70, 8, 80, DateTimeOffset.UtcNow);
    }

    private sealed class FixedWorldCleanupStatus : IWorldCleanupStatusReader
    {
        public WorldCleanupStatusSnapshot Read() => new(
            WorldId.Primary,
            true,
            WorldCleanupRunState.Failed,
            DateTimeOffset.UtcNow.AddSeconds(-1),
            DateTimeOffset.UtcNow,
            0,
            0,
            "auto_world_cleaner.failed");
    }

    private sealed class FixedRegions : IRegionService
    {
        private static readonly RegionSnapshot Spawn = new(7, "spawn", 10, 20, 30, 40, "owner")
        {
            Priority = 5,
            Members = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "alice" },
            Groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "builder" },
            Flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["build"] = false },
            Revision = 3
        };

        public IReadOnlyList<RegionSnapshot> SnapshotRegions() => [Spawn];
        public RegionSnapshot? FindTopRegion(int tileX, int tileY) => Spawn.Contains(tileX, tileY) ? Spawn : null;
        public IReadOnlyList<RegionSnapshot> SnapshotRegions(WorldId worldId) => worldId == WorldId.Primary ? [Spawn] : [];
        public RegionSnapshot? FindTopRegion(WorldId worldId, int tileX, int tileY) => worldId == WorldId.Primary && Spawn.Contains(tileX, tileY) ? Spawn : null;
        public ValueTask<RegionMutationResult> CreateAsync(WorldId worldId, string name, int x, int y, int width, int height, int priority, string? owner, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> DeleteAsync(WorldId worldId, string name, long expectedRevision, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> UpdateAsync(WorldId worldId, string name, RegionUpdate update, long expectedRevision, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> SetAccessAsync(WorldId worldId, string name, RegionAccessKind kind, string subject, bool enabled, long expectedRevision, string actor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FixedBans : IBanService
    {
        private static readonly BanSnapshot Active = new(
            GlobalBanId.New(),
            new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "203.0.113.8"),
            "test",
            "Server",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(1),
            1);

        public bool TryNormalizeSubject(GlobalBanSubject subject, out GlobalBanSubject? normalized, out string? error) { normalized = subject; error = null; return true; }
        public ValueTask<bool> CreateAsync(GlobalBanCreated created, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> RevokeAsync(GlobalBanRevoked revoked, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<BanSnapshot?> FindActiveBanAsync(BanIdentity identity, CancellationToken cancellationToken = default) => ValueTask.FromResult<BanSnapshot?>(Active);
        public BanSnapshot? FindTicket(long number) => null;
        public int Reads { get; private set; }
        public IReadOnlyList<BanSnapshot> SnapshotActive(DateTimeOffset now) { Reads++; return [Active]; }
    }

    private sealed class FixedMutes : IMuteService
    {
        private static readonly MuteSnapshot Active = new(
            MuteId.New(), MuteSubjectKind.Account, "Alice", "test", "Server",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), 1);

        public IReadOnlyList<MuteSnapshot> SnapshotActive(DateTimeOffset now) => [Active];
        public MuteSnapshot? FindActive(string playerName, string? accountName, DateTimeOffset now) => Active;
        public ValueTask<MuteMutationResult> CreateAsync(MuteSnapshot mute, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<MuteMutationResult> RevokeAsync(MuteId muteId, long expectedRevision, string actor, DateTimeOffset revokedAt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

[TestFixture]
public sealed class TickRateMonitorTests
{
    [Test]
    public void GameThreadCpuUsesOnlyTheCurrentThreadAndResetsItsBaseline()
    {
        var time = new ManualTimeProvider();
        long cpu = 100_000_000;
        var monitor = new TickRateMonitor(time, readThreadCpu: () => cpu);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(monitor.RecordTick().GameThreadCpuPercent, Is.Null);
        cpu += 250_000_000;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(monitor.RecordTick().GameThreadCpuPercent, Is.EqualTo(25d));
        monitor.Reset();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(monitor.RecordTick().GameThreadCpuPercent, Is.Null);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Assert.That(ThreadCpuClock.TryGetTimestampNanoseconds(out long before), Is.True);
            Thread.SpinWait(100_000);
            Assert.That(ThreadCpuClock.TryGetTimestampNanoseconds(out long after), Is.True);
            Assert.That(after, Is.GreaterThanOrEqualTo(before));
        }
    }

    [Test]
    public void UnchangedOperationsStateRetainsPublishedRecordUntilStatisticsOrReadinessChange()
    {
        using var state = new TerrariaOperationsState();
        TickRateStatisticsSnapshot stats = TickRateStatisticsSnapshot.Empty;
        state.PublishIfChanged("world", 16, 7777, false, stats);
        var first = state.Read();
        state.PublishIfChanged("world", 16, 7777, false, stats);
        Assert.That(state.Read(), Is.SameAs(first));
        state.PublishIfChanged("world", 16, 7777, true, stats);
        var ready = state.Read();
        Assert.That(ready.IsWorldReady, Is.True);
        Assert.That(first.IsWorldReady, Is.False);
        var next = stats with { Current = 60, SampleCount = 1 };
        state.PublishIfChanged("world", 16, 7777, true, next);
        Assert.That(state.Read().TicksPerSecond, Is.EqualTo(60));
        Assert.That(state.Read(), Is.Not.SameAs(ready));
    }

    [Test]
    public void MonitorPublishesBoundedOneMinuteAverageAndLifetimeExtremes()
    {
        var time = new ManualTimeProvider();
        var monitor = new TickRateMonitor(time);

        TickRateStatisticsSnapshot first = Sample(monitor, time, 60);
        TickRateStatisticsSnapshot second = Sample(monitor, time, 30);

        Assert.Multiple(() =>
        {
            Assert.That(first.Current, Is.EqualTo(60).Within(0.001));
            Assert.That(second.Current, Is.EqualTo(30).Within(0.001));
            Assert.That(second.AverageOneMinute, Is.EqualTo(45).Within(0.001));
            Assert.That(second.Minimum, Is.EqualTo(30).Within(0.001));
            Assert.That(second.Maximum, Is.EqualTo(60).Within(0.001));
            Assert.That(second.MinimumAt, Is.EqualTo(time.GetUtcNow()));
            Assert.That(second.SampleCount, Is.EqualTo(2));
        });

        for (int index = 0; index < 65; index++)
        {
            Sample(monitor, time, 50);
        }

        TickRateStatisticsSnapshot bounded = Sample(monitor, time, 40);
        Assert.Multiple(() =>
        {
            Assert.That(bounded.SampleCount, Is.EqualTo(TickRateMonitor.OneMinuteSampleCapacity));
            Assert.That(bounded.AverageOneMinute, Is.EqualTo((59 * 50 + 40) / 60d).Within(0.001));
            Assert.That(bounded.Minimum, Is.EqualTo(30).Within(0.001));
            Assert.That(bounded.Maximum, Is.EqualTo(60).Within(0.001));
        });
    }

    [Test]
    public void ResetClearsHistoryAndRestartsTheSamplingWindow()
    {
        var time = new ManualTimeProvider();
        var monitor = new TickRateMonitor(time);
        Sample(monitor, time, 60);

        monitor.Reset();
        time.Advance(TimeSpan.FromSeconds(1));
        TickRateStatisticsSnapshot snapshot = monitor.RecordTick();

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Current, Is.EqualTo(1).Within(0.001));
            Assert.That(snapshot.Minimum, Is.EqualTo(1).Within(0.001));
            Assert.That(snapshot.Maximum, Is.EqualTo(1).Within(0.001));
            Assert.That(snapshot.SampleCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void TickDurationPercentilesAreComputedFromBoundedIntervals()
    {
        var time = new ManualTimeProvider();
        var monitor = new TickRateMonitor(time, TimeSpan.FromMilliseconds(5_050));

        monitor.RecordTick();
        for (int index = 1; index <= 100; index++)
        {
            time.Advance(TimeSpan.FromMilliseconds(index));
            monitor.RecordCompletedTick(TimeSpan.FromMilliseconds(index == 100 ? 50 : 2));
            monitor.RecordTick();
        }

        TickRateStatisticsSnapshot snapshot = monitor.RecordTick();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.TickDurationP50Milliseconds, Is.EqualTo(50).Within(0.001));
            Assert.That(snapshot.TickDurationP95Milliseconds, Is.EqualTo(95).Within(0.001));
            Assert.That(snapshot.TickDurationP99Milliseconds, Is.EqualTo(99).Within(0.001));
            Assert.That(snapshot.TickIntervalMaximumMilliseconds, Is.EqualTo(100).Within(0.001));
            Assert.That(snapshot.NativeTickWorkSampleCount, Is.EqualTo(100));
            Assert.That(snapshot.NativeTickWorkP99Milliseconds, Is.EqualTo(2).Within(0.001));
            Assert.That(snapshot.NativeTickWorkMaximumMilliseconds, Is.EqualTo(50).Within(0.001));
            Assert.That(snapshot.NativeTickWorkOverrunCount, Is.EqualTo(1));
        });
    }

    private static TickRateStatisticsSnapshot Sample(
        TickRateMonitor monitor,
        ManualTimeProvider time,
        int ticks)
    {
        for (int index = 0; index < ticks - 1; index++)
        {
            monitor.RecordTick();
        }

        time.Advance(TimeSpan.FromSeconds(1));
        return monitor.RecordTick();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;
        private DateTimeOffset utcNow = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => timestamp;

        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
            utcNow += duration;
        }
    }
}

[TestFixture]
public sealed class TerminalUiLayoutTests
{
    [TestCase("fR-fr", "fr-FR")]
    [TestCase("unavailable", null)]
    [TestCase(null, null)]
    public void SavedInterfaceLanguageUsesSupportedCultureOrServerDefault(string? saved, string? expected)
    {
        var layout = TerminalUiLayoutOptions.Default with { Language = saved };
        Assert.That(TerminalUiLayoutOptions.Normalize(layout).Language, Is.EqualTo(expected));
    }

    [Test]
    public void LayoutNormalizationRestoresMissingWindowsAndBoundsUnsafeValues()
    {
        var candidate = new TerminalUiLayoutOptions(
            1,
            10_000,
            new Dictionary<string, TerminalUiPanelLayout>
            {
                ["OVERVIEW"] = new(true, -10, 200, 1, 500)
            });

        TerminalUiLayoutOptions normalized = TerminalUiLayoutOptions.Normalize(candidate);

        Assert.Multiple(() =>
        {
            Assert.That(normalized.RefreshIntervalMilliseconds, Is.EqualTo(250));
            Assert.That(normalized.HistorySamples, Is.EqualTo(600));
            Assert.That(normalized.Windows, Has.Count.EqualTo(TerminalUiLayoutOptions.WindowNames.Count));
            Assert.That(normalized.GetWindow(TerminalUiLayoutOptions.Overview), Is.EqualTo(new TerminalUiPanelLayout(true, 0, 95, 15, 100)));
            Assert.That(normalized.GetWindow(TerminalUiLayoutOptions.Logs).Visible, Is.True);
        });
    }

    [Test]
    public void MetricHistoryCalculatesRatesAndKeepsBoundedNewestSamples()
    {
        var history = new OperationsMetricHistory(20);
        DateTimeOffset started = DateTimeOffset.UtcNow;

        for (int index = 0; index < 25; index++)
        {
            history.Add(CreateSnapshot(index, started.AddSeconds(index)));
        }

        var repeated = history.Add(CreateSnapshot(24, started.AddSeconds(24)));
        OperationsMetricSample latest = history.Samples[^1];
        Assert.That(repeated, Is.SameAs(latest));
        Assert.Multiple(() =>
        {
            Assert.That(history.Samples, Has.Count.EqualTo(20));
            Assert.That(history.Samples[0].TicksPerSecond, Is.EqualTo(5));
            Assert.That(latest.CpuPercent, Is.EqualTo(25).Within(0.001));
            Assert.That(latest.InboundKiBPerSecond, Is.EqualTo(1).Within(0.001));
            Assert.That(latest.OutboundKiBPerSecond, Is.EqualTo(2).Within(0.001));
            Assert.That(latest.InboundPacketsPerSecond, Is.EqualTo(10));
            Assert.That(latest.OutboundPacketsPerSecond, Is.EqualTo(20));
        });

        var active = CreateSnapshot(24, started.AddSeconds(24));
        var idle = active with { Server = active.Server with { OnlinePlayers = 0 } };
        Assert.That(history.Add(idle).TicksPerSecond, Is.Null);
        Assert.That(history.Add(active).TicksPerSecond, Is.EqualTo(24));
    }

    private static OperationsSnapshot CreateSnapshot(int index, DateTimeOffset sampledAt)
    {
        var server = new ServerDashboardSnapshot(
            "Vega",
            "1.0",
            sampledAt,
            TimeSpan.FromSeconds(index),
            RuntimeLifecycleStage.NetworkReady,
            "World",
            true,
            true,
            1,
            16,
            7777,
            index,
            Array.Empty<string>());
        var runtime = new RuntimeMetricsSnapshot(
            new HostMetricsSnapshot(
                index * 1024 * 1024,
                0,
                TimeSpan.FromSeconds(index * 0.5),
                "test",
                2,
                "host"),
            0,
            index * 512 * 1024,
            0,
            0,
            0,
            0,
            0,
            1,
            1,
            sampledAt);

        return new OperationsSnapshot(
            server,
            Array.Empty<PlayerSnapshot>(),
            Array.Empty<ModuleOperationsSnapshot>(),
            Array.Empty<OperationsLogRecord>(),
            runtime,
            new NetworkMetricsSnapshot(index * 10, index * 1024, index * 20, index * 2048, sampledAt));
    }
}

[TestFixture]
public sealed class TerminalOperationsTests
{
    [TestCase("tui", OperationsUiMode.Terminal)]
    [TestCase("plain", OperationsUiMode.Plain)]
    [TestCase("headless", OperationsUiMode.Headless)]
    public void ExplicitModesAreParsedAndNotForwardedToTerraria(
        string mode,
        OperationsUiMode expected)
    {
        OperationsUiOptions options = OperationsUiModeParser.Parse([
            "-world",
            "world.wld",
            $"--vega-ui={mode}"
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(options.EffectiveMode, Is.EqualTo(expected));
            Assert.That(options.ServerArguments, Is.EqualTo(new[] { "-world", "world.wld" }));
        });
    }

    [Test]
    public async Task PauseFollowAndLogFiltersAreViewModelStateOnly()
    {
        var provider = new RecordingSnapshotProvider(CreateSnapshot());
        var commands = new RecordingOperationsCommands();
        var viewModel = new OperationsDashboardViewModel(provider, commands);

        viewModel.Refresh();
        Assert.That(provider.LastFilter?.MinimumLevel, Is.EqualTo(OperationsLogLevel.Information));
        await viewModel.ExecutePaletteAsync(":pause");
        viewModel.Refresh();
        await viewModel.ExecutePaletteAsync(":level warning");
        viewModel.Refresh();
        string commandResult = await viewModel.ExecutePaletteAsync("serverinfo");
        await viewModel.ExecutePaletteAsync(":follow");
        string rendered = viewModel.Render();

        Assert.Multiple(() =>
        {
            Assert.That(provider.CaptureCount, Is.EqualTo(3));
            Assert.That(provider.LastFilter?.MinimumLevel, Is.EqualTo(OperationsLogLevel.Warning));
            Assert.That(commands.LastCommand, Is.EqualTo("serverinfo"));
            Assert.That(commandResult, Does.StartWith("Success:"));
            Assert.That(rendered, Does.Contain("SERVER"));
            Assert.That(rendered, Does.Contain("PLAYERS"));
            Assert.That(rendered, Does.Contain("MODULES"));
            Assert.That(rendered, Does.Contain("LOGS FOLLOW"));
        });
    }

    [Test]
    public async Task UnknownVegaCommandsAreForwardedToTheNativeConsoleQueue()
    {
        var fallback = new RecordingUnhandledCommandSink();
        var viewModel = new OperationsDashboardViewModel(
            new RecordingSnapshotProvider(CreateSnapshot()),
            new RecordingOperationsCommands
            {
                Result = new OperationsActionResult(
                    CommandExecutionStatus.Failed,
                    "command.not_found",
                    ["Unknown command."])
            },
            fallback);

        string result = await viewModel.ExecutePaletteAsync("save");

        Assert.Multiple(() =>
        {
            Assert.That(fallback.LastCommand, Is.EqualTo("save"));
            Assert.That(result, Is.EqualTo("Submitted to the Terraria server console."));
        });
    }

    [TestCase(OperationsUiMode.Plain)]
    [TestCase(OperationsUiMode.Headless)]
    public void NonInteractiveModesNeverInitializeTerminalUi(OperationsUiMode mode)
    {
        var logger = new StructuredOperationsLogger([new BoundedOperationsLogStore(4)]);
        using var host = new TerminalUiHost(
            new RecordingSnapshotProvider(CreateSnapshot()),
            new RecordingOperationsCommands(),
            logger);

        Assert.That(host.TryStart(mode), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TerminalModeWaitsForWorldSelectionBeforeTakingConsoleInput(bool worldSelectedAtLaunch)
    {
        var lifecycle = new MutableLifecycle();
        int startCount = 0;
        using var gate = new TerminalUiReadinessGate(
            lifecycle,
            OperationsUiMode.Terminal,
            worldSelectedAtLaunch,
            _ =>
            {
                startCount++;
                return true;
            });

        Assert.That(startCount, Is.Zero, "Terraria must retain stdin through world selection.");

        lifecycle.Advance(RuntimeLifecycleStage.WorldLoading);
        Assert.That(startCount, Is.EqualTo(worldSelectedAtLaunch ? 1 : 0), "Generating from the menu still requires native console input.");

        lifecycle.Advance(RuntimeLifecycleStage.WorldReady);
        lifecycle.Advance(RuntimeLifecycleStage.NetworkReady);
        lifecycle.Advance(RuntimeLifecycleStage.FullyWarmed);

        Assert.That(startCount, Is.EqualTo(1));
    }

    [TestCase(OperationsUiMode.Terminal, true)]
    [TestCase(OperationsUiMode.Plain, false)]
    [TestCase(OperationsUiMode.Headless, false)]
    public async Task FirstDedicatedReadUsesTheSelectedInputOwner(OperationsUiMode mode, bool expectsUi)
    {
        var lifecycle = new MutableLifecycle();
        int starts = 0;
        using var gate = new TerminalUiReadinessGate(lifecycle, mode, false, _ => { starts++; return true; });
        using var progress = new TerrariaStartupProgress();
        progress.DedicatedInputStarting += gate.OnDedicatedInputStarting;
        progress.Attach(() => starts != 0);

        lifecycle.Advance(RuntimeLifecycleStage.WorldLoading);
        Assert.That(starts, Is.Zero);
        HookEvents.Terraria.Main.InvokestartDedInput(null, static () => { });
        await progress.SubmitAsync("save");
        var read = HookEvents.Terraria.Main.InvokeReadLineInput(null, static () => "native");
        Assert.That(read.ContinueExecution, Is.EqualTo(!expectsUi));
        if (expectsUi) Assert.That(read.HookReturnValue, Is.EqualTo("save"));
        lifecycle.Advance(RuntimeLifecycleStage.WorldReady);
        Assert.That(starts, Is.EqualTo(expectsUi ? 1 : 0));
    }

    [Test]
    public void TerminalModeStartsImmediatelyWhenRuntimeIsAlreadyReady()
    {
        var lifecycle = new MutableLifecycle(RuntimeLifecycleStage.NetworkReady);
        int startCount = 0;

        using var gate = new TerminalUiReadinessGate(
            lifecycle,
            OperationsUiMode.Terminal,
            worldSelectedAtLaunch: false,
            _ =>
            {
                startCount++;
                return true;
            });

        Assert.That(startCount, Is.EqualTo(1));
    }

    private static OperationsSnapshot CreateSnapshot()
    {
        var server = new ServerDashboardSnapshot(
            "Vega",
            "6.0",
            DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(1),
            RuntimeLifecycleStage.NetworkReady,
            "World",
            true,
            true,
            0,
            16,
            7777,
            60,
            Array.Empty<string>());
        var runtime = new RuntimeMetricsSnapshot(
            new HostMetricsSnapshot(1, 2, TimeSpan.Zero, "test", 1, "host"),
            3,
            4,
            0,
            5,
            0,
            0,
            0,
            1,
            1,
            DateTimeOffset.UtcNow);

        return new OperationsSnapshot(
            server,
            Array.Empty<PlayerSnapshot>(),
            [new ModuleOperationsSnapshot("Vega", "1", ModuleLoadState.Loaded, Array.Empty<string>(), TimeSpan.Zero)],
            Array.Empty<OperationsLogRecord>(),
            runtime,
            new NetworkMetricsSnapshot(0, 0, 0, 0, DateTimeOffset.UtcNow));
    }

    private sealed class RecordingSnapshotProvider(OperationsSnapshot snapshot) : IOperationsSnapshotProvider
    {
        public int CaptureCount { get; private set; }

        public OperationsLogFilter? LastFilter { get; private set; }

        public OperationsSnapshot Capture(
            OperationsLogFilter? logFilter = null,
            OperationsSnapshotExposure exposure = OperationsSnapshotExposure.Redacted)
        {
            CaptureCount++;
            LastFilter = logFilter;
            return snapshot;
        }
    }

    private sealed class RecordingOperationsCommands : IOperationsCommandService
    {
        public string? LastCommand { get; private set; }

        public OperationsActionResult Result { get; init; } = new(
            CommandExecutionStatus.Success,
            null,
            ["done"]);

        public ValueTask<OperationsActionResult> ExecuteAsync(
            string commandText,
            CancellationToken cancellationToken = default)
        {
            LastCommand = commandText;
            return ValueTask.FromResult(Result);
        }
    }

    private sealed class RecordingUnhandledCommandSink : IUnhandledOperationsCommandSink
    {
        public string? LastCommand { get; private set; }

        public ValueTask SubmitAsync(string commandText, CancellationToken cancellationToken = default)
        {
            LastCommand = commandText;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MutableLifecycle(
        RuntimeLifecycleStage initialStage = RuntimeLifecycleStage.ProcessStart) : IRuntimeLifecycle
    {
        public RuntimeLifecycleStage CurrentStage { get; private set; } = initialStage;

        public TimeSpan Elapsed => TimeSpan.Zero;

        public event Action<RuntimeLifecycleTransition>? Transitioned;

        public void Advance(RuntimeLifecycleStage stage)
        {
            CurrentStage = stage;
            Transitioned?.Invoke(new RuntimeLifecycleTransition(stage, TimeSpan.Zero, TimeSpan.Zero));
        }
    }
}

[TestFixture]
[NonParallelizable]
public sealed class TerrariaStartupProgressTests
{
    [Test]
    public void StatusTextIsExposedAsNormalizedProgress()
    {
        using var progress = new TerrariaStartupProgress();
        progress.Attach(static () => false);

        HookEvents.Terraria.Main.Invokeset_statusText(
            null,
            static _ => { },
            "Loading world data: 42.5%");

        StartupProgressSnapshot snapshot = progress.Read();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Activity, Is.EqualTo("Loading world data"));
            Assert.That(snapshot.Fraction, Is.EqualTo(0.425d).Within(0.0001d));
            Assert.That(snapshot.RawText, Is.EqualTo("Loading world data: 42.5%"));
        });
    }

    [Test]
    public async Task ActiveTerminalUiRoutesNativeCommandsWithoutCompetingForConsoleInput()
    {
        using var progress = new TerrariaStartupProgress();
        progress.Attach(static () => true);
        await progress.SubmitAsync("save");

        HookEvents.Terraria.Main.ReadLineInputEventArgs eventArgs =
            HookEvents.Terraria.Main.InvokeReadLineInput(null, static () => throw new AssertionException("Native Console.ReadLine must not run."));

        Assert.Multiple(() =>
        {
            Assert.That(eventArgs.ContinueExecution, Is.False);
            Assert.That(eventArgs.HookReturnValue, Is.EqualTo("save"));
        });
    }

    [Test]
    public void NativeConnectionNoiseIsExcludedWithoutHidingJoinsBootReasonsOrErrors()
    {
        const string connecting = "127.0.0.1:45123 is connecting...";
        const string lost = "[::1]:45123 lost connection...";
        const string boot = "127.0.0.1:12345 was booted: lost connection...";
        const string chat = "Sam: 127.0.0.1:45123 lost connection...";
        const string percent = "Loading world data: 38%";
        var store = new BoundedOperationsLogStore();
        var saved = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            using var progress = new TerrariaStartupProgress(new StructuredOperationsLogger([store]));
            progress.Attach(static () => false);
            progress.ObserveConsole();
            Console.WriteLine(connecting);
            Console.WriteLine(lost);
            Console.WriteLine("Sam has joined.");
            HookEvents.Terraria.Main.Invokeset_statusText(null, static _ => { }, percent);
            Console.Write("\u001b[?1049h");
            Console.WriteLine(percent);
            Console.WriteLine(": ");
            string previous = global::Terraria.Main.oldStatusText;
            try
            {
                global::Terraria.Main.oldStatusText = "Saving world data: 92%";
                HookEvents.Terraria.Main.Invokeset_statusText(null, static _ => { }, "Saving world data: 100%");
                Console.WriteLine(": Saving world data: 92%");
                Console.WriteLine("Saving world data: 100%");
                Console.WriteLine("Quest: 38%");
            }
            finally { global::Terraria.Main.oldStatusText = previous; }
            progress.AcquireConsoleOwnership(-1);
            Console.WriteLine(connecting);
            Console.Write("[::1]:45123 ");
            Console.WriteLine("lost connection...");
            Console.WriteLine(boot);
            Console.WriteLine(chat);
            Console.WriteLine("Sam has left.");
            Console.Error.WriteLine(lost);
            Assert.That(progress.Read().Fraction, Is.EqualTo(1d));
        }
        finally { Console.SetOut(saved); }

        Assert.That(output.ToString(), Does.Contain(percent).And.Contain("Sam has joined.")
            .And.Not.Contain(connecting).And.Not.Contain(lost));
        Assert.That(store.Query(new()).Select(r => r.Text),
            Is.EqualTo(new[] { "Sam has joined.", "Saving world data: 100%", "Quest: 38%", boot, chat, "Sam has left.", lost }));
    }

    [Test]
    public void TerminalConsoleOwnershipCapturesNativeOutputInBoundedOperationsLogs()
    {
        var store = new BoundedOperationsLogStore(8);
        var logger = new StructuredOperationsLogger([store]);
        using var progress = new TerrariaStartupProgress(logger);
        progress.AcquireConsoleOwnership(uiThreadId: -1);
        try
        {
            Console.Out.Write("Native ");
            Console.Out.WriteLine("result");
            Console.Error.WriteLine("Native warning");
            Console.Out.Write(new string('x', 9_000));
        }
        finally
        {
            progress.Dispose();
        }

        IReadOnlyList<OperationsLogRecord> records = store.Query(new OperationsLogFilter(Limit: 8));
        Assert.Multiple(() =>
        {
            Assert.That(records.Select(static record => record.Source),
                Is.All.EqualTo("terraria-console"));
            Assert.That(records.Select(static record => record.Text),
                Is.EqualTo(new[] { "Native result", "Native warning", $"{new string('x', 8_192)} ... [truncated]" }));
            Assert.That(records.Select(static record => record.Level),
                Is.EqualTo(new[]
                {
                    OperationsLogLevel.Information,
                    OperationsLogLevel.Warning,
                    OperationsLogLevel.Information
                }));
        });
    }

    [Test]
    [NonParallelizable]
    public void PlainNativeOutputIsMirroredOnceAndWritersAreRestored()
    {
        var before = Console.Out;
        var beforeError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var original = Console.Out;
            var originalError = Console.Error;
            var store = new BoundedOperationsLogStore();
            var logger = new StructuredOperationsLogger([new ConsoleOperationsLogSink(), store]);
            using (var progress = new TerrariaStartupProgress(logger))
            {
                progress.ObserveConsole();
                Console.WriteLine("native line");
                logger.Log(OperationsLogLevel.Debug, "test", "diagnostic line");
                logger.Log(OperationsLogLevel.Information, "plugin", "plugin line");
                Console.Error.Write("partial error");
            }
            Assert.That(Console.Out, Is.SameAs(original));
            Assert.That(Console.Error, Is.SameAs(originalError));
            Assert.That(output.ToString().Split("native line"), Has.Length.EqualTo(2));
            Assert.That(output.ToString(), Does.Not.Contain("diagnostic line").And.Contain("plugin line"));
            Assert.That(error.ToString(), Is.EqualTo("partial error"));
            Assert.That(store.Query(new()).Select(record => record.Text), Is.EqualTo(new[] { "native line", "diagnostic line", "plugin line", "partial error" }));
        }
        finally { Console.SetOut(before); Console.SetError(beforeError); }
    }
}
