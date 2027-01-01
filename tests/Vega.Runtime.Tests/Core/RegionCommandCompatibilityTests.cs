using Microsoft.Data.Sqlite;
using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Networking;
using Vega.Contracts.Authorization;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Networking;
using Vega.Persistence.Sqlite;
using Vega.Regions;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class RegionCommandCompatibilityTests
{
    private string directory = null!;
    private static readonly WorldId Arena = new("region-arena");

    [SetUp]
    public void SetUp() => directory = Path.Combine(Path.GetTempPath(), "vega-region-compat", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Test]
    public async Task AliasesRenamePersistenceAndDirectionalResizePreserveIdentityAndWorld()
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("Alice", "fixture-password", "default", "Server")).After!;
        Assert.That((await db.Authorization.CreateGroupAsync("builders", "default", "Server")).Succeeded, Is.True);
        var dispatcher = new CommandDispatcher([new RegionCommand(db.Regions, accounts: db.Accounts, authorization: db.Authorization, environment: new EnvironmentFixture())]);
        var principal = new Principal();
        async Task Run(params string[] args) => Assert.That((await Dispatch(dispatcher, principal, Arena, args)).Status, Is.EqualTo(CommandExecutionStatus.Success), string.Join(' ', args));
        await Run("create", "town square", "10", "15", "20", "25", "1", "Alice");
        RegionSnapshot initial = db.Regions.SnapshotRegions(Arena).Single();
        await Run("allow", "Alice", "town", "square");
        await Run("allowg", "builders", "town square");
        await Run("protect", "town square", "false");
        await Run("p", "true", "town square");
        await Run("p", "false", "town square");
        await Run("so", "Alice", "town square");
        await Run("z", "town square", "7");
        await Run("RS", "town square", "5", "up");
        await Run("exp", "town square", "left", "2");
        await Run("resize", "town square", "r", "-3");
        await Run("resize", "town square", "d", "4");
        var before = db.Regions.SnapshotRegions(Arena).Single();
        Assert.That((before.X, before.Y, before.Width, before.Height), Is.EqualTo((8, 10, 19, 34)));
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["resize", "town square", "l", "20"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["resize", "town square", "r", "100"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["allow", "missing", "town square"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(db.Regions.SnapshotRegions(Arena).Single().Revision, Is.EqualTo(before.Revision));

        // Same name in another world is legal and never changed by a world-local rename.
        Assert.That((await db.Regions.CreateAsync(WorldId.Primary, "plaza", 1, 1, 1, 1, 0, null, "Server")).Succeeded, Is.True);
        await Run("rename", "town square", "plaza");
        var after = db.Regions.SnapshotRegions(Arena).Single();
        Assert.That(after.Id, Is.EqualTo(initial.Id));
        Assert.That(after.Revision, Is.EqualTo(before.Revision + 1));
        Assert.That(after.Owner, Is.EqualTo(account.Name));
        Assert.That(after.Members, Does.Contain(account.Name));
        Assert.That(after.Groups, Does.Contain("builders"));
        Assert.That(after.Flags["protected"], Is.False);
        Assert.That(after.Priority, Is.EqualTo(7));
        Assert.That((await db.Regions.RenameAsync(Arena, "plaza", "stale", before.Revision, "Server")).Code, Is.EqualTo("region.revision-conflict"));
        Assert.That(db.Regions.SnapshotRegions(WorldId.Primary).Single().Name, Is.EqualTo("plaza"));
        await Run("create", "duplicate", "50", "50", "2", "2");
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["rename", "plaza", "duplicate"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        await Run("info", "plaza");
        await Run("list", "1");
        await Run("name", "10", "20");
        await Run("mv", "plaza", "3", "r");
        Assert.That(db.Regions.SnapshotRegions(Arena).Single(x => x.Name == "plaza").X, Is.EqualTo(after.X + 3));
        await Run("mv", "plaza", "3", "l");
        await Run("cm", "plaza");
        var cleared = db.Regions.SnapshotRegions(Arena).Single(x => x.Name == "plaza");
        Assert.That(cleared.Members, Is.Empty);
        Assert.That(cleared.Groups, Does.Contain("builders"));
        await Run("a", "Alice", "plaza");
        await Run("r", "Alice", "plaza");
        await Run("removeg", "builders", "plaza");
        await Run("p", "true", "plaza");
        var reopened = await OpenAsync();
        var stored = reopened.Regions.SnapshotRegions(Arena).Single(region => region.Name == "plaza");
        Assert.That(stored.Id, Is.EqualTo(initial.Id));
        Assert.That(stored.Members, Is.Empty);
        Assert.That(stored.Groups, Is.Empty);
        Assert.That(stored.Flags["protected"], Is.True);
    }

    [Test]
    public async Task NameClickConsumesEditAndCanRetryWithoutSqlWhenRegionDataIsUnavailable()
    {
        var db = await OpenAsync();
        var player = new PlayerSnapshot(new(4), "Alice", false, 100, 100, 20, 20, new(160, 320), false, 0)
        {
            SessionId = PlayerSessionId.New(), WorldId = Arena,
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var fixture = new PlayerFixture(player, new(new(1), "alice", "default", null));
        var command = new RegionCommand(db.Regions, fixture);
        var feedback = new List<string?>();
        var policy = new RegionBuildAuthorizationPolicy(db.Regions, fixture, fixture, fixture, selection: command,
            correct: (_, _, _, message) => feedback.Add(message?.Key));
        var hit = new Tile { Action = TileAction.KillTile, TileX = 15, TileY = 18 };
        Assert.That((await db.Regions.CreateAsync(Arena, "test", 10, 10, 10, 10, 0, null, "Server")).Succeeded, Is.True);
        using var refresh = db.StartRegionRefresh(Arena);
        Assert.That(() => db.Regions.TrySnapshotRegions(Arena, out _), Is.True.After(3000, 20));
        var start = await Dispatch(new CommandDispatcher([command]), new Principal(player.SessionId), Arena, ["name"]);
        Assert.That(start.Status, Is.EqualTo(CommandExecutionStatus.Success));

        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "regions.db")}");
        connection.Open();
        using var fault = connection.CreateCommand();
        fault.CommandText = "ALTER TABLE vega_regions RENAME TO regions_offline;";
        fault.ExecuteNonQuery();
        try
        {
            db.RequestRegionRefresh();
            Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Handled));
            Assert.That(feedback.Single(), Is.EqualTo("command.region.snapshot-unavailable"));
        }
        finally
        {
            fault.CommandText = "ALTER TABLE regions_offline RENAME TO vega_regions;";
            fault.ExecuteNonQuery();
        }
        db.RequestRegionRefresh();
        Assert.That(() => db.Regions.TrySnapshotRegions(Arena, out _), Is.True.After(3000, 20));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Handled));
        Assert.That(feedback.Last(), Is.EqualTo("command.region.names-at-point"));
    }

    [Test]
    public async Task DistantTileAndWireSelectOnlyValidPointsWithoutAuthorizingEitherEdit()
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("Alice", "fixture-password", "default", "Server")).After!;
        var player = new PlayerSnapshot(new(4), "Alice", false, 100, 100, 20, 20, new(160, 320), false, 0)
        {
            SessionId = PlayerSessionId.New(), WorldId = Arena,
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var fixture = new PlayerFixture(player, account);
        var command = new RegionCommand(db.Regions, fixture, fixture, db.Accounts, db.Authorization, new EnvironmentFixture(), fixture);
        var dispatcher = new CommandDispatcher([command]);
        var principal = new Principal(player.SessionId);
        var points = new List<WorldTilePosition>();
        var region = new RegionBuildAuthorizationPolicy(db.Regions, fixture, fixture, fixture, selection: command,
            correct: (_, point, _, _) => points.Add(point));
        var sanity = new WorldMutationSanityPolicy(() => 100, () => 100, () => 10, () => 59, 100, 100, 100, 10);
        using var range = new GameplayEnforcementPolicy(GameplayEnforcementOptions.Default with { Enabled = true, MaximumInteractionDistanceTiles = 20 },
            fixture, fixture, fixture, _ => false, context => region.ObserveDistantClick(context, sanity));

        Assert.That((await Dispatch(dispatcher, principal, Arena, ["set", "1"])).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var hit = new Tile { Action = TileAction.KillTile, TileX = 38, TileY = 20 };
        var invalid = new Tile { Action = TileAction.KillTile, TileX = 100, TileY = 20 };
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(range, invalid).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        fixture.Player = player with { Connection = player.Connection with { ConnectionId = new(5) } };
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(range, hit).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(points, Is.Empty);

        fixture.Player = player;
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(range, hit).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(range, hit).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(points, Is.EqualTo(new WorldTilePosition[] { new(38, 20) }));
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["set", "2"])).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var wire = new MassWireOperation { StartX = 39, StartY = 20, EndX = 41, EndY = 25, ToolMode = MassWireOperationToolMode.Blue };
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(range, wire).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(points, Is.EqualTo(new WorldTilePosition[] { new(38, 20), new(41, 25) }));
        Assert.That((await Dispatch(dispatcher, principal, Arena, ["define", "distant"])).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var saved = db.Regions.SnapshotRegions(Arena).Single();
        Assert.That((saved.X, saved.Y, saved.Width, saved.Height), Is.EqualTo((38, 20, 4, 6)));
    }

    [TestCase("define")]
    [TestCase("create")]
    public async Task SelectionAndTeleportRequireExactSessionWorldAndPermission(string create)
    {
        var db = await OpenAsync();
        var account = (await db.Accounts.CreateAsync("Alice", "fixture-password", "default", "Server")).After!;
        var player = new PlayerSnapshot(new(4), "Alice", false, 100, 100, 20, 20, new(160, 320), false, 0)
        { SessionId = PlayerSessionId.New(), WorldId = Arena,
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected) };
        var fixture = new PlayerFixture(player, account);
        var previews = new List<SceneBounds>();
        var command = new RegionCommand(db.Regions, fixture, fixture, db.Accounts, db.Authorization, new EnvironmentFixture(), fixture,
            (editor, bounds, _) => { previews.Add(bounds); return ValueTask.FromResult(editor == player); });
        var dispatcher = new CommandDispatcher([command]);
        var corrected = new List<WorldTilePosition>();
        var feedback = new List<Vega.Contracts.Messaging.MessageDescriptor?>();
        var policy = new RegionBuildAuthorizationPolicy(db.Regions, fixture, fixture, fixture, selection: command,
            correct: (_, first, _, message) => { feedback.Add(message); corrected.Add(first); });
        var principal = new Principal(player.SessionId, true, true);
        async Task<CommandExecutionResult> Run(params string[] args) => await Dispatch(dispatcher, principal, Arena, args);
        Assert.That((await Run("set", "1")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await Run("define", "premature")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, new Tile { Action = TileAction.KillTile, TileX = 8, TileY = 18 }).Reason,
            Is.EqualTo("packet.region.point_selected"));
        Assert.That((await Run("set", "2")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, new MassWireOperation { StartX = 19, StartY = 29, EndX = 20, EndY = 30 }).Reason,
            Is.EqualTo("packet.region.point_selected"));
        Assert.That(corrected, Is.EqualTo(new WorldTilePosition[] { new(8,18), new(20,30) }));
        Assert.That(feedback.All(message => message?.Key == "command.region.point-set"), Is.True);
        Assert.That(command.Descriptor.Aliases, Does.Contain("re"));
        Assert.That((await Run(create, "selection")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var region = db.Regions.SnapshotRegions(Arena).Single();
        Assert.That((region.X, region.Y, region.Width, region.Height), Is.EqualTo((8, 18, 13, 13)));
        Assert.That(region.Owner, Is.EqualTo(account.Name));

        // The next packet must see the new protection without a reload, including both corners.
        var visitor = new PlayerFixture(player with { SessionId = PlayerSessionId.New(), Name = "Visitor" },
            (await db.Accounts.CreateAsync("Visitor", "visitor-password", "default", "Server")).After!)
            { RegionManagement = false };
        var visitorPolicy = new RegionBuildAuthorizationPolicy(db.Regions, visitor, visitor, visitor);
        foreach (var (x, y) in new (short, short)[] { (8, 18), (14, 25), (20, 30) })
            Assert.That(RegionBuildAuthorizationPolicyTests.Process(visitorPolicy,
                new Tile { Action = TileAction.KillTile, TileX = x, TileY = y }).Reason, Is.EqualTo("packet.region.build_denied"));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(visitorPolicy,
            new Tile { Action = TileAction.KillTile, TileX = 21, TileY = 30 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));

        Assert.That((await Run("info", "selection", "-d", "2")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(previews, Is.Empty);
        Assert.That((await Run("info", "selection", "-d")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(previews, Is.EqualTo(new[] { new SceneBounds(8, 18, 13, 13) }));
        Assert.That((await Run("name", "-p", "-z")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var hit = new Tile { Action = TileAction.KillTile, TileX = 9, TileY = 19 };
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Handled));
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Handled));
        Assert.That(feedback[^1]!.Arguments.Single(), Is.EqualTo("selection (Z:0)"));
        await Run("clear");
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That((await Run("set", "1")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        fixture.RegionManagement = false;
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        fixture.RegionManagement = true;
        Assert.That(RegionBuildAuthorizationPolicyTests.Process(policy, hit).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That((await Run("define", "not-consumed")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Run("tp", "selection")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Teleports.Single(), Is.EqualTo((player, new PlayerPosition(232, 392))));
        Assert.That((await Dispatch(dispatcher, new Principal(player.SessionId, true, false), Arena, ["tp", "selection"])).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Dispatch(dispatcher, new Principal(player.SessionId, false, true), Arena, ["tp", "selection"])).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Dispatch(dispatcher, principal, WorldId.Primary, ["tp", "selection"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Run("set", "1")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await Run("set", "2", "20", "21")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        fixture.Player = player with { SessionId = PlayerSessionId.New() };
        Assert.That((await Run("define", "stale session")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Run("tp", "selection")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(fixture.Teleports, Has.Count.EqualTo(1));
        var newer = new Principal(fixture.Player.SessionId, true, true);
        Assert.That((await Dispatch(dispatcher, newer, Arena, ["define", "new session"])).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(db.Regions.SnapshotRegions(Arena), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task InspectionAliasPreviewsAndTeleportsOnlyForAnAuthorizedSessionAndUnambiguousMatch()
    {
        var db = await OpenAsync();
        await db.Regions.CreateAsync(Arena, "stored", 8, 18, 13, 13, 0, "alice", "Server");
        await db.Regions.CreateAsync(Arena, "other", 40, 40, 2, 2, 0, "bob", "Server");
        var player = new PlayerSnapshot(new(4), "Alice", false, 100, 100, 20, 20, new(160, 320), false, 0)
            { SessionId = PlayerSessionId.New(), WorldId = Arena };
        var fixture = new PlayerFixture(player, new(new(17), "alice", "default", null));
        var previews = new List<SceneBounds>();
        var events = new WorldGameplayEventHub();
        using var subscription = events.Subscribe<RegionInspectionLookup>(e =>
        {
            if (e.WorldId == Arena && e.Name == "Cabin") e.Match("stored");
        });
        var command = new RegionCommand(db.Regions, fixture, fixture, events: events,
            preview: (editor, bounds, _) => { previews.Add(bounds); return ValueTask.FromResult(editor == player); });
        var dispatcher = new CommandDispatcher([command]);
        var principal = new Principal(player.SessionId);
        ValueTask<CommandExecutionResult> Re(Principal caller, params string[] args) =>
            dispatcher.DispatchAsync(new CommandInvocation("re", args, caller, new NullOutput()) { WorldId = Arena });

        var info = await Re(principal, "i", "Cabin", "-d");
        Assert.That(info.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(info.Messages!.Single(m => m.Key == "command.region.info-page").Arguments[0], Is.EqualTo("Cabin"));
        var tp = await Re(principal, "tp", "Cabin");
        Assert.That(tp.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(tp.Messages!.Single().Arguments.Single(), Is.EqualTo("Cabin"));

        var visitor = new Principal(player.SessionId, manage: false);
        Assert.That((await Re(visitor, "info", "Cabin", "-d")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Re(visitor, "tp", "Cabin")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Re(new(player.SessionId, teleport: false), "tp", "Cabin")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await Re(new(PlayerSessionId.New()), "tp", "Cabin")).Status, Is.EqualTo(CommandExecutionStatus.Failed));

        using var conflict = events.Subscribe<RegionInspectionLookup>(e => e.Match("other"));
        Assert.That((await Re(principal, "info", "Cabin", "-d")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await Re(principal, "tp", "Cabin")).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(previews, Is.EqualTo(new[] { new SceneBounds(8, 18, 13, 13) }));
        Assert.That(fixture.Teleports.Single(), Is.EqualTo((player, new PlayerPosition(232, 392))));
    }

    [Test]
    public async Task InspectionAliasIsWorldLocalAndSkippedForWritesAndExactNames()
    {
        var db = await OpenAsync();
        await db.Regions.CreateAsync(Arena, "stored", 8, 18, 13, 13, 0, "alice", "Server");
        var events = new WorldGameplayEventHub();
        var lookups = new List<WorldId>();
        using var subscription = events.Subscribe<RegionInspectionLookup>(e =>
        {
            lookups.Add(e.WorldId);
            e.Match("stored");
        });
        var dispatcher = new CommandDispatcher([new RegionCommand(db.Regions, events: events)]);
        var principal = new Principal();
        ValueTask<CommandExecutionResult> Re(WorldId world, params string[] args) =>
            dispatcher.DispatchAsync(new CommandInvocation("re", args, principal, new NullOutput()) { WorldId = world });

        var info = await Re(Arena, "info", "cabin");
        Assert.That(info.Messages!.Single(m => m.Key == "command.region.owner").Arguments.Single(), Is.EqualTo("alice"));
        Assert.That((await Re(WorldId.Primary, "info", "cabin")).ErrorCode, Is.EqualTo("command.region.not-found"));
        Assert.That((await Re(Arena, "protect", "cabin", "false")).ErrorCode, Is.EqualTo("command.region.not-found"));
        Assert.That((await Re(Arena, "rename", "cabin", "new")).ErrorCode, Is.EqualTo("command.region.not-found"));
        Assert.That((await Re(Arena, "del", "cabin")).ErrorCode, Is.EqualTo("command.region.not-found"));
        Assert.That(db.Regions.SnapshotRegions(Arena).Single().Revision, Is.EqualTo(1));

        await db.Regions.CreateAsync(Arena, "cabin", 40, 40, 2, 2, 0, "bob", "Server");
        var exact = await Re(Arena, "info", "Cabin");
        Assert.That(exact.Messages!.Single(m => m.Key == "command.region.owner").Arguments.Single(), Is.EqualTo("bob"));
        Assert.That(lookups, Is.EqualTo(new[] { Arena, WorldId.Primary }));
    }

    [Test]
    public async Task RegionAliasRoutesTwoClickCreationAndRequestsWithoutChangingPrincipalOrWorld()
    {
        var db = await OpenAsync();
        var dispatcher = new CommandDispatcher([]);
        using var region = dispatcher.Register(new RegionCommand(db.Regions, commands: dispatcher));
        var principal = new Principal(PlayerSessionId.New(), true);
        foreach (var (verb, route) in new[] { ("fr", "regionfast"), ("frb", "regionfast"), ("lr", "regionrequest"), ("ra", "regionrequest") })
        {
            var target = new Extension(route);
            using var lease = dispatcher.Register(target);
            var invocation = new CommandInvocation("re", [verb, "test"], principal, new NullOutput()) { WorldId = Arena };
            Assert.That((await dispatcher.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(target.Seen, Is.EqualTo(invocation with { Name = route }));
            Assert.That((await dispatcher.DispatchAsync(invocation with { Principal = new Principal(PlayerSessionId.New(), false) })).Status,
                Is.EqualTo(CommandExecutionStatus.Forbidden));
        }
    }

    private sealed class Extension(string route) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new(route, [], ["vega.regions.manage"]);
        public CommandInvocation? Seen { get; private set; }
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
        {
            Seen = invocation;
            return ValueTask.FromResult(CommandExecutionResult.WithMessages([]));
        }
    }

    private Task<SqliteVegaDatabase> OpenAsync() => SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(directory, "regions.db"))).AsTask();

    private static ValueTask<CommandExecutionResult> Dispatch(CommandDispatcher dispatcher, Principal principal, WorldId world, string[] args) =>
        dispatcher.DispatchAsync(new CommandInvocation("region", args, principal, new NullOutput()) { WorldId = world });

    private sealed class Principal(PlayerSessionId? session = null, bool manage = true, bool teleport = true) : IPlayerCommandPrincipal
    {
        public string Name => session.HasValue ? "Alice" : "Server";
        public bool IsServer => !session.HasValue;
        public bool HasPermission(string permission) => permission == "vega.regions.manage" ? manage : permission == "vega.navigation.tp" && teleport;
        public string CultureSubjectId => Name;
        public PlayerId PlayerId => new(4);
        public PlayerSessionId? SessionId => session;
        public string PlayerName => Name;
        public string? AccountName => session.HasValue ? "alice" : null;
    }

    private sealed class NullOutput : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class EnvironmentFixture : IWorldEnvironmentService
    {
        public ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(WorldId worldId, CancellationToken cancellationToken = default) => ValueTask.FromResult<WorldEnvironmentSnapshot?>(
            new(worldId, 100, 100, 40, 40, true, 0, 0, false, false, false, 0, 0, false, DateTimeOffset.UtcNow));
        public ValueTask<WorldEnvironmentMutationResult> PatchAsync(WorldEnvironmentMutationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class PlayerFixture(PlayerSnapshot player, AccountSnapshot account) : IPlayerDirectory, IPlayerNavigation, IPlayerAccountSessionService, IPlayerAuthorizationService, IPlayerSessionLifecycle
    {
        public event Action<PlayerSessionOpened>? Opened { add { } remove { } }
        public event Action<PlayerSessionClosed>? Closed { add { } remove { } }
        private readonly Guid authentication = Guid.NewGuid();
        public PlayerSnapshot Player { get; set; } = player;
        public bool HasPermission(PlayerId playerId, string permission) => playerId == Player.Id &&
            (permission == RegionBuildAuthorizationPolicy.BuildPermission || (RegionManagement && permission == "vega.regions.manage"));
        public bool RegionManagement { get; set; } = true;
        public List<(PlayerSnapshot, PlayerPosition)> Teleports { get; } = [];
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [Player];
        public bool TryGet(PlayerId id, out PlayerSnapshot? result) { result = Player.Id == id ? Player : null; return result is not null; }
        public bool TryFindExact(string name, out PlayerSnapshot? result) { result = Player.Name == name ? Player : null; return result is not null; }
        public bool TryGetAccount(PlayerId id, out AccountSnapshot? result) { result = id == Player.Id ? account : null; return result is not null; }
        public bool TryGetBinding(PlayerSnapshot candidate, out PlayerAccountBinding binding)
        {
            binding = new(Player.Id, Player.SessionId!.Value, account.Id, authentication);
            return candidate == Player;
        }
        public ValueTask<bool> SetCultureAsync(PlayerId id, string? culture, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<PlayerOperationResult> ToPositionAsync(PlayerSnapshot candidate, PlayerPosition destination, CancellationToken cancellationToken = default)
        {
            if (candidate != Player) return ValueTask.FromResult(PlayerOperationResult.NotFound());
            Teleports.Add((candidate, destination));
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
        public ValueTask<PlayerOperationResult> ToPlayerAsync(PlayerSnapshot player, PlayerSnapshot destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> ToWorldSpawnAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> ToHomeAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
