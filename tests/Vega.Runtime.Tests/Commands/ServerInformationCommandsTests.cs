using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Localization;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Commands.System;
using Vega.Core.Localization;
using Vega.Modules.Administration;
using Vega.Operations.Logging;

namespace Vega.Runtime.Tests.Commands;

[TestFixture]
public sealed class ServerInformationCommandsTests
{
    [Test]
    public async Task ReportedPlatformsAreLocalizedPermissionCheckedAndWorldScoped()
    {
        var world = new WorldId("arena");
        var alice = Player(1, "Alice", world, 0, 0) with { Platform = new(ClientPlatformKind.Pc, 6) };
        var bob = Player(2, "Bob", world, 0, 0);
        var other = Player(3, "Other", WorldId.Primary, 0, 0) with { Platform = new(ClientPlatformKind.Xbox, 2) };
        var noSession = Player(4, "Pending", world, 0, 0) with { SessionId = null };
        var players = new Directory([alice, bob, other, noSession]);
        var dispatcher = new CommandDispatcher([new PlatformCommand(players), new PlatformCommand(players, summary: true)]);
        var self = new CommandInvocation("platform", [], new Principal(alice, false), new Output()) { WorldId = world };
        Assert.That((await dispatcher.DispatchAsync(self)).Messages!.Single().Arguments, Is.EqualTo(new object[]{"Alice", "Steam / PC"}));
        Assert.That((await dispatcher.DispatchAsync(self with { Arguments = ["Bob"] })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await dispatcher.DispatchAsync(self with { Name = "platforms" })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await dispatcher.DispatchAsync(self with { Principal = new Principal(alice with { SessionId = PlayerSessionId.New() }, false) })).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        var admin = self with { Principal = new Principal(alice), Arguments = ["Bob"] };
        var result = await dispatcher.DispatchAsync(admin);
        Assert.That(result.Messages!.Single().Key, Is.EqualTo("platform.player.unknown"));
        var localization = new LocalizationService("en-US");
        using var catalogs = new Vega.Runtime.RuntimeResourceScope();
        Vega.Runtime.RuntimeCompositionSupport.RegisterBuiltInCatalogs(localization, catalogs);
        Assert.That(localization.Format(result.Messages!.Single(), new PlayerCulture("ru-RU")), Is.EqualTo("Bob: платформа клиента неизвестна."));
        Assert.That((await dispatcher.DispatchAsync(admin with { Arguments = ["Other"] })).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        var counts = (await dispatcher.DispatchAsync(admin with { Name = "platforms", Arguments = [] })).Messages!;
        Assert.That(counts.Select(message => message.Key), Is.EqualTo(new[] { "platform.summary.title", "platform.summary.unknown", "platform.summary.reported" }));
        Assert.That(counts[0].Arguments[0], Is.EqualTo(2));
    }

    [Test]
    public async Task DeathStatisticsSelectTheNativeCounterAndCurrentWorldOnly()
    {
        var world = new WorldId("arena");
        PlayerSnapshot alice = Player(1, "Alice", world, 2, 5);
        var players = new Directory([alice, Player(2, "Bob", world, 7, 1), Player(3, "Other", new("primary"), 99, 99)]);
        var dispatcher = new CommandDispatcher([new PlayerDeathStatisticsCommand(players, false, false), new PlayerDeathStatisticsCommand(players, true, false),
            new PlayerDeathStatisticsCommand(players, false, true), new PlayerDeathStatisticsCommand(players, true, true)]);
        var invocation = new CommandInvocation("death", [], new Principal(alice), new Output()) { WorldId = world };
        Assert.That((await dispatcher.DispatchAsync(invocation)).Messages!.Single().Arguments, Is.EqualTo(new object[]{"Alice", "PvE", 2}));
        Assert.That((await dispatcher.DispatchAsync(invocation with { Name = "pvpdeath" })).Messages!.Single().Arguments, Is.EqualTo(new object[]{"Alice", "PvP", 5}));
        var all = await dispatcher.DispatchAsync(invocation with { Name = "alldeath" });
        Assert.That(all.Messages!.Skip(1).Select(m => m.Arguments[0]), Is.EqualTo(new[]{"Bob", "Alice"}));
        Assert.That((await dispatcher.DispatchAsync(invocation with { Name = "allpvpdeath", Arguments = ["2147483647"] })).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
    }

    [Test]
    public async Task ServerTextUsesWorldOverrideAndBoundsOperatorText()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-server-text", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            string primaryPath = Path.Combine(root, "world.txt"), deploymentPath = Path.Combine(root, "default.txt");
            await File.WriteAllTextAsync(deploymentPath, "Default rules\nBe kind");
            var handler = new ServerTextCommand("rules", primaryPath, deploymentPath);
            var command = new CommandInvocation("rules", [], new Principal(Player(1, "Alice", new("arena"), 0, 0)), new Output());
            Assert.That((await handler.ExecuteAsync(command, default)).Messages!.Select(m => m.Arguments[0]), Is.EqualTo(new[]{"Default rules", "Be kind"}));
            await File.WriteAllTextAsync(primaryPath, "Arena rules");
            Assert.That((await handler.ExecuteAsync(command, default)).Messages!.Single().Arguments[0], Is.EqualTo("Arena rules"));
            await File.WriteAllTextAsync(primaryPath, new string('x', 16385));
            Assert.That((await handler.ExecuteAsync(command, default)).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        }
        finally { System.IO.Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task LogViewingIsBoundedAndReferenceExportIsWorldScoped()
    {
        var logs = new BoundedOperationsLogStore(30);
        logs.Emit(new(1, DateTimeOffset.UtcNow, OperationsLogLevel.Information, "test", "info"));
        logs.Emit(new(2, DateTimeOffset.UtcNow, OperationsLogLevel.Warning, "test", "warning\nline", "private stack detail"));
        var exporter = new Exporter();
        var dispatcher = new CommandDispatcher([new DisplayLogsCommand(logs), new ReferenceDataCommand(exporter)]);
        var world = new WorldId("arena");
        var command = new CommandInvocation("displaylogs", ["1", "warning"], new Principal(Player(1, "Alice", world, 0, 0)), new Output()) { WorldId = world };
        var result = await dispatcher.DispatchAsync(command);
        Assert.That(result.Messages!.Single().Arguments[3], Is.EqualTo("warning line"));
        Assert.That((await dispatcher.DispatchAsync(command with { Arguments = ["21"] })).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(command with { Name = "dump-reference-data", Arguments = ["tile"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(exporter.Last, Is.EqualTo((world, WorldReferenceKind.Tile)));
    }

    [Test]
    public async Task LiveLogsRecheckSessionAndPermissionBeforeDelivery()
    {
        var player = Player(7, "Alex", WorldId.Primary, 0, 0);
        var online = new[] { player };
        var fixture = new FeedFixture();
        var feed = new LiveLogFeed(new Directory(online), fixture, fixture, fixture);
        var dispatcher = new CommandDispatcher([new DisplayLogsCommand(new BoundedOperationsLogStore(), feed)]);
        var invocation = new CommandInvocation("displaylogs", [], new Principal(player), new Output());
        await dispatcher.DispatchAsync(invocation);
        var record = new OperationsLogRecord(1, DateTimeOffset.UtcNow, OperationsLogLevel.Information, "host", "entry", "sensitive");
        feed.Emit(record);
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines.Single(), Does.Contain("entry").And.Not.Contain("sensitive"));
        feed.Emit(record);
        fixture.Allowed = false;
        fixture.Pending.Dequeue()();
        fixture.Allowed = true;
        feed.Emit(record);
        Assert.That(fixture.Pending, Is.Empty);
        await dispatcher.DispatchAsync(invocation);
        feed.Emit(record);
        online[0] = player with { SessionId = PlayerSessionId.New() };
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task JoinLogsRequireIpPermissionAndSurviveBriefRefreshGaps()
    {
        var player = Player(7, "Alex", WorldId.Primary, 0, 0);
        var target = Player(8, "Sam", WorldId.Primary, 0, 0) with { RemoteEndpoint = "192.0.2.1:4000" };
        var online = new[] { player, target };
        var fixture = new FeedFixture { Refreshing = true };
        var feed = new LiveLogFeed(new Directory(online), fixture, fixture, fixture);
        var dispatcher = new CommandDispatcher([new DisplayLogsCommand(new BoundedOperationsLogStore(), feed)]);
        await dispatcher.DispatchAsync(new("displaylogs", [], new Principal(player), new Output()));
        feed.OnJoined(target);
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines, Is.Empty);
        fixture.Refreshing = false;
        feed.OnJoined(target);
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines.Single(), Does.Contain("Sam").And.Not.Contain("192.0.2.1"));
        feed.Emit(new OperationsLogRecord(1, DateTimeOffset.UtcNow, OperationsLogLevel.Information,
            "terraria-console", "Sam has joined.", null));
        Assert.That(fixture.Pending, Is.Empty);
        fixture.ShowIp = true;
        feed.OnJoined(target);
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines.Last(), Does.Contain("IP: 192.0.2.1").And.Not.Contain(":4000"));
        feed.OnJoined(target);
        online[1] = target with { SessionId = PlayerSessionId.New() };
        fixture.Pending.Dequeue()();
        Assert.That(fixture.Lines.Count, Is.EqualTo(2));
    }

    private sealed class FeedFixture : IPlayerMessenger, Vega.Contracts.Authorization.IPlayerAuthorizationService,
        Vega.Contracts.Threading.IGameThreadDispatcher
    {
        public bool Allowed = true;
        public readonly Queue<Action> Pending = new();
        public readonly List<string> Lines = [];
        public bool Refreshing, ShowIp;
        public bool IsAwaitingRefresh(PlayerId playerId, PlayerSessionId sessionId) => Refreshing;
        public bool HasPermission(PlayerId playerId, string permission) => Allowed && !Refreshing &&
            (permission == "vega.operations.logs" || ShowIp && permission == "vega.admin.userinfo.ip");
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { Pending.Enqueue(action); return true; }
        public bool TrySchedule(string name, Func<bool> step) => false;
        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerId id, string message, CancellationToken token = default)
        {
            Lines.Add(message);
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
    }

    private sealed class Exporter : IWorldReferenceDataExporter
    {
        public (WorldId, WorldReferenceKind)? Last { get; private set; }
        public ValueTask<WorldReferenceExportResult> ExportAsync(WorldId worldId, WorldReferenceKind kind, CancellationToken cancellationToken = default)
        { Last = (worldId, kind); return ValueTask.FromResult(new WorldReferenceExportResult(true, "reference/tile.json", 10)); }
    }

    private static PlayerSnapshot Player(int id, string name, WorldId world, int pve, int pvp) =>
        new(new(id), name, false, 100, 100, 20, 20, new(0, 0), false, 0) { WorldId = world, SessionId = PlayerSessionId.New(), DeathsPve = pve, DeathsPvp = pvp };

    private sealed class Directory(PlayerSnapshot[] players) : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => players;
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) => (player = players.FirstOrDefault(p => p.Id == id)) is not null;
        public bool TryFindExact(string name, out PlayerSnapshot? player) => (player = players.FirstOrDefault(p => p.Name == name)) is not null;
    }

    private sealed class Principal(PlayerSnapshot player, bool permitted = true) : IPlayerCommandPrincipal
    {
        public string Name => player.Name; public bool IsServer => false; public string CultureSubjectId => Name;
        public PlayerId PlayerId => player.Id; public PlayerSessionId? SessionId => player.SessionId;
        public string PlayerName => player.Name; public string? AccountName => null;
        public bool HasPermission(string permission) => permitted || permission == "vega.players.platform.self";
    }

    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
