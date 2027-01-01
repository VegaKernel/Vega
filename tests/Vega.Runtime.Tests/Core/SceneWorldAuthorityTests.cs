using Multiplicity.Packets;
using Multiplicity.Packets.Models;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Runtime;
using Vega.Contracts.Threading;
using Vega.Operations;
using Native = Terraria.Main;
using Vega.Core.Networking;
using Vega.Core.Scenes;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SceneWorldAuthorityTests
{
    private static readonly WorldId Arena = new("arena");
    private static readonly PlayerId Viewer = new(4);

    [Test]
    public async Task AdmissionReservesOnlyTheLastPlaceAndCommitsOnTheLiveSession()
    {
        var scenes = new SceneVisibilityRuntime();
        var activation = Guid.NewGuid();
        using var lobby = scenes.CreateSandbox(Arena, "lobby", "plugin", activation, new(50,50,50,50), 2, default);
        using var target = scenes.CreateSandbox(Arena, "game", "plugin", activation, new(100,50,50,50), 1, default);
        PlayerSnapshot Join(int slot)
        {
            var person = new PlayerSessionOpened(PlayerSessionId.New(), new(slot), "user", DateTimeOffset.UtcNow);
            scenes.OpenSession(Arena, person);
            Assert.That(lobby.TryEnter(SceneSessionObserver.From(person)), Is.True);
            return new(person.PlayerId, "user", false, 100, 100, 20, 20, new(900,900), false, 0)
                { SessionId = person.SessionId, WorldId = Arena };
        }
        var a = Join(2);
        var b = Join(3);
        var navigation = new DelayedNavigation();
        var spawn = new PlayerPosition(1700, 900);
        ValueTask<PlayerOperationResult> Move(PlayerSnapshot p) => scenes.EnterAsync(target, activation, p, spawn, navigation, default);
        Assert.That((await scenes.EnterAsync(target, Guid.NewGuid(), a, spawn, navigation, default)).ErrorCode, Is.EqualTo("sandbox.scene.owner"));
        Assert.That((await scenes.EnterAsync(target, activation, a, new(float.NaN, 0), navigation, default)).IsSuccess, Is.False);
        var row = scenes.SnapshotLayers().Single(l => l.Name == "game");
        Assert.That((row.RoomBounds, row.RoomCapacity), Is.EqualTo(((SceneBounds?)target.Bounds, 1)));
        Assert.That(scenes.OwnedRoom(row.Id, Guid.NewGuid()), Is.Null);
        Assert.That(scenes.CloseEmptyRoom(row.Id, Guid.NewGuid()), Is.False);
        Assert.That((await scenes.EnterAsync(target, activation, a, spawn, navigation, default, row.Id)).IsSuccess, Is.False);
        var moving = Move(a);
        Assert.That(scenes.CloseEmptyRoom(row.Id, activation), Is.False, "A seat is still reserved.");
        Assert.That(moving.IsCompleted, Is.False);
        Assert.That((await Move(b)).ErrorCode, Is.EqualTo("sandbox.scene.full"));
        Assert.That(target.TryEnter(SceneSessionObserver.From(b)), Is.False);
        Assert.That((lobby.PlayerCount, target.PlayerCount), Is.EqualTo((2, 0)));
        navigation.Finish(false);
        Assert.That((await moving).IsSuccess, Is.False);
        Assert.That((lobby.PlayerCount, target.PlayerCount), Is.EqualTo((2, 0)));

        moving = Move(b);
        b = Join(3);
        navigation.Finish(true);
        Assert.That((await moving).IsSuccess, Is.False);
        Assert.That((lobby.PlayerCount, target.PlayerCount), Is.EqualTo((2, 0)));
        moving = Move(b);
        navigation.Finish(true);
        Assert.That((await moving).IsSuccess, Is.True);
        Assert.That((lobby.PlayerCount, target.PlayerCount), Is.EqualTo((1, 1)));
        moving = Move(b);
        target.Dispose();
        navigation.Finish(true);
        Assert.That((await moving).IsSuccess, Is.False);
    }

    private sealed class DelayedNavigation : IPlayerNavigation
    {
        private TaskCompletionSource<bool> ready = null!;
        public void Finish(bool success) => ready.SetResult(success);
        public async ValueTask<PlayerOperationResult> ToSceneAsync(PlayerSnapshot player, PlayerPosition destination,
            SceneBounds bounds, Func<bool> commit, CancellationToken token)
        {
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return await ready.Task && commit() ? PlayerOperationResult.Applied() : PlayerOperationResult.Failed("failed");
        }
        public ValueTask<PlayerOperationResult> ToPositionAsync(PlayerSnapshot p, PlayerPosition target, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> ToPlayerAsync(PlayerSnapshot p, PlayerSnapshot target, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> ToWorldSpawnAsync(PlayerSnapshot p, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<PlayerOperationResult> ToHomeAsync(PlayerSnapshot p, CancellationToken token) => throw new NotSupportedException();
    }

    [Test, NonParallelizable]
    public async Task OperatorRoomRechecksTheMapAndTransfersOnlyItsOwnLiveSessions()
    {
        var old = (Native.maxTilesX, Native.maxTilesY, Native.spawnTileX, Native.spawnTileY, Native.gameMenu, Native.player);
        var previous = Native.tile;
        try
        {
            Native.maxTilesX = Native.maxTilesY = 240;
            Native.spawnTileX = Native.spawnTileY = 60;
            Native.gameMenu = false;
            Native.player = [];
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(240, 240));
            var lifecycle = new RuntimeLifecycleTracker(System.Diagnostics.Stopwatch.GetTimestamp());
            foreach (var stage in Enum.GetValues<RuntimeLifecycleStage>().Where(s => s <= RuntimeLifecycleStage.NetworkReady))
                lifecycle.Advance(stage);
            var navigation = new DelayedNavigation();
            var visibility = new SceneVisibilityRuntime();
            using var rooms = new OperatorRooms(Arena, visibility, null!, new InlineThread(), navigation, lifecycle);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await rooms.CreateAsync(new("spawn", new(50, 50, 20, 20), 1), default));
            await rooms.CreateAsync(new("course", new(100, 100, 30, 30), 1), default);
            var room = visibility.SnapshotLayers().Single();
            var session = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "guest", DateTimeOffset.UtcNow);
            visibility.OpenSession(Arena, session);
            var guest = new PlayerSnapshot(Viewer, "guest", false, 100, 100, 20, 20, default, false, 0)
                { WorldId = Arena, SessionId = session.SessionId };
            var entering = rooms.MoveAsync(guest, null, room.Id, default);
            Assert.That(entering.IsCompleted, Is.False);
            navigation.Finish(true);
            await entering;
            await rooms.CloseAsync(room.Id, default);
            Assert.That(visibility.SnapshotLayers().Single().Observers, Does.Contain(Viewer));
            var leaving = rooms.MoveAsync(guest, room.Id, null, default);
            navigation.Finish(true);
            await leaving;
            await rooms.CloseAsync(room.Id, default);
            Assert.That(visibility.HasArenas, Is.False);
        }
        finally
        {
            NativeTileTestGrid.Set(previous);
            (Native.maxTilesX, Native.maxTilesY, Native.spawnTileX, Native.spawnTileY, Native.gameMenu, Native.player) = old;
        }
    }

    private sealed class InlineThread : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    [Test]
    public void ArenaBoundsGuardParticipantsOutsidersAndWireSpansUntilReleased()
    {
        var visibility = new SceneVisibilityRuntime();
        var policy = new SceneInteractionAuthorityPolicy(new SceneRuntime(), Arena, null, visibility);
        var activation = Guid.NewGuid();
        using var room = visibility.CreateSandbox(Arena, "match", "test", activation, new(100,100,50,50), 2, default);
        var session = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "user", DateTimeOffset.UtcNow);
        visibility.OpenSession(Arena, session);
        var chest = new ChestGetContents { TileX = 100, TileY = 100 };
        var reject = PacketProcessingDecision.Reject("scene.cross_room_interaction");
        Assert.That(Process(policy, chest, PacketTypes.ChestGetContents, Viewer), Is.EqualTo(reject));
        var wire = new MassWireOperation { StartX = 99, StartY = 110, EndX = 150, EndY = 110 };
        Assert.That(Process(policy, wire, PacketTypes.MassWireOperation, Viewer), Is.EqualTo(reject));
        Assert.That(visibility.CanAccessArea(WorldId.Primary, Viewer, new(100,100,1,1)), Is.True);
        Assert.That(room.TryEnter(SceneSessionObserver.From(session)), Is.True);
        Assert.That(Process(policy, chest, PacketTypes.ChestGetContents, Viewer).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(policy, new SignRead { X = 150, Y = 125 }, PacketTypes.SignRead, Viewer), Is.EqualTo(reject));
        Assert.That(visibility.CanAccessArea(Arena, Viewer, new(100,100,50,50)), Is.True);
        Assert.That(visibility.CanAccessArea(Arena, Viewer, new(100,100,51,50)), Is.False);
        visibility.ReleaseSandboxes(activation);
        Assert.That(Process(policy, wire, PacketTypes.MassWireOperation, Viewer).Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void NoArenaProjectilePathDoesNotAllocatePerPacket()
    {
        var policy = new SceneEntityInteractionAuthorityPolicy(new SceneVisibilityRuntime(), Arena);
        using var stream = new MemoryStream();
        new ProjectileNew { Type = 1 }.ToStream(stream, includeHeader: false);
        var packet = PacketView.FromPayload(PacketTypes.ProjectileNew, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(packet, PacketDirection.Inbound,
            new ConnectionId(Viewer.Slot), Viewer, DateTimeOffset.UtcNow);
        Assert.That(policy.Process(in context).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        // Exercise the measured loop before sampling so the first tier transition
        // cannot charge its one-time runtime allocation to the packet path.
        Measure(policy, in context);
        long bytes = Measure(policy, in context);
        Assert.That(bytes, Is.Zero);

        static long Measure(SceneEntityInteractionAuthorityPolicy policy, scoped in PacketProcessingContext<PacketView> context)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++)
                if (policy.Process(in context).Kind != PacketDecisionKind.Allow) Assert.Fail();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Test]
    public void EmptyReservedAreaAlsoProtectsNpcProjectilesAndBothEndsOfItemMoves()
    {
        var visibility = new SceneVisibilityRuntime();
        var state = new Positions();
        var policy = new SceneEntityInteractionAuthorityPolicy(visibility, Arena, state);
        using var room = visibility.CreateSandbox(Arena, "reserved", "test", Guid.NewGuid(), new(10,10,20,20), 2, default);
        void Check(TerrariaPacket packet, PacketTypes type, bool allow)
        {
            Assert.That(Process(policy, packet, type, Viewer).Kind,
                Is.EqualTo(allow ? PacketDecisionKind.Allow : PacketDecisionKind.Reject), type.ToString());
        }
        var strike = new NpcStrike { NpcSlot = 7 };
        var drop = new ItemDrop { ItemIndex = 400, ItemNetId = 8, Stack = 1, PositionX = 160, PositionY = 160 };
        var moveIn = new SyncItemPosition { ItemId = 7, PositionX = 160, PositionY = 160 };
        var moveOut = new SyncItemPosition { ItemId = 7, PositionX = 480, PositionY = 160 };
        var projectile = new ProjectileNew { Key = new ProjectileKey((byte)Viewer.Slot, 1, 1), Type = 1, PositionX = 160, PositionY = 160 };
        Assert.That(visibility.HasAssignments, Is.False);
        Check(strike, PacketTypes.NpcStrike, false);
        Check(drop, PacketTypes.ItemDrop, false);
        Check(moveOut, PacketTypes.SyncItemPosition, false);
        Check(projectile, PacketTypes.ProjectileNew, false);
        state.Position = new(30, 10);
        Check(moveIn, PacketTypes.SyncItemPosition, false);
        Check(moveOut, PacketTypes.SyncItemPosition, true);
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "member", DateTimeOffset.UtcNow);
        visibility.OpenSession(Arena, opened);
        Assert.That(room.TryEnter(SceneSessionObserver.From(opened)), Is.True);
        Check(strike, PacketTypes.NpcStrike, false);
        Check(moveIn, PacketTypes.SyncItemPosition, false);
        state.Position = new(10, 10);
        Check(strike, PacketTypes.NpcStrike, true);
        Check(drop, PacketTypes.ItemDrop, true);
        Check(moveIn, PacketTypes.SyncItemPosition, true);
        Check(moveOut, PacketTypes.SyncItemPosition, false);
        Check(projectile, PacketTypes.ProjectileNew, true);
        Check(new NpcTalk { PlayerId = 4, NpcTalkTarget = -1 }, PacketTypes.NpcTalk, true);
        state.Position = null;
        Check(strike, PacketTypes.NpcStrike, false);
        Check(moveIn, PacketTypes.SyncItemPosition, false);
    }

    private sealed class Positions : IWorldInteractionState
    {
        public WorldTilePosition? Position { get; set; } = new(10, 10);
        public WorldTilePosition? ActiveNpcPosition(int slot) => slot == 7 ? Position : null;
        public WorldTilePosition? DroppedItemPosition(int slot) => slot == 7 ? Position : null;
        public bool TryGetActiveChest(PlayerId playerId, out int chestId) => throw new NotSupportedException();
        public bool TryGetChestPosition(int chestId, out WorldTilePosition position) => throw new NotSupportedException();
        public bool TryGetTileEntityPosition(int tileEntityId, out WorldTilePosition position) => throw new NotSupportedException();
    }

    [Test]
    public void PlayerDamageAndBuffsCannotCrossSandboxRooms()
    {
        var visibility = new SceneVisibilityRuntime();
        var policy = new SceneEntityInteractionAuthorityPolicy(visibility, Arena);
        var activation = Guid.NewGuid();
        using var room = visibility.CreateSandbox(Arena, "room", "test", activation, new(1,1,50,50), 2, default);
        using var next = visibility.CreateSandbox(Arena, "next", "test", activation, new(51,1,50,50), 2, default);
        var from = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "a", DateTimeOffset.UtcNow);
        var to = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(5), "b", DateTimeOffset.UtcNow);
        visibility.OpenSession(Arena, from);
        visibility.OpenSession(Arena, to);
        Assert.That(room.TryEnter(SceneSessionObserver.From(from)), Is.True);
        foreach (var (packet, type) in new (TerrariaPacket, PacketTypes)[]
        {
            (new PlayerAddBuff { PlayerId = 5, Buff = 1, Time = 30 }, PacketTypes.PlayerAddBuff),
            (new PlayerHurtV2 { PlayerId = 5, Damage = 1 }, PacketTypes.PlayerHurtV2)
        })
        {
            Assert.That(next.TryEnter(SceneSessionObserver.From(to)), Is.True);
            Assert.That(Process(policy, packet, type, Viewer), Is.EqualTo(PacketProcessingDecision.Reject("scene.cross_room_interaction")));
            Assert.That(room.TryEnter(SceneSessionObserver.From(to)), Is.True);
            Assert.That(Process(policy, packet, type, Viewer), Is.EqualTo(PacketProcessingDecision.Allow));
        }
    }

    [Test]
    public void OrdinaryVirtualChestOpenIsObservedWithoutPassingToNativeChestMutation()
    {
        var scenes = new SceneRuntime();
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "Viewer", DateTimeOffset.UtcNow);
        scenes.OpenSession(Arena, opened);
        var player = new PlayerSnapshot(Viewer, "Viewer", false, 100, 100, 20, 20, new(1600, 1600), false, 0)
        { WorldId = Arena, SessionId = opened.SessionId };
        using var scene = scenes.CreateScene(Arena, "virtual chest", "test");
        var chest = new SceneVirtualChestDefinition(VirtualChestId.New(), 0, 0, "display", 1, []);
        var overlay = scene.AddOverlay(new SceneOverlayDefinition(default, "container", new(100, 100, 2, 2), 1,
            SceneObserverScope.Global, SceneTileArea.Fill(2, 2, new SceneTile(21, Flags: SceneTileFlags.Active))) { VirtualChests = [chest] });
        var click = new ChestGetContents { TileX = 100, TileY = 100 };
        Assert.That(Process(new SceneInteractionAuthorityPolicy(scenes, Arena, new Directory(player)), click, PacketTypes.ChestGetContents, Viewer),
            Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Assert.That(scenes.TryTakeVirtualChestOpen(scene.Id, overlay, chest.Id, out var request), Is.True);
        Assert.That(request!.Value.Observer, Is.EqualTo(SceneSessionObserver.From(opened)));
    }

    [Test]
    public void OrdinaryVirtualSignReadProducesIntentButCanonicalSignsRemainNative()
    {
        var scenes = new SceneRuntime();
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "Viewer", DateTimeOffset.UtcNow);
        scenes.OpenSession(Arena, opened);
        var player = new PlayerSnapshot(Viewer, "Viewer", false, 100, 100, 20, 20, new(1600, 1600), false, 0)
        { WorldId = Arena, SessionId = opened.SessionId };
        using var scene = scenes.CreateScene(Arena, "virtual sign", "test");
        var sign = new SceneVirtualSignDefinition(VirtualSignId.New(), 0, 0, "Welcome", 1);
        var overlay = scene.AddOverlay(new SceneOverlayDefinition(default, "sign", new(100, 100, 2, 2), 1,
            SceneObserverScope.Global, SceneTileArea.Fill(2, 2, new SceneTile(55, Flags: SceneTileFlags.Active))) { VirtualSigns = [sign] });
        var policy = new SceneInteractionAuthorityPolicy(scenes, Arena, new Directory(player));
        Assert.That(Process(policy, new SignRead { X = 50, Y = 50 }, PacketTypes.SignRead, Viewer),
            Is.EqualTo(PacketProcessingDecision.Allow));
        Assert.That(Process(policy, new SignRead { X = 100, Y = 100 }, PacketTypes.SignRead, Viewer),
            Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Assert.That(scenes.TryTakeVirtualSignRead(scene.Id, overlay, sign.Id, out var request), Is.True);
        Assert.That(request!.Value.Observer, Is.EqualTo(SceneSessionObserver.From(opened)));
        Assert.That(Process(policy, new SignNew { X = 100, Y = 100, Text = "Edited", PlayerId = (byte)Viewer.Slot }, PacketTypes.SignNew, Viewer),
            Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Assert.That(scenes.TryResolveVirtualSign(Arena, SceneSessionObserver.From(opened), 100, 100, out var current), Is.True);
        Assert.That(current!.Value.Definition.Text, Is.EqualTo("Welcome"));
    }

    [Test]
    public void OptedInVirtualSignEditRequiresPriorReadAndExplicitCurrentRevisionApproval()
    {
        var scenes = new SceneRuntime();
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), Viewer, "Viewer", DateTimeOffset.UtcNow);
        scenes.OpenSession(Arena, opened);
        var player = new PlayerSnapshot(Viewer, "Viewer", false, 100, 100, 20, 20, new(1600, 1600), false, 0)
        { WorldId = Arena, SessionId = opened.SessionId };
        using var scene = scenes.CreateScene(Arena, "editable", "test");
        var sign = new SceneVirtualSignDefinition(VirtualSignId.New(), 0, 0, "Welcome", 1, true);
        var overlay = scene.AddOverlay(new SceneOverlayDefinition(default, "sign", new(100, 100, 2, 2), 1,
            SceneObserverScope.Global, SceneTileArea.Fill(2, 2, new SceneTile(55, Flags: SceneTileFlags.Active))) { VirtualSigns = [sign] });
        var policy = new SceneInteractionAuthorityPolicy(scenes, Arena, new Directory(player));
        void Edit(string text, byte playerId) => Assert.That(Process(policy, new SignNew { X = 100, Y = 100, Text = text, PlayerId = playerId },
            PacketTypes.SignNew, Viewer), Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Edit("without read", (byte)Viewer.Slot);
        Assert.That(scenes.TryTakeVirtualSignEdit(scene.Id, overlay, sign.Id, out _), Is.False);
        Assert.That(Process(policy, new SignRead { X = 100, Y = 100 }, PacketTypes.SignRead, Viewer), Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Edit("wrong claimed player", (byte)(Viewer.Slot + 1));
        Assert.That(scenes.TryTakeVirtualSignEdit(scene.Id, overlay, sign.Id, out _), Is.False);
        Edit("new text", (byte)Viewer.Slot);
        Edit("second edit", (byte)Viewer.Slot);
        Assert.That(scenes.TryTakeVirtualSignEdit(scene.Id, overlay, sign.Id, out var request), Is.True);
        Assert.That(request!.Value.Text, Is.EqualTo("new text"));
        Assert.That(scenes.TryResolveVirtualSign(Arena, SceneSessionObserver.From(opened), 100, 100, out var current), Is.True);
        Assert.That(current!.Value.Definition.Text, Is.EqualTo("Welcome"));
        Assert.That(scenes.TryApplyVirtualSignEdit(player with { SessionId = PlayerSessionId.New() }, request.Value, out _), Is.False);
        Assert.That(scenes.TryApplyVirtualSignEdit(player with { Position = new(0, 0) }, request.Value, out _), Is.False);
        using (var covering = scenes.CreateScene(Arena, "cover", "test"))
        {
            covering.AddOverlay(new(default, "cover", new(101, 101, 1, 1), 5, SceneObserverScope.Global, SceneTileArea.Fill(1, 1, SceneTile.Air)));
            Assert.That(scenes.TryApplyVirtualSignEdit(player, request.Value, out _), Is.False);
        }
        Assert.That(scenes.TryApplyVirtualSignEdit(player, request.Value, out var updated), Is.True);
        Assert.That(updated!.Text, Is.EqualTo("new text"));
        Assert.That(updated.Revision, Is.EqualTo(2));
        Assert.That(scenes.TryApplyVirtualSignEdit(player, request.Value, out _), Is.False);
        Assert.That(scenes.TryTakeVirtualSignEdit(scene.Id, overlay, sign.Id, out _), Is.False);
        Assert.That(scenes.TryRequestVirtualSignRead(player, 100, 100), Is.True);
        Assert.That(scenes.TryRequestVirtualSignEdit(player, 100, 100, new string('X', 1025)), Is.False);
        Assert.That(scenes.TryRequestVirtualSignEdit(player, 100, 100, "pending"), Is.True);
        scenes.CloseSession(Arena, new(opened.SessionId, opened.PlayerId, opened.PlayerName, DateTimeOffset.UtcNow));
        scenes.OpenSession(Arena, opened with { SessionId = PlayerSessionId.New() });
        Assert.That(scenes.TryTakeVirtualSignEdit(scene.Id, overlay, sign.Id, out _), Is.False);
    }

    [Test]
    public void TileInteractionUsesTheSceneInTheOwnedWorld()
    {
        var scenes = new SceneRuntime();
        using var scene = scenes.CreateScene(Arena, "preview", "test");
        scene.AddOverlay(new SceneOverlayDefinition(default, "preview", new SceneBounds(100, 100, 1, 1), 1,
            SceneObserverScope.Personal([Viewer]), new SceneTileArea(1, 1, [new SceneTile(1, Flags: SceneTileFlags.Active)])));
        var tile = new Multiplicity.Packets.Tile { TileX = 100, TileY = 100, Action = TileAction.PlaceTile, Value = 1 };
        Assert.That(Process(new SceneInteractionAuthorityPolicy(scenes, Arena), tile, PacketTypes.Tile, Viewer),
            Is.EqualTo(PacketProcessingDecision.Reject("scene.phantom_interaction")));
        Assert.That(Process(new SceneInteractionAuthorityPolicy(scenes, WorldId.Primary), tile, PacketTypes.Tile, Viewer),
            Is.EqualTo(PacketProcessingDecision.Allow));
        Assert.That(Process(new SceneInteractionAuthorityPolicy(scenes, Arena), tile, PacketTypes.Tile, new PlayerId(5)),
            Is.EqualTo(PacketProcessingDecision.Allow));
    }

    [Test]
    public void EntityVisibilityUsesTheSameWorldAsTheIncomingInteraction()
    {
        var visibility = new SceneVisibilityRuntime();
        using var layer = visibility.CreateLayer(Arena, "arena", "test", [Viewer]);
        layer.Assign(new SceneEntity(SceneEntityKind.Npc, 7));
        var strike = new NpcStrike { NpcSlot = 7 };
        Assert.That(Process(new SceneEntityInteractionAuthorityPolicy(visibility, Arena), strike, PacketTypes.NpcStrike, Viewer),
            Is.EqualTo(PacketProcessingDecision.Allow));
        Assert.That(Process(new SceneEntityInteractionAuthorityPolicy(visibility, Arena), strike, PacketTypes.NpcStrike, new PlayerId(5)),
            Is.EqualTo(PacketProcessingDecision.Reject("scene.hidden_entity_interaction")));
        Assert.That(Process(new SceneEntityInteractionAuthorityPolicy(visibility, WorldId.Primary), strike, PacketTypes.NpcStrike, new PlayerId(5)),
            Is.EqualTo(PacketProcessingDecision.Allow));
    }

    [Test]
    public void LocalProjectileOwnerMayRetireItsOwnKeyRegardlessOfAnotherNativeSlotAssignment()
    {
        var visibility = new SceneVisibilityRuntime();
        using var layer = visibility.CreateLayer(Arena, "arena", "test", [Viewer]);
        // A different client can have the same local key.Index. That index
        // does not identify a server-side native projectile slot.
        layer.Assign(new SceneEntity(SceneEntityKind.Projectile, 7));
        var packet = new ProjectileDestroy { Key = new ProjectileKey(5, 7, 1) };
        Assert.That(Process(new SceneEntityInteractionAuthorityPolicy(visibility, Arena), packet,
            PacketTypes.ProjectileDestroy, new PlayerId(5)), Is.EqualTo(PacketProcessingDecision.Allow));
        Assert.That(Process(new ProjectileSpawnSanityPolicy(1000, 2000), packet, PacketTypes.ProjectileDestroy, new PlayerId(5)),
            Is.EqualTo(PacketProcessingDecision.Allow));
    }

    [Test]
    public void HiddenNpcConversationAndOrdinaryInteractionsUseSameScenePolicy()
    {
        var visibility = new SceneVisibilityRuntime();
        using var layer = visibility.CreateLayer(Arena, "arena", "test", [Viewer]);
        layer.Assign(new(SceneEntityKind.Npc, 7));
        var policy = new SceneEntityInteractionAuthorityPolicy(visibility, Arena);
        foreach (var (packet, type) in new (TerrariaPacket, PacketTypes)[]
        {
            (new NpcTalk { PlayerId = 5, NpcTalkTarget = 7 }, PacketTypes.NpcTalk),
            (new CatchNPC { NpcId = 7 }, PacketTypes.CatchNPC),
            (new NpcAddBuff { NpcId = 7, Buff = 1, Time = 10 }, PacketTypes.NpcAddBuff),
            (new UpdateNPCHome { NpcId = 7 }, PacketTypes.UpdateNPCHome)
        })
        {
            Assert.That(Process(policy, packet, type, new PlayerId(5)),
                Is.EqualTo(PacketProcessingDecision.Reject("scene.hidden_entity_interaction")));
            Assert.That(Process(policy, packet, type, Viewer),
                Is.EqualTo(PacketProcessingDecision.Allow));
        }
        Assert.That(Process(policy, new NpcTalk { PlayerId = 5, NpcTalkTarget = -1 },
            PacketTypes.NpcTalk, new PlayerId(5)), Is.EqualTo(PacketProcessingDecision.Allow));
    }

    private static PacketProcessingDecision Process(IPacketProcessor<PacketView> policy, TerrariaPacket model, PacketTypes type, PlayerId player)
    {
        using var stream = new MemoryStream();
        model.ToStream(stream, includeHeader: false);
        var view = PacketView.FromPayload(type, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(view, PacketDirection.Inbound, new ConnectionId(player.Slot), player, DateTimeOffset.UtcNow);
        return policy.Process(in context);
    }

    private sealed class Directory(PlayerSnapshot player) : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [player];
        public bool TryGet(PlayerId id, out PlayerSnapshot? result) { result = id == player.Id ? player : null; return result is not null; }
        public bool TryFindExact(string name, out PlayerSnapshot? result) { result = name == player.Name ? player : null; return result is not null; }
    }
}
