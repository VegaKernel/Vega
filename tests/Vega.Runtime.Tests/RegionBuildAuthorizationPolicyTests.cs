using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Core.Networking;
using Vega.PluginSdk;
using Vega.Regions;
using Vega.Terraria.Worlds;
using Main = Terraria.Main;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed partial class RegionBuildAuthorizationPolicyTests
{
    [Test]
    public void StagePolicyRejectsInventoryChestAndNewDropsBeforeMutation()
    {
        var snapshot = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var events = new WorldGameplayEventHub();
        var denied = new List<PlayerItemChangeRequest>();
        using var policy = events.SubscribePolicy<PlayerItemChangeRequest>(change => change.ItemType != 8);
        var processor = new PlayerGameplayIntentPolicy(new FakeDirectory(snapshot), new FakeWorldInteractions(new(10, 10)), events,
            new TilePolicyThread(), WorldId.Primary, p => new(p.Position, p.IsHostile, p.Team), new TilePolicyLogger(), (_, change) => denied.Add(change));
        Assert.That(Process(processor, new PlayerSlot { PlayerId = 4, SlotId = 3, ItemNetId = 8, Stack = 1 }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(processor, new ChestItem { ChestId = 1, ItemSlot = 2, ItemNetId = 8, Stack = 1 }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(processor, new ItemDrop { ItemIndex = 400, ItemNetId = 8, Stack = 1 }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(processor, new ItemDrop { ItemIndex = 1, ItemNetId = 8, Stack = 1 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(processor, new PlayerSlot { PlayerId = 4, SlotId = 3, ItemNetId = 2, Stack = 1 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(denied.Select(c => c.Kind), Is.EqualTo(new[]{ PlayerItemChangeKind.InventorySlot, PlayerItemChangeKind.ChestSlot, PlayerItemChangeKind.NewWorldDrop }));
        Assert.That(denied.All(c => c.SessionId == snapshot.SessionId), Is.True);
    }

    [Test]
    public async Task NewRegionBlocksNonMembersAndGuestsImmediatelyAndAfterReopen()
    {
        var directory = Directory.CreateTempSubdirectory("vega-region-");
        try
        {
            var options = new Vega.Persistence.Sqlite.SqliteVegaDatabaseOptions(Path.Combine(directory.FullName, "regions.db"));
            var db = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(options);
            var world = WorldId.Primary;
            var visitors = new FakeDirectory();
            var building = new FakeAuthorization([]);
            var edit = new Tile { Action = TileAction.KillTile, TileX = 15, TileY = 15 };
            var owner = new FakeAccountSessions();
            var guest = new FakeAccountSessions(false);
            var visitor = new FakeAccountSessions(name: "visitor");
            PacketDecisionKind Try(IRegionService regions, IPlayerAccountSessionService sessions, Tile tile) =>
                Process(new RegionBuildAuthorizationPolicy(regions, visitors, building, sessions), tile).Kind;
            void Check(IRegionService regions)
            {
                var terrain = new RegionBuildAuthorizationPolicy(regions, visitors, building, guest);
                Assert.That(terrain.CanEditTerrain(world, null, new(15, 15, 1, 1)), Is.False);
                Assert.That(terrain.CanEditTerrain(world, null, new(9, 9, 2, 2)), Is.False);
                Assert.That(terrain.CanEditTerrain(world, null, new(20, 19, 1, 1)), Is.True);
                Assert.That(Try(regions, owner, edit), Is.EqualTo(PacketDecisionKind.Allow));
                Assert.That(Try(regions, guest, edit), Is.EqualTo(PacketDecisionKind.Reject));
                Assert.That(Try(regions, visitor, edit), Is.EqualTo(PacketDecisionKind.Reject));
                Assert.That(Try(regions, visitor, new Tile { Action = TileAction.PlaceTile, Value = 1, TileX = 19, TileY = 19 }),
                    Is.EqualTo(PacketDecisionKind.Reject));
                Assert.That(Try(regions, visitor, new Tile { Action = TileAction.KillTile, TileX = 20, TileY = 19 }),
                    Is.EqualTo(PacketDecisionKind.Allow));
            }
            Assert.That(Try(db.Regions, visitor, edit), Is.EqualTo(PacketDecisionKind.Allow));
            var created = await db.Regions.CreateAsync(world, "house", 10, 10, 10, 10, 0, "alice", "alice");
            Assert.That(created.Succeeded, Is.True);
            Check(db.Regions);
            var reopened = await Vega.Persistence.Sqlite.SqliteVegaDatabase.OpenAsync(options);
            Check(reopened.Regions);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(true);
        }
    }

    [Test]
    public void SuppressingAnIceClickWarningKeepsTheRejectionAndResync()
    {
        var player = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var events = new WorldGameplayEventHub();
        var players = new FakeDirectory(player);
        var intents = new PlayerGameplayIntentPolicy(players, new FakeWorldInteractions(new(10, 10)),
            events, new TilePolicyThread(), WorldId.Primary, p => new(p.Position, p.IsHostile, p.Team), new TilePolicyLogger());
        var warnings = new List<bool>();
        using var filter = events.SubscribePolicy<BuildPermissionWarning>(w =>
            !w.Interaction.BlockedByProtection || w.Interaction.Start.X != 14);
        var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), players,
            new FakeAuthorization([], canBuild: false), intents: intents,
            correct: (_, _, _, warning) => warnings.Add(warning != null));
        foreach (short x in new short[] { 14, 15 })
        {
            var result = Process(policy, new Tile { Action = TileAction.KillTile, TileX = x, TileY = 15 });
            Assert.That(result.Reason, Is.EqualTo("packet.build.permission"));
            Assert.That(result.Kind, Is.EqualTo(PacketDecisionKind.Reject));
        }
        Assert.That(warnings, Is.EqualTo(new[] { false, true }));
    }

    [Test]
    public void BlockedTileAndWireSelectionNeverAuthorizesBuildingOrRunsMutationPolicies()
    {
        var player = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var events = new WorldGameplayEventHub();
        var players = new FakeDirectory(player);
        var intents = new PlayerGameplayIntentPolicy(players, new FakeWorldInteractions(new(10, 10)),
            events, new TilePolicyThread(), WorldId.Primary, p => new(p.Position, p.IsHostile, p.Team), new TilePolicyLogger());
        var seen = new List<PlayerTileInteractionEvent>();
        using var observation = events.Subscribe<PlayerTileInteractionEvent>(seen.Add);
        int calls = 0;
        using var policy = events.SubscribePolicy<PlayerTileInteractionEvent>(_ => { calls++; return true; });
        var region = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), players, new FakeAuthorization([]), intents: intents);
        var pipeline = new PacketProcessorPipeline<PacketView>([region, intents]);
        Assert.That(Process(pipeline, new Tile { Action = TileAction.KillTile, TileX = 14, TileY = 15 }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(pipeline, new MassWireOperation { StartX = 12, StartY = 14, EndX = 13, EndY = 14,
            ToolMode = MassWireOperationToolMode.Blue }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(pipeline, new HitSwitch { X = 12, Y = 14 }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(calls, Is.Zero);
        Assert.That(seen, Has.Count.EqualTo(2));
        Assert.That(seen.All(e => e.BlockedByProtection && e.SessionId == player.SessionId), Is.True);
        Assert.That(seen[1].Details.Wiring, Is.EqualTo(WiringToolMode.Blue));

        var sanity = new WorldMutationSanityPolicy(() => 100, () => 100, () => 10, () => 59, 100, 100, 100, 10);
        using var range = new GameplayEnforcementPolicy(GameplayEnforcementOptions.Default with { Enabled = true, MaximumInteractionDistanceTiles = 20 },
            new FakeAuthorization([]), players, players, _ => false, context => region.ObserveDistantClick(context, sanity));
        var restricted = new PacketProcessorPipeline<PacketView>([range, sanity, region, intents]);
        Assert.That(Process(restricted, new Tile { Action = TileAction.KillTile, TileX = 31, TileY = 15 }).Reason,
            Is.EqualTo("packet.gameplay.interaction_too_far"));
        Assert.That(Process(restricted, new MassWireOperation { StartX = 10, StartY = 10, EndX = 42, EndY = 30,
            ToolMode = MassWireOperationToolMode.Blue }).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(restricted, new Tile { Action = TileAction.PlaceTile, TileX = 31, TileY = 15, Value = 101 }).Kind,
            Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(restricted, new Tile { Action = TileAction.KillTile, TileX = 100, TileY = 15 }).Kind,
            Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(restricted, new MassWireOperation { StartX = 42, StartY = 10, EndX = 10, EndY = 10,
            ToolMode = MassWireOperationToolMode.Red }).Reason, Is.EqualTo("packet.gameplay.interaction_too_far"));
        Assert.That(seen, Has.Count.EqualTo(5));
        Assert.That(seen.All(e => e.BlockedByProtection && e.SessionId == player.SessionId), Is.True);
        Assert.That(calls, Is.Zero);
        Assert.That(Process(restricted, new Tile { Action = TileAction.KillTile, TileX = 30, TileY = 30 }).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(calls, Is.EqualTo(1));
        calls = 0;
        Assert.That(Process(pipeline, new Tile { Action = TileAction.KillTile, TileX = 42, TileY = 42 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(seen.Last().BlockedByProtection, Is.False);
    }

    [Test]
    public void HitSwitchUsesRegionAccessAndExposesOnlyAuthorizedExactSessionIntents()
    {
        var snapshot = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var events = new WorldGameplayEventHub();
        var thread = new TilePolicyThread();
        var policy = new PlayerGameplayIntentPolicy(new FakeDirectory(snapshot), new FakeWorldInteractions(new(10, 10)),
            events, thread, WorldId.Primary, p => new(p.Position, p.IsHostile, p.Team), new TilePolicyLogger());
        var seen = new List<PlayerTileInteractionEvent>();
        bool allow = false;
        using var subscription = events.SubscribePolicy<PlayerTileInteractionEvent>(e => { seen.Add(e); return allow; });
        var hit = new HitSwitch { X = 12, Y = 14 };
        var denied = new PacketProcessorPipeline<PacketView>([CreatePolicy(Region()), policy]);
        Assert.That(Process(denied, hit).Reason, Is.EqualTo("packet.region.use_denied"));
        Assert.That(seen, Is.Empty);
        var region = Region() with { Flags = new Dictionary<string, bool> { ["use"] = true } };
        var permitted = new PacketProcessorPipeline<PacketView>([CreatePolicy(region), policy]);
        Assert.That(Process(permitted, hit).Reason, Is.EqualTo("packet.tile_policy.denied"));
        Assert.That(seen.Single(), Is.EqualTo(new PlayerTileInteractionEvent(WorldId.Primary, snapshot.Id, snapshot.SessionId.Value,
            TileInteractionKind.Wiring, TileInteractionAccess.Use, new(12, 14), new(12, 14), TileEditOperation.Activate)
            { Details = new("HitSwitch") }));
        allow = true;
        Assert.That(Process(permitted, hit).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        thread.OnThread = false;
        Assert.That(Process(permitted, hit).Reason, Is.EqualTo("packet.tile_policy.session_unavailable"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task PluginTilePolicyObservesTypedIntentsAndOnlyRestrictsPreviouslyAuthorizedOperations()
    {
        var snapshot = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var players = new FakeDirectory(snapshot);
        var worldEvents = new WorldGameplayEventHub();
        var dispatcher = new TilePolicyThread();
        bool current = true;
        var pluginPolicy = new PlayerGameplayIntentPolicy(players, new FakeWorldInteractions(new(10, 10)), worldEvents,
            dispatcher, WorldId.Primary, p => current ? new CurrentPlayerIntentState(p.Position, p.IsHostile, p.Team) : null, new TilePolicyLogger());
        var seen = new List<PlayerTileInteractionEvent>();
        var accepted = new List<PlayerTileInteractionAcceptedEvent>();
        using var acceptance = worldEvents.Subscribe<PlayerTileInteractionAcceptedEvent>(accepted.Add);
        bool allow = true;
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new TilePolicyLogger()) { World = new(Events: worldEvents) },
            new("Fixture.RegionPolicy", Path.GetTempPath()));
        scope.WorldEvents.OnTileInteractionRequested(seen.Add);
        scope.WorldEvents.OnPlayerTileChangesCommitted(_ => { });
        scope.WorldEvents.AllowTileInteraction(_ => allow);
        var deniedBase = new PacketProcessorPipeline<PacketView>([CreatePolicy(Region()), pluginPolicy]);
        var allowedBase = new PacketProcessorPipeline<PacketView>([CreatePolicy(Region(), [RegionBuildAuthorizationPolicy.BypassPermission]), pluginPolicy]);
        var tile = new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 };

        Assert.That(Process(deniedBase, tile).Reason, Is.EqualTo("packet.region.build_denied"));
        Assert.That(seen, Is.Empty, "Never expose rejected built-in operations to plugins.");
        allow = false;
        Assert.That(Process(allowedBase, tile).Reason, Is.EqualTo("packet.tile_policy.denied"));
        Assert.That(seen.Single(), Is.EqualTo(new PlayerTileInteractionEvent(WorldId.Primary, snapshot.Id, snapshot.SessionId!.Value,
            TileInteractionKind.Tile, TileInteractionAccess.Build, new(12, 14), new(12, 14), TileEditOperation.PlaceTile, 1)
            { Details = new("PlaceTile", Style: 0) }));

        Assert.That(accepted, Is.Empty, "Denied intents are never marked accepted.");
        allow = true;
        Assert.That(Process(allowedBase, tile).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(accepted.Single().Intent, Is.EqualTo(seen.Last()));
        current = false;
        Assert.That(Process(allowedBase, tile).Reason, Is.EqualTo("packet.tile_policy.session_unavailable"));
        Assert.That(seen, Has.Count.EqualTo(2));
        current = true;
        dispatcher.OnThread = false;
        Assert.That(Process(allowedBase, tile).Reason, Is.EqualTo("packet.tile_policy.session_unavailable"));
        Assert.That(seen, Has.Count.EqualTo(2));
        Assert.That(accepted, Has.Count.EqualTo(1));

        dispatcher.OnThread = true;
        var actions = new (TerrariaPacket Packet, TileInteractionDetails Expected)[]
        {
            (new PaintTile { X = 12, Y = 14, Color = 5 }, new("PaintTile", PaintColor: 5, Coating: 0)),
            (new PaintWall { X = 12, Y = 14, Coat = 1 }, new("PaintWall", PaintColor: 0, Coating: 1)),
            (new PlaceChest { TileX = 12, TileY = 14, Action = PlaceChestAction.KillDresser, Style = 2 }, new("KillDresser", Style: 2)),
            (new MassWireOperation { StartX = 12, StartY = 14, EndX = 13, EndY = 14, ToolMode = MassWireOperationToolMode.Blue | MassWireOperationToolMode.Cutter },
                new("MassWireOperation", Wiring: WiringToolMode.Blue | WiringToolMode.Cutter))
        };
        foreach (var (packet, details) in actions)
        {
            Assert.That(Process(allowedBase, packet).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(accepted[^1].Intent.Details, Is.EqualTo(details));
        }
        Assert.That(Process(allowedBase, new PlaceTileEntity { X = 12, Y = 14, EntityType = PlaceTileEntityType.KiteAnchor }).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(accepted[^1].Intent.Details.Action, Is.EqualTo("PlaceTileEntity"));
        Assert.That(accepted[^1].Intent.ContentType, Is.EqualTo(9));
        Assert.That(Process(allowedBase, new TELeashedEntityAnchorPlaceItem { TileX = 12, TileY = 14, ItemType = 4367 }).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(accepted[^1].Intent.Details.Action, Is.EqualTo("TELeashedEntityAnchorPlaceItem"));
        Assert.That(accepted[^1].Intent.ContentType, Is.EqualTo(4367));
        var mannequin = new TileEntityDisplayDollItemSync { PlayerId = 4, TileEntityId = 8, ItemData = new() };
        Assert.That(Process(pluginPolicy, mannequin).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(accepted[^1].Intent.Kind, Is.EqualTo(TileInteractionKind.TileEntity));
        Assert.That(accepted[^1].Intent.Start, Is.EqualTo(new WorldTilePosition(10, 10)));
        var pvpSeen = new List<PlayerPvpChangeRequestedEvent>();
        scope.WorldEvents.OnPlayerPvpChangeRequested(pvpSeen.Add);
        scope.WorldEvents.AllowPlayerPvpChange(request => request.RequestedHostile != true);
        var pvp = new PacketProcessorPipeline<PacketView>([new PlayerPacketOwnershipPolicy(), pluginPolicy]);
        Assert.That(Process(pvp, new TogglePvp { PlayerId = 4, PvpEnabled = true }).Reason, Is.EqualTo("packet.pvp_policy.denied"));
        Assert.That(pvpSeen.Single(), Is.EqualTo(new PlayerPvpChangeRequestedEvent(WorldId.Primary, snapshot.Id, snapshot.SessionId!.Value,
            snapshot.Position, PlayerPvpChangeKind.Hostility, false, 0, true)));
        Assert.That(Process(pvp, new PlayerTeam { PlayerId = 4, Team = 2 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(pvpSeen[^1].RequestedTeam, Is.EqualTo(2));
        Assert.That(pvpSeen[^1].RequestedHostile, Is.Null);

        await scope.DisposeAsync();
        Assert.That(Process(allowedBase, tile).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(worldEvents.HasPolicies<PlayerTileInteractionEvent>(), Is.False);
        Assert.That(worldEvents.HasSubscribers<PlayerTileInteractionEvent>(), Is.False);
        Assert.That(worldEvents.HasSubscribers<PlayerTileChangesCommittedEvent>(), Is.False);
        Assert.That(worldEvents.HasPolicies<PlayerPvpChangeRequestedEvent>(), Is.False);
        Assert.That(worldEvents.HasSubscribers<PlayerPvpChangeRequestedEvent>(), Is.False);
    }

    private sealed class TilePolicyThread : IGameThreadDispatcher
    {
        public bool OnThread { get; set; } = true;
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => OnThread;
        public void AssertGameThread() => Assert.That(OnThread, Is.True);
        public bool TryPost(string name, Action action) => throw new NotSupportedException();
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    private sealed class TilePolicyLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }
    [Test]
    public void ProtectedRegionRejectsUnknownPlayer()
    {
        RegionBuildAuthorizationPolicy policy = CreatePolicy(Region());

        PacketProcessingDecision decision = Process(
            policy,
            new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 });

        Assert.That(decision.Reason, Is.EqualTo("packet.region.build_denied"));
    }

    [TestCase("owner")]
    [TestCase("member")]
    [TestCase("group")]
    [TestCase("bypass")]
    public void RegionAccessAllowsAuthorizedPlayer(string access)
    {
        RegionSnapshot region = Region() with
        {
            Owner = access == "owner" ? "Player" : null,
            Members = access == "member" ? Set("Player") : Set(),
            Groups = access == "group" ? Set("builders") : Set()
        };
        string[] permissions = access switch
        {
            "group" => ["vega.group.builders"],
            "bypass" => [RegionBuildAuthorizationPolicy.BypassPermission],
            _ => []
        };
        RegionBuildAuthorizationPolicy policy = CreatePolicy(region, permissions);

        PacketProcessingDecision decision = Process(
            policy,
            new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 });

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [TestCase("protected")]
    [TestCase("build")]
    public void ExplicitPublicFlagAllowsBuilding(string flag)
    {
        RegionSnapshot region = Region() with
        {
            Flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                [flag] = flag == "build"
            }
        };

        PacketProcessingDecision decision = Process(CreatePolicy(region),
            new PlaceTileEntity { X = 15, Y = 15 });

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void MutationOutsideRegionsIsAllowed()
    {
        PacketProcessingDecision decision = Process(CreatePolicy(Region()),
            new PlaceChest { TileX = 80, TileY = 80 });

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void LargeLobbySpawnProtectionIncludesItsBoundaryAndRejectsInvalidRadii()
    {
        var protection = new WorldBuildProtection(() => new(SpawnProtected: true, SpawnRadius: 900),
            _ => { }, WorldId.Primary, new FakeAuthorization([]), () => new WorldTilePosition(2000, 1000));
        Assert.That(protection.Evaluate(WorldId.Primary, new(1), 1100, 100, 1100, 100).Reason,
            Is.EqualTo("packet.build.spawn_protected"));
        Assert.That(protection.Evaluate(WorldId.Primary, new(1), 2901, 1000, 3000, 1000).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(new BuildProtectionState(SpawnRadius: 1000).Validate().SpawnRadius, Is.EqualTo(1000));
        Assert.Throws<InvalidDataException>(() => new BuildProtectionState(SpawnRadius: 1001).Validate());
        Assert.Throws<InvalidDataException>(() => new BuildProtectionState(SpawnRadius: 0).Validate());
    }

    [Test]
    public async Task WorldBuildProtectionIsDurableAndIndependentOfRegionPermissions()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-build-protection", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "world-rules.json");
        BuildProtectionState? Read() => Vega.Terraria.Worlds.WorldGameplayRules.Load(path, WorldId.Primary).BuildProtection;
        void Save(BuildProtectionState state) => Vega.Terraria.Worlds.WorldGameplayRules.SavePrimaryBuildProtection(path, state);
        try
        {
            var authorization = new FakeAuthorization([RegionBuildAuthorizationPolicy.BypassPermission]);
            WorldTilePosition spawn = new(100, 100);
            var protection = new WorldBuildProtection(Read, Save, WorldId.Primary, authorization, () => spawn);
            await protection.ChangeAsync(s => s with { SpawnProtected = true, SpawnRadius = 10 });
            var reopened = new WorldBuildProtection(Read, Save, WorldId.Primary, authorization, () => spawn);
            var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), new FakeDirectory(), authorization, worldProtection: reopened);
            Assert.That(Process(policy, new Tile { Action = TileAction.PlaceTile, TileX = 100, TileY = 100, Value = 1 }).Reason,
                Is.EqualTo("packet.build.spawn_protected"));
            Assert.That(Process(policy, new Tile { Action = TileAction.PlaceTile, TileX = 80, TileY = 80, Value = 1 }).Kind,
                Is.EqualTo(PacketDecisionKind.Allow));
            spawn = new(80, 80);
            Assert.That(Process(policy, new Tile { Action = TileAction.PlaceTile, TileX = 80, TileY = 80, Value = 1 }).Reason,
                Is.EqualTo("packet.build.spawn_protected"));
            Assert.That(Process(policy, new ChestOpen { ChestId = 1, ChestX = 80, ChestY = 80 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            await reopened.ChangeAsync(s => s with { GlobalDisabled = true });
            Assert.That(Process(policy, new Tile { Action = TileAction.PlaceTile, TileX = 200, TileY = 200, Value = 1 }).Reason,
                Is.EqualTo("packet.build.disabled"));
            var bypass = new WorldBuildProtection(Read, Save, WorldId.Primary,
                new FakeAuthorization([WorldBuildProtection.GlobalBypass, WorldBuildProtection.SpawnBypass]), () => spawn);
            Assert.That(bypass.Evaluate(WorldId.Primary, new(4), 80, 80, 80, 80).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(bypass.Evaluate(new("another"), new(4), 80, 80, 80, 80).Reason, Is.EqualTo("packet.build.wrong_world"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public void AuthenticatedAccountIdentityOwnsRegionEvenWhenCharacterNameDiffers()
    {
        RegionSnapshot region = Region() with { Owner = "alice" };
        RegionBuildAuthorizationPolicy policy = new(
            new FakeRegions(region),
            new FakeDirectory(),
            new FakeAuthorization([]),
            new FakeAccountSessions());

        PacketProcessingDecision decision = Process(policy,
            new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 });

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void LiveSectionPasteChecksInteriorProtectedCellsAndEditorSession()
    {
        var editor = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(16,16), false, 0)
            { SessionId = PlayerSessionId.New() };
        var region = Region() with { X = 12, Y = 11, Width = 1, Height = 1 };
        var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(editor), new FakeAuthorization([]));
        Assert.That(policy.CanEditSection(editor, new(10,10,5,5)), Is.False);
        Assert.That(policy.CanEditSection(editor, new(4,4,2,2)), Is.True);
        Assert.That(policy.CanEditSection(editor with { SessionId = PlayerSessionId.New() }, new(4,4,2,2)), Is.False);
    }

    [Test]
    public void TerrainUsesTheCurrentOwnerSessionAndNeverTreatsAnUnavailableSnapshotAsEmpty()
    {
        var world = WorldId.Primary;
        var owner = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(16,16), false, 0)
            { SessionId = PlayerSessionId.New(), WorldId = world };
        var region = Region() with { Owner = "alice" };
        var players = new FakeDirectory(owner);
        RegionBuildAuthorizationPolicy Policy(bool available) => new(new FakeRegions(region, available),
            players, new FakeAuthorization([]), new FakeAccountSessions());
        var policy = Policy(true);
        var edge = new SceneBounds(9, 9, 2, 2);
        Assert.That(policy.CanEditTerrain(world, owner, edge), Is.True);
        Assert.That(policy.CanEditTerrain(world, owner with { SessionId = PlayerSessionId.New() }, edge), Is.False);
        Assert.That(policy.CanEditTerrain(new("other"), owner, edge), Is.False);
        Assert.That(policy.CanEditTerrain(world, null, edge), Is.False);
        Assert.That(policy.CanEditTerrain(world, null, new(8, 8, 2, 2)), Is.True);
        var unavailable = Policy(false);
        Assert.That(unavailable.CanEditTerrain(world, owner, edge), Is.False);
        Assert.That(unavailable.CanEditTerrain(world, null, new(8, 8, 2, 2)), Is.False);
    }

    [Test, NonParallelizable]
    public void NativeProjectileChecksEveryProtectedBlockAndAdjacentWall()
    {
        var old = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY, mode = Main.netMode;
        try
        {
            Main.maxTilesX = Main.maxTilesY = 64;
            Main.netMode = 2;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(64, 64));
            var policy = CreatePolicy(Region() with { X = 29, Y = 29, Width = 3, Height = 3 });
            int checkedCells = 0;
            var thread = new TilePolicyThread();
            using var hooks = new Vega.Terraria.Hooking.NativeGameplayEventHooks(WorldId.Primary, new WorldGameplayEventHub(),
                thread, new TilePolicyLogger(), canChangeTerrain: (actor, area) =>
                {
                    checkedCells++;
                    return policy.CanEditTerrain(WorldId.Primary, actor, area);
                });
            var shot = new global::Terraria.Projectile { owner = 255 };
            Assert.That(hooks.CanChangeTerrain(shot, 27, 30, 1), Is.True);
            Assert.That(hooks.CanChangeTerrain(shot, 28, 30, 1), Is.False);
            Assert.That(hooks.CanChangeTerrain(shot, 30, 30, 0), Is.False);
            thread.OnThread = false;
            Assert.That(hooks.CanChangeTerrain(shot, 40, 40, 0), Is.False);
            thread.OnThread = true;
            if (typeof(TerrariaRuntime.Hooks).GetEvent("ProjectileTerrainChanging") is null)
            {
                Assert.That(Environment.GetEnvironmentVariable("VEGA_REQUIRE_NATIVE_TERRAIN"), Is.Not.EqualTo("1"),
                    "The candidate must ship with the patched runtime.");
                return;
            }

            hooks.Attach();
            var center = Main.tile[30, 30];
            center.type = 1;
            center.active(true);
            Main.tile[30, 29].wall = 40;
            checkedCells = 0;
            shot.ExplodeTiles(new(480, 480), 2, 29, 31, 29, 31, true);
            Assert.That(checkedCells, Is.GreaterThanOrEqualTo(2));
            Assert.That(center.active(), Is.True);
            Assert.That(Main.tile[30, 29].wall, Is.EqualTo(40));

            var kite = typeof(Main).Assembly.GetType("Terraria.GameContent.LeashedEntities.LeashedKite")!;
            var dummy = (global::Terraria.Projectile)kite.GetField("_dummy", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var marker = typeof(global::Terraria.Projectile).GetField("simulatesLeashedKite",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.That(marker.GetValue(dummy), Is.True);
            Assert.That(marker.GetValue(shot), Is.False);
            Assert.That(global::Terraria.Collision.SwitchTiles(dummy, default, 1, 1, default, 3), Is.False);
        }
        finally
        {
            Main.netMode = mode;
            Main.maxTilesX = width;
            Main.maxTilesY = height;
            NativeTileTestGrid.Set(old);
        }
    }

    [Test, NonParallelizable]
    public async Task PluginBuildPreviewUsesLiveProtectionWithoutTriggeringEditPolicies()
    {
        var grid = Main.tile;
        int width = Main.maxTilesX, height = Main.maxTilesY;
        try
        {
            Main.maxTilesX = Main.maxTilesY = 48;
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(48, 48));
            var editor = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, default, false, 0)
                { SessionId = PlayerSessionId.New() };
            var regions = new FakeRegions(Region() with { Width = 1, Height = 1 });
            var permissions = new FakeAuthorization([]);
            var protection = new WorldBuildProtection(() => new(SpawnProtected: true, SpawnRadius: 2),
                _ => { }, WorldId.Primary, permissions, () => new(35, 35));
            var directory = new FakeDirectory(editor);
            var policy = new RegionBuildAuthorizationPolicy(regions, directory, permissions, worldProtection: protection);
            var events = new WorldGameplayEventHub();
            using var tiles = new TerrariaWorldTileService(new TilePolicyThread(), WorldId.Primary);
            tiles.ConfigureSectionEditing(policy.CanEditSection, events);
            await using var scope = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new TilePolicyLogger())
                {
                    NativeWorld = new(WorldId.Primary, null, tiles, null, null, null, null, Regions: regions),
                    World = new(Events: events)
                }, new("Plugin.RegionPreview", Path.GetTempPath()));
            var player = new PluginPlayer(editor, scope.Players, scope.Identity);
            var checks = scope.World.Regions;
            int attempts = 0;
            scope.World.Tiles.Events.AllowTileInteraction(_ => { attempts++; return false; });
            Assert.That(await checks.CanBuildAsync(player, 4, 4), Is.True);
            Assert.That(await checks.CanBuildAsync(player, new(9, 9, 3, 3)), Is.False);
            Assert.That(await checks.CanBuildAsync(player, 35, 35), Is.False);
            Assert.That(await checks.CanBuildAsync(player, int.MaxValue, 0), Is.False);
            Assert.That(await checks.CanBuildAsync(new(editor with { SessionId = PlayerSessionId.New() }, scope.Players, scope.Identity), 4, 4), Is.False);
            Assert.That(await checks.CanBuildAsync(new(editor with { WorldId = new("other") }, scope.Players, scope.Identity), 4, 4), Is.False);
            Assert.That(attempts, Is.Zero);
            Assert.That(tiles.CanEditSection(editor, new(4, 4, 1, 1)), Is.False);
            Assert.That(attempts, Is.EqualTo(1));

            var denied = new RegionBuildAuthorizationPolicy(regions, directory, new FakeAuthorization([], canBuild: false));
            tiles.ConfigureSectionEditing(denied.CanEditSection, events);
            Assert.That(await checks.CanBuildAsync(player, 4, 4), Is.False);
        }
        finally
        {
            NativeTileTestGrid.Set(grid);
            Main.maxTilesX = width;
            Main.maxTilesY = height;
        }
    }

    [Test]
    public void UnavailableRegionSnapshotRejectsEditsEvenOutsidePreviouslyKnownRegions()
    {
        var editor = new PlayerSnapshot(new(4), "Player", false, 100, 100, 20, 20, new(16, 16), false, 0)
            { SessionId = PlayerSessionId.New() };
        var service = new FakeRegions(Region(), available: false);
        var policy = new RegionBuildAuthorizationPolicy(service, new FakeDirectory(editor), new FakeAuthorization([]));
        Assert.That(policy.CanEditSection(editor, new(4, 4, 2, 2)), Is.False);
        Assert.That(Process(policy, new Tile { Action = TileAction.PlaceTile, TileX = 4, TileY = 4 }).Kind,
            Is.EqualTo(PacketDecisionKind.Reject));
    }

    [Test]
    public void MassWireCrossingProtectedRegionIsRejected()
    {
        PacketProcessingDecision decision = Process(CreatePolicy(Region()),
            new MassWireOperation { StartX = 1, StartY = 14, EndX = 40, EndY = 14 });

        Assert.That(decision.Reason, Is.EqualTo("packet.region.build_denied"));
    }

    [Test]
    public void ClientPredictedBreakAndRectangleAreRestoredWhenProtected()
    {
        var region = Region() with { X = 11, Y = 13, Width = 1, Height = 1 };
        var corrections = new List<(WorldTilePosition, WorldTilePosition)>();
        var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(), new FakeAuthorization([]),
            correct: (_, first, last, _) => corrections.Add((first, last)));
        Assert.That(Process(policy, new Tile { Action = TileAction.KillTile, TileX = 11, TileY = 13 }).Reason, Is.EqualTo("packet.region.build_denied"));
        Assert.That(Process(policy, new TileSendSquare { TileX = 10, TileY = 12, Width = 3, Height = 3, TilePayload = new byte[27] }).Reason,
            Is.EqualTo("packet.region.build_denied"));
        Assert.That(corrections, Is.EqualTo(new (WorldTilePosition, WorldTilePosition)[]
            { (new(11,13),new(11,13)), (new(10,12),new(12,14)) }));
        Assert.That(Vega.Terraria.Networking.PacketPipelineClassification.Get(PacketTypes.TileSendSquare).SecurityProcessed, Is.True);
        Assert.That(Process(policy, new Tile { Action = TileAction.KillTile, TileX = 14, TileY = 15 }).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        var denied = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(), new FakeAuthorization([], canBuild: false));
        Assert.That(Process(denied, new Tile { Action = TileAction.KillTile, TileX = 14, TileY = 15 }).Reason, Is.EqualTo("packet.build.permission"));
    }

    [Test]
    public void NearbyChestChecksMatchDirectUseAtTheChestAndRejectStaleSessions()
    {
        var player = new FakeDirectory().SnapshotOnlinePlayers().Single() with { SessionId = PlayerSessionId.New() };
        var players = new FakeDirectory(player);
        var origin = new WorldTilePosition(12, 14);
        var open = new ChestGetContents { TileX = 12, TileY = 14 };
        var region = Region() with { Owner = "alice" };
        void Check(RegionSnapshot rules, bool expected, bool authenticated = true, bool available = true,
            string? permission = null)
        {
            var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(rules, available), players,
                new FakeAuthorization(permission is null ? [] : [permission], canBuild: false), new FakeAccountSessions(authenticated));
            Assert.That(Process(policy, open).Kind == PacketDecisionKind.Allow, Is.EqualTo(expected));
            Assert.That(policy.CanUseChest(player, origin), Is.EqualTo(expected));
            Assert.That(policy.CanUseChest(player with { SessionId = PlayerSessionId.New() }, origin), Is.False);
            Assert.That(policy.CanUseChest(player with { SessionId = null }, origin), Is.False);
            if (available) Assert.That(policy.CanUseChest(player, new(9, 14)), Is.True);
        }

        Check(Region(), false);
        Check(region, false, authenticated: false);
        Check(region, true);
        Check(Region() with { Members = Set("alice") }, true);
        Check(Region() with { Groups = Set("friends") }, true, permission: "vega.group.friends");
        Check(Region() with { Flags = new Dictionary<string, bool> { ["use"] = true } }, true, authenticated: false);
        Check(Region() with { Flags = new Dictionary<string, bool> { ["build"] = true } }, false);
        Check(Region(), false, authenticated: false, permission: RegionBuildAuthorizationPolicy.BypassPermission);
        Check(Region(), true, permission: RegionBuildAuthorizationPolicy.BypassPermission);
        Check(region, false, available: false);
    }

    [Test]
    public void NearbyChestPluginVetoIsPerCandidateAndDetachedWithThePolicy()
    {
        var player = new FakeDirectory().SnapshotOnlinePlayers().Single() with { SessionId = PlayerSessionId.New() };
        var events = new WorldGameplayEventHub();
        var thread = new TilePolicyThread();
        var intents = new PlayerGameplayIntentPolicy(new FakeDirectory(player), new FakeWorldInteractions(new(12, 14)),
            events, thread, WorldId.Primary, p => new(p.Position, p.IsHostile, p.Team), new TilePolicyLogger());
        var origin = new WorldTilePosition(12, 14);
        var seen = new List<PlayerTileInteractionEvent>();
        using var subscription = events.Subscribe<PlayerTileInteractionEvent>(seen.Add);
        using (events.SubscribePolicy<PlayerTileInteractionEvent>(e => e.Start != origin))
        {
            foreach (string action in new[] { "CraftFromChest", "QuickStack", "SmartStack" })
            {
                Assert.That(intents.AllowsNearbyChest(player, origin, action), Is.False);
                Assert.That(seen[^1], Is.EqualTo(new PlayerTileInteractionEvent(WorldId.Primary, player.Id,
                    player.SessionId!.Value, TileInteractionKind.Container, TileInteractionAccess.Use, origin, origin)
                    { Details = new(action) }));
                Assert.That(intents.AllowsNearbyChest(player, new(14, 14), action), Is.True);
            }
        }
        Assert.That(intents.AllowsNearbyChest(player, origin, "QuickStack"), Is.True);
        thread.OnThread = false;
        Assert.That(intents.AllowsNearbyChest(player, origin, "QuickStack"), Is.False);
    }

    [Test]
    public void ProtectedRegionRejectsChestUseByDefault()
    {
        PacketProcessingDecision decision = Process(CreatePolicy(Region()),
            new ChestOpen { ChestId = 1, ChestX = 12, ChestY = 14 });

        Assert.That(decision.Reason, Is.EqualTo("packet.region.use_denied"));
    }

    [Test]
    public void PublicUseFlagAllowsChestUseWithoutOpeningBuild()
    {
        RegionSnapshot region = Region() with
        {
            Flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["protected"] = true,
                ["use"] = true
            }
        };
        RegionBuildAuthorizationPolicy policy = CreatePolicy(region);

        PacketProcessingDecision chest = Process(policy,
            new ChestGetContents { TileX = 12, TileY = 14 });
        PacketProcessingDecision build = Process(policy,
            new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 });

        Assert.Multiple(() =>
        {
            Assert.That(chest.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(build.Reason, Is.EqualTo("packet.region.build_denied"));
        });
    }

    [Test]
    public void ChestItemUsesAuthoritativeChestPositionForRegionCheck()
    {
        RegionSnapshot region = Region();
        var interactions = new FakeWorldInteractions(new WorldTilePosition(12, 14));
        var policy = new RegionBuildAuthorizationPolicy(
            new FakeRegions(region),
            new FakeDirectory(),
            new FakeAuthorization([]),
            accountSessions: null,
            interactions);

        PacketProcessingDecision decision = Process(policy,
            new ChestItem { ChestId = 3, ItemSlot = 1, ItemNetId = 1 });

        Assert.That(decision.Reason, Is.EqualTo("packet.region.use_denied"));
    }

    [Test]
    public void TileEntityInteractionUsesAuthoritativePositionForRegionCheck()
    {
        RegionSnapshot region = Region();
        var interactions = new FakeWorldInteractions(new WorldTilePosition(12, 14));
        var policy = new RegionBuildAuthorizationPolicy(
            new FakeRegions(region),
            new FakeDirectory(),
            new FakeAuthorization([]),
            accountSessions: null,
            interactions);

        PacketProcessingDecision decision = Process(policy,
            new RequestTileEntityInteraction { TileEntityId = 8, PlayerId = 4 });

        Assert.That(decision.Reason, Is.EqualTo("packet.region.build_denied"));
    }

    private static RegionBuildAuthorizationPolicy CreatePolicy(
        RegionSnapshot region,
        IEnumerable<string>? permissions = null) =>
        new(new FakeRegions(region), new FakeDirectory(), new FakeAuthorization(permissions ?? []));

    internal static PacketProcessingDecision Process(
        IPacketProcessor<PacketView> policy,
        TerrariaPacket value)
    {
        using var stream = new MemoryStream();
        value.ToStream(stream, includeHeader: false);
        PacketView packet = PacketView.FromPayload(value.PacketType, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(
            packet,
            PacketDirection.Inbound,
            new ConnectionId(4),
            new PlayerId(4),
            DateTimeOffset.UtcNow);
        return policy.Process(in context);
    }

    private static RegionSnapshot Region() =>
        new(1, "spawn", 10, 10, 20, 20, null)
        {
            WorldId = WorldId.Primary,
            Priority = 10,
            Members = Set(),
            Groups = Set(),
            Flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["protected"] = true
            },
            Revision = 1
        };

    private static IReadOnlySet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);

    private sealed class FakeAuthorization(IEnumerable<string> permissions, bool canBuild = true) : IPlayerAuthorizationService
    {
        private readonly HashSet<string> granted = new(permissions, StringComparer.OrdinalIgnoreCase);

        public bool HasPermission(PlayerId playerId, string permission) => granted.Contains(permission) ||
            canBuild && permission == RegionBuildAuthorizationPolicy.BuildPermission;
        public string? GetEffectiveGroupName(PlayerId playerId) => granted.FirstOrDefault(p => p.StartsWith("vega.group.", StringComparison.Ordinal))?["vega.group.".Length..];
    }

    private sealed class FakeDirectory(PlayerSnapshot? snapshot = null) : IPlayerDirectory, IPlayerSessionLifecycle
    {
        public event Action<PlayerSessionOpened>? Opened { add { } remove { } }
        public event Action<PlayerSessionClosed>? Closed { add { } remove { } }
        private readonly PlayerSnapshot Player = snapshot ?? new(
            new PlayerId(4),
            "Player",
            false,
            100,
            100,
            20,
            20,
            new PlayerPosition(16, 16),
            false,
            0);

        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [Player];

        public bool TryGet(PlayerId id, out PlayerSnapshot? player)
        {
            player = id == Player.Id ? Player : null;
            return player is not null;
        }

        public bool TryFindExact(string name, out PlayerSnapshot? player)
        {
            player = string.Equals(name, Player.Name, StringComparison.OrdinalIgnoreCase) ? Player : null;
            return player is not null;
        }
    }

    private sealed class FakeRegions(RegionSnapshot region, bool available = true) : IRegionService
    {
        public bool TrySnapshotRegions(WorldId worldId, out IReadOnlyList<RegionSnapshot> snapshot)
        {
            snapshot = SnapshotRegions(worldId);
            return available;
        }

        public IReadOnlyList<RegionSnapshot> SnapshotRegions() => [region];

        public RegionSnapshot? FindTopRegion(int tileX, int tileY) =>
            FindTopRegion(WorldId.Primary, tileX, tileY);

        public IReadOnlyList<RegionSnapshot> SnapshotRegions(WorldId worldId) =>
            worldId == region.WorldId ? [region] : [];

        public RegionSnapshot? FindTopRegion(WorldId worldId, int tileX, int tileY) =>
            worldId == region.WorldId && region.Contains(tileX, tileY) ? region : null;

        public ValueTask<RegionMutationResult> CreateAsync(
            WorldId worldId, string name, int x, int y, int width, int height, int priority,
            string? owner, string actor, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<RegionMutationResult> DeleteAsync(
            WorldId worldId, string name, long expectedRevision, string actor,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<RegionMutationResult> UpdateAsync(
            WorldId worldId, string name, RegionUpdate update, long expectedRevision, string actor,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<RegionMutationResult> SetAccessAsync(
            WorldId worldId, string name, RegionAccessKind kind, string subject, bool enabled,
            long expectedRevision, string actor, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Test]
    public void AccountScopedRegionMembershipRequiresAuthenticatedSession()
    {
        var region = Region() with { Members = Set("Player", "alice") };
        var unauthenticated = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(), new FakeAuthorization([]), new FakeAccountSessions(false));
        var authenticated = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(), new FakeAuthorization([]), new FakeAccountSessions());
        var operation = new Tile { Action = TileAction.PlaceTile, TileX = 12, TileY = 14, Value = 1 };
        Assert.That(Process(unauthenticated, operation).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(Process(authenticated, operation).Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    private sealed class FakeAccountSessions(bool authenticated = true, string name = "alice") : IPlayerAccountSessionService
    {
        public bool TryGetAccount(PlayerId playerId, out AccountSnapshot? account)
        {
            account = authenticated ? new AccountSnapshot(new AccountId(1), name, "default", null) { Revision = 1 } : null;
            return authenticated;
        }

        public ValueTask<bool> SetCultureAsync(
            PlayerId playerId,
            string? culture,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class FakeWorldInteractions(WorldTilePosition chestPosition) : IWorldInteractionState
    {
        public bool TryGetActiveChest(PlayerId playerId, out int chestId)
        {
            chestId = 3;
            return true;
        }

        public bool TryGetChestPosition(int chestId, out WorldTilePosition position)
        {
            position = chestPosition;
            return chestId == 3;
        }

        public bool TryGetTileEntityPosition(int tileEntityId, out WorldTilePosition position)
        {
            position = chestPosition;
            return tileEntityId == 8;
        }
    }
}
