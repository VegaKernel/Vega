using System.Diagnostics;
using Multiplicity.Packets;
using NUnit.Framework;
using Terraria.Net;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Scenes;
using Vega.Terraria.Hooking;
using Vega.Terraria.Players;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PlayerVisibilityReconciliationTests
{
    [Test]
    public void ConditionalAssignmentNeverReplacesAnotherLayerOrFollowsAReusedSlot()
    {
        var visibility = new SceneVisibilityRuntime();
        var subject = Player(1);
        var session = SceneSessionObserver.From(subject);
        visibility.OpenSession(WorldId.Primary, Open(subject));
        using var room = visibility.CreateSessionLayer(WorldId.Primary, "room", "sandbox", []);
        using var hide = visibility.CreateSessionLayer(WorldId.Primary, "hide", "plugin", []);

        bool one = false, two = false;
        Parallel.Invoke(() => one = room.TryAssignPlayerIfUnassigned(session),
            () => two = hide.TryAssignPlayerIfUnassigned(session));
        Assert.That(one ^ two, Is.True);
        var winner = one ? room : hide;
        var other = one ? hide : room;
        long revision = visibility.Revision;
        Assert.That(winner.TryAssignPlayerIfUnassigned(session), Is.True);
        Assert.That(other.TryAssignPlayerIfUnassigned(session), Is.False);
        Assert.That(visibility.Revision, Is.EqualTo(revision));
        Assert.That(winner.RemovePlayerSession(session), Is.True);
        Assert.That(other.TryAssignPlayerIfUnassigned(session), Is.True);
        Assert.That(winner.AssignPlayerSession(session), Is.True);
        Assert.That(other.RemovePlayerSession(session), Is.False);

        var next = Player(1);
        visibility.OpenSession(WorldId.Primary, Open(next));
        Assert.That(winner.TryAssignPlayerIfUnassigned(session), Is.False);
        Assert.That(other.TryAssignPlayerIfUnassigned(SceneSessionObserver.From(next)), Is.True);
    }

    [Test]
    public void VisibilityRevisionChangesOnlyWhenAnAssignmentOrSessionChanges()
    {
        var visibility = new SceneVisibilityRuntime();
        PlayerSnapshot subject = Player(1), observer = Player(2);
        var entity = new SceneEntity(SceneEntityKind.Player, subject.Id.Slot);
        visibility.OpenSession(WorldId.Primary, Open(subject));
        visibility.OpenSession(WorldId.Primary, Open(observer));

        long before = visibility.Revision;
        visibility.OpenSession(WorldId.Primary, Open(observer));
        using var layer = visibility.CreateSessionLayer(WorldId.Primary, "room", "test", []);
        Assert.That(visibility.Revision, Is.EqualTo(before));

        Assert.That(layer.AssignPlayerSession(SceneSessionObserver.From(subject)), Is.True);
        Assert.That(visibility.Revision, Is.GreaterThan(before));
        long assigned = visibility.Revision;
        layer.AssignPlayerSession(SceneSessionObserver.From(subject));
        layer.SetSessionObservers([]);
        Assert.That(visibility.Revision, Is.EqualTo(assigned));
        Assert.That(visibility.CanObserve(WorldId.Primary, subject.Id, entity), Is.True);
        Assert.That(visibility.CanObserve(WorldId.Primary, observer.Id, entity), Is.False);

        PlayerId[] candidates = [subject.Id, observer.Id];
        Assert.That(visibility.FilterObservers(WorldId.Primary, entity, candidates), Is.EqualTo(1));
        Assert.That(candidates[0], Is.EqualTo(subject.Id));

        layer.SetSessionObservers([SceneSessionObserver.From(observer)]);
        Assert.That(visibility.Revision, Is.GreaterThan(assigned));
        long changed = visibility.Revision;
        visibility.CloseSession(WorldId.Primary, new PlayerSessionClosed(PlayerSessionId.New(), observer.Id, "old", DateTimeOffset.UtcNow));
        Assert.That(visibility.Revision, Is.EqualTo(changed));
        visibility.CloseSession(WorldId.Primary, new PlayerSessionClosed(observer.SessionId!.Value, observer.Id, observer.Name, DateTimeOffset.UtcNow));
        Assert.That(visibility.Revision, Is.GreaterThan(changed));
    }

    [Test]
    public void RestrictedJoinStillReceivesRevealWhenHideWasNotYetSent()
    {
        var visibility = new SceneVisibilityRuntime();
        var subject = Player(1);
        var observer = Player(2);
        var plan = new PlayerVisibilityReconciler();
        using var layer = visibility.CreateLayer(WorldId.Primary, "room", "test", []);
        layer.Assign(new(SceneEntityKind.Player, subject.Id.Slot));
        plan.Plan(visibility.Revision, WorldId.Primary, [subject, observer], visibility.SnapshotLayers());
        Assert.That(plan.HasPending, Is.True);

        // Native packets may already have been suppressed while the hide was queued.
        layer.SetObservers([observer.Id]);
        plan.Plan(visibility.Revision, WorldId.Primary, [subject, observer], visibility.SnapshotLayers());
        var transitions = new List<PlayerVisibilityTransition>();
        plan.Drain(change => { transitions.Add(change); return true; });
        Assert.That(transitions, Is.EqualTo(new[] { new PlayerVisibilityTransition(
            SceneSessionObserver.From(subject), SceneSessionObserver.From(observer), true) }));
        Assert.That(plan.HasHidden, Is.False);
        Assert.That(plan.HasPending, Is.False);
    }

    [Test]
    public void ReusingEitherSlotNeverRevealsRetiredSession()
    {
        var visibility = new SceneVisibilityRuntime();
        var subject = Player(1);
        var observer = Player(2);
        var plan = new PlayerVisibilityReconciler();
        using var layer = visibility.CreateLayer(WorldId.Primary, "room", "test", []);
        layer.Assign(new(SceneEntityKind.Player, subject.Id.Slot));
        plan.Plan(visibility.Revision, WorldId.Primary, [subject, observer], visibility.SnapshotLayers());
        var transitions = new List<PlayerVisibilityTransition>();
        plan.Drain(change => { transitions.Add(change); return true; });
        Assert.That(transitions.Single().Visible, Is.False);

        layer.Dispose();
        plan.Plan(visibility.Revision, WorldId.Primary, [Player(1), Player(2)], visibility.SnapshotLayers());
        transitions.Clear();
        plan.Drain(change => { transitions.Add(change); return true; });
        Assert.That(transitions, Is.Empty);
        Assert.That(plan.HasHidden, Is.False);
    }

    [Test]
    public void TemporarilyUnreadyPeerIsRetriedOnLaterTickAndNotRepeatedWithinBudget()
    {
        var visibility = new SceneVisibilityRuntime();
        var subject = Player(1);
        var observer = Player(2);
        var plan = new PlayerVisibilityReconciler();
        using var layer = visibility.CreateLayer(WorldId.Primary, "room", "test", []);
        layer.Assign(new(SceneEntityKind.Player, subject.Id.Slot));
        plan.Plan(visibility.Revision, WorldId.Primary, [subject, observer], visibility.SnapshotLayers());
        int attempts = 0;
        plan.Drain(change => { attempts++; return false; });
        Assert.That(attempts, Is.EqualTo(1));
        Assert.That(plan.HasPending, Is.True);
        plan.Drain(change => { attempts++; return true; });
        Assert.That(attempts, Is.EqualTo(2));
        Assert.That(plan.HasPending, Is.False);
    }

    [Test]
    public void VisibilityTransitionBudgetsBoundBulkLayerChanges()
    {
        var visibility = new SceneVisibilityRuntime();
        var players = Enumerable.Range(0, 20).Select(Player).ToArray();
        var plan = new PlayerVisibilityReconciler();
        using var layer = visibility.CreateLayer(WorldId.Primary, "room", "test", []);
        foreach (var player in players) layer.Assign(new(SceneEntityKind.Player, player.Id.Slot));
        plan.Plan(visibility.Revision, WorldId.Primary, players, visibility.SnapshotLayers());
        var changes = new List<PlayerVisibilityTransition>();
        plan.Drain(change => { changes.Add(change); return true; });
        Assert.That(changes, Has.Count.EqualTo(PlayerVisibilityReconciler.HideBudget));
        Assert.That(plan.HasPending, Is.True);
        Assert.That(changes.All(change => !change.Visible && change.Subject != change.Observer), Is.True);

        layer.Dispose();
        plan.Plan(visibility.Revision, WorldId.Primary, players, visibility.SnapshotLayers());
        changes.Clear();
        plan.Drain(change => { changes.Add(change); return true; });
        Assert.That(changes, Has.Count.EqualTo(PlayerVisibilityReconciler.RevealBudget));
        Assert.That(changes.All(change => change.Visible), Is.True);
        Assert.That(plan.HasPending, Is.True);
    }

    [Test, NonParallelizable]
    public void NativeTargetedRemovalAndRevealPreservePlayerStateAndFilterMetadata()
    {
        const int subject = 1, observer = 2;
        var oldPlayers = global::Terraria.Main.player;
        var oldProjectiles = global::Terraria.Main.projectile;
        var oldSubject = global::Terraria.Netplay.Clients[subject];
        var oldObserver = global::Terraria.Netplay.Clients[observer];
        int oldMode = global::Terraria.Main.netMode;
        bool oldDedicated = global::Terraria.Main.dedServ;
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var hooks = new NativeSceneVisibilityHooks(visibility, boundary, WorldId.Primary);
        var sends = new List<(int Type, int Target, int Subject, float Value)>();
        void Observe(object? sender, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event != HookEvent.Before || args.Result == HookResult.Cancel) return;
            sends.Add((args.MsgType, args.RemoteClient, args.Number, args.Number2));
            args.Result = HookResult.Cancel; // observe requests without real socket I/O
        }

        try
        {
            global::Terraria.Main.dedServ = true;
            global::Terraria.Main.netMode = 2;
            global::Terraria.Main.player =
            [
                new global::Terraria.Player(),
                new global::Terraria.Player { active = true, whoAmI = subject, name = "Subject" },
                new global::Terraria.Player { active = true, whoAmI = observer, name = "Observer" }
            ];
            global::Terraria.Main.projectile = Enumerable.Range(0, 1000).Select(_ => new global::Terraria.Projectile()).ToArray();
            var subjectClient = Activate(subject, new FixtureSocket());
            var observerClient = Activate(observer, new FixtureSocket());
            boundary.Opened += opened => visibility.OpenSession(WorldId.Primary, opened);
            boundary.Closed += closed => visibility.CloseSession(WorldId.Primary, closed);
            boundary.Attach();
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(subject);
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(observer);
            Assert.That(boundary.TryGet(new PlayerId(subject), out var subjectSnapshot), Is.True);
            Assert.That(boundary.TryGet(new PlayerId(observer), out var observerSnapshot), Is.True);
            using var layer = visibility.CreateSessionLayer(WorldId.Primary, "room", "test", []);
            Assert.That(layer.AssignPlayerSession(SceneSessionObserver.From(subjectSnapshot!)), Is.True);
            hooks.Attach();
            Hooks.NetMessage.SendData += Observe;

            foreach (PacketTypes packet in new[] { PacketTypes.PlayerSlot, PacketTypes.PlayerPlatformInfo, PacketTypes.SyncLoadout,
                         PacketTypes.SyncPlayerChestIndex, PacketTypes.SyncProjectileTrackers, PacketTypes.DeadPlayer })
            {
                var args = new Hooks.NetMessage.SendDataEventArgs
                {
                    Event = HookEvent.Before, MsgType = (int)packet, Number = subject, RemoteClient = observer, IgnoreClient = -1
                };
                Hooks.NetMessage.InvokeSendData(args);
                Assert.That(sends, Is.Empty, $"{packet} must not reach the hidden observer");
            }

            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(sends, Is.EqualTo(new[] { ((int)PacketTypes.PlayerActive, observer, subject, 0f) }));
            sends.Clear();
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(sends, Is.Empty, "unchanged policy must not emit repeated hides");

            layer.SetSessionObservers([SceneSessionObserver.From(observerSnapshot!)]);
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(sends, Does.Contain(((int)PacketTypes.PlayerActive, observer, subject, 1f)));
            Assert.That(sends, Has.Some.Matches<(int Type, int Target, int Subject, float Value)>(send =>
                send.Type == (int)PacketTypes.PlayerInfo && send.Target == observer && send.Subject == subject));
            Assert.That(sends.All(send => send.Target == observer), Is.True);
            Assert.That(global::Terraria.Main.player[subject].active, Is.True);
            Assert.That(global::Terraria.Netplay.Clients[subject], Is.SameAs(subjectClient));
            Assert.That(global::Terraria.Netplay.Clients[observer], Is.SameAs(observerClient));
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            global::Terraria.Main.player = oldPlayers;
            global::Terraria.Main.projectile = oldProjectiles;
            global::Terraria.Netplay.Clients[subject] = oldSubject;
            global::Terraria.Netplay.Clients[observer] = oldObserver;
            global::Terraria.Main.dedServ = oldDedicated;
            global::Terraria.Main.netMode = oldMode;
        }
    }

    private static global::Terraria.RemoteClient Activate(int slot, ISocket socket)
    {
        var client = new global::Terraria.RemoteClient { Id = slot, State = 10 };
        global::Terraria.Netplay.Clients[slot] = client;
        client.Activate(socket);
        client.State = 10;
        return client;
    }
    private static PlayerSnapshot Player(int slot) => new(new(slot), "player" + slot, false,
        100, 100, 20, 20, new(0, 0), false, 0) { SessionId = PlayerSessionId.New() };
    private static PlayerSessionOpened Open(PlayerSnapshot player) =>
        new(player.SessionId!.Value, player.Id, player.Name, DateTimeOffset.UtcNow);

    private sealed class InlineDispatcher : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => true;
    }
    private sealed class FixtureSocket : ISocket
    {
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => throw new NotSupportedException();
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null) => callback(state);
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
    }
}
