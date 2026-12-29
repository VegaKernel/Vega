using System.Diagnostics;
using Multiplicity.Packets;
using Multiplicity.Packets.Models;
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
using NativeMain = global::Terraria.Main;
using NativeProjectile = global::Terraria.Projectile;
using NativeProjectileKey = global::Terraria.DataStructures.ProjectileKey;
using NativeNpc = global::Terraria.NPC;
using NativeNetplay = global::Terraria.Netplay;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class NativeEntityVisibilityReconciliationTests
{
    [Test]
    public void RetiringNativeSlotRemovesOnlyItsCurrentWorldAssignment()
    {
        var visibility = new SceneVisibilityRuntime();
        var entity = new SceneEntity(SceneEntityKind.Npc, 4);
        using var primary = visibility.CreateLayer(WorldId.Primary, "primary", "test", []);
        var arena = new WorldId("arena");
        using var other = visibility.CreateLayer(arena, "arena", "test", []);
        primary.Assign(entity);
        other.Assign(entity);
        long before = visibility.Revision;
        Assert.That(visibility.RetireEntity(WorldId.Primary, entity), Is.True);
        Assert.That(visibility.Revision, Is.GreaterThan(before));
        Assert.That(visibility.CanObserve(WorldId.Primary, new PlayerId(1), entity), Is.True);
        Assert.That(visibility.CanObserve(arena, new PlayerId(1), entity), Is.False);
        Assert.That(visibility.RetireEntity(WorldId.Primary, entity), Is.False);
        other.Dispose();
        Assert.That(visibility.HasAssignments, Is.False);
    }

    [Test]
    public void OldNpcGenerationCannotHideOrRevealReplacementIncludingGenerationWrap()
    {
        var visibility = new SceneVisibilityRuntime();
        var plan = new NativeEntityVisibilityReconciler();
        var player = Player(2);
        var entity = new SceneEntity(SceneEntityKind.Npc, 5);
        var original = new NativeEntityLifetime(entity, new object(), 7, 0);
        var current = original;
        NativeEntityLifetime? Capture(SceneEntity _) => current;
        bool IsCurrent(NativeEntityLifetime lifetime) => lifetime.Matches(current);
        using var layer = visibility.CreateLayer(WorldId.Primary, "arena", "test", []);
        layer.Assign(entity);
        plan.Plan(visibility.Revision, WorldId.Primary, [player], visibility.SnapshotLayers(), Capture);
        var delivered = new List<NativeEntityVisibilityTransition>();
        plan.Drain(IsCurrent, change => { delivered.Add(change); return true; });
        Assert.That(delivered.Single().Visible, Is.False);

        layer.Dispose();
        plan.Plan(visibility.Revision, WorldId.Primary, [player], visibility.SnapshotLayers(), Capture);
        // The byte generation can wrap, but a new native NPC is a different
        // reference. A pending reveal must not target it.
        current = new(entity, new object(), 7, 0);
        delivered.Clear();
        plan.Drain(IsCurrent, change => { delivered.Add(change); return true; });
        Assert.That(delivered, Is.Empty);
        Assert.That(plan.HasHistory, Is.False);
    }

    [Test]
    public void ProjectileVisibilityUsesFullLifetimeAndNeverRevealsToItsOwner()
    {
        var visibility = new SceneVisibilityRuntime();
        var plan = new NativeEntityVisibilityReconciler();
        var owner = Player(1);
        var viewer = Player(2);
        var entity = new SceneEntity(SceneEntityKind.Projectile, 40);
        int key = new ProjectileKey(1, 7, 3).ToInt32();
        var pooledObject = new object();
        var current = new NativeEntityLifetime(entity, pooledObject, key, 12, Owner: 1);
        NativeEntityLifetime? Capture(SceneEntity _) => current;
        bool IsCurrent(NativeEntityLifetime lifetime) => lifetime.Matches(current);
        using var layer = visibility.CreateLayer(WorldId.Primary, "arena", "test", []);
        layer.Assign(entity);
        plan.Plan(visibility.Revision, WorldId.Primary, [owner, viewer], visibility.SnapshotLayers(), Capture);
        var delivered = new List<NativeEntityVisibilityTransition>();
        plan.Drain(IsCurrent, change => { delivered.Add(change); return true; });
        Assert.That(delivered.Single().Observer, Is.EqualTo(SceneSessionObserver.From(viewer)));
        Assert.That(delivered.Single().Subject.WireIdentity, Is.EqualTo(key));

        layer.Dispose();
        plan.Plan(visibility.Revision, WorldId.Primary, [owner, viewer], visibility.SnapshotLayers(), Capture);
        // Pooled object and (after wire generation wrap) key alone would
        // compare equal. Allocation epoch keeps them distinct.
        current = current with { Epoch = 13 };
        delivered.Clear();
        plan.Drain(IsCurrent, change => { delivered.Add(change); return true; });
        Assert.That(delivered, Is.Empty);
    }

    [Test]
    public void EntityDeliveryBudgetsAndObserverSessionReuseAreBounded()
    {
        var visibility = new SceneVisibilityRuntime();
        var plan = new NativeEntityVisibilityReconciler();
        var players = Enumerable.Range(1, 20).Select(Player).ToArray();
        var entities = Enumerable.Range(0, 10).Select(i => new SceneEntity(SceneEntityKind.Npc, i))
            .ToDictionary(e => e, e => new NativeEntityLifetime(e, new object(), e.Id + 1, 0));
        using var layer = visibility.CreateLayer(WorldId.Primary, "arena", "test", []);
        foreach (var entity in entities.Keys) layer.Assign(entity);
        plan.Plan(visibility.Revision, WorldId.Primary, players, visibility.SnapshotLayers(), entity => entities[entity]);
        var changes = new List<NativeEntityVisibilityTransition>();
        plan.Drain(_ => true, change => { changes.Add(change); return true; });
        Assert.That(changes, Has.Count.EqualTo(NativeEntityVisibilityReconciler.HideBudget));
        Assert.That(plan.HasPending, Is.True);

        layer.Dispose();
        // Every visible slot now belongs to a fresh connection. Old hides
        // cannot authorize any reveal or removal on those connections.
        plan.Plan(visibility.Revision, WorldId.Primary, players.Select(p => Player(p.Id.Slot)).ToArray(),
            visibility.SnapshotLayers(), entity => entities[entity]);
        changes.Clear();
        plan.Drain(_ => true, change => { changes.Add(change); return true; });
        Assert.That(changes, Is.Empty);
        Assert.That(plan.HasHistory, Is.False);
    }

    [Test, NonParallelizable]
    public void NativeAllocationRetiresOldAssignmentAndKeepsNewEntityUnrestricted()
    {
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var projection = new NativeEntityVisibilityProjection(visibility, boundary, WorldId.Primary);
        using var layer = visibility.CreateLayer(WorldId.Primary, "arena", "test", []);
        var npc = new SceneEntity(SceneEntityKind.Npc, 8);
        var projectile = new SceneEntity(SceneEntityKind.Projectile, 17);
        layer.Assign(npc);
        layer.Assign(projectile);
        var replacement = projection.AllocateNpc((slot, _) => NativeTestAccess.WithGeneration(new NativeNpc { whoAmI = slot}, (byte)(11)), npc.Id, 11);
        Assert.That(replacement.generation, Is.EqualTo(11));
        Assert.That(visibility.CanObserve(WorldId.Primary, new PlayerId(1), npc), Is.True);
        var newKey = new NativeProjectileKey(255, 17, 9);
        var allocated = projection.AllocateProjectile(key => new NativeProjectile { whoAmI = projectile.Id, key = key }, newKey);
        Assert.That((int)allocated.key, Is.EqualTo((int)newKey));
        Assert.That(visibility.CanObserve(WorldId.Primary, new PlayerId(1), projectile), Is.True);
        Assert.That(visibility.HasAssignments, Is.False);
    }

    [Test, NonParallelizable]
    public void OrdinaryProjectileBroadcastReachesObserverInActiveSectionWithoutSceneAssignments()
    {
        const int owner = 1, observer = 2, slot = 12;
        var oldOwner = NativeNetplay.Clients[owner];
        var oldObserver = NativeNetplay.Clients[observer];
        var oldProjectile = NativeMain.projectile[slot];
        var oldBuffers = (global::Terraria.MessageBuffer[])global::Terraria.NetMessage.buffer.Clone();
        int oldMode = NativeMain.netMode;
        bool oldDedicated = NativeMain.dedServ;
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var hooks = new NativeSceneVisibilityHooks(new SceneVisibilityRuntime(), boundary, WorldId.Primary);
        try
        {
            NativeMain.dedServ = true;
            NativeMain.netMode = 2;
            var ownerSocket = new RecordingSocket();
            var observerSocket = new RecordingSocket();
            Activate(owner, ownerSocket);
            Activate(observer, observerSocket);
            for (int i = 0; i < oldBuffers.Length; i++)
                global::Terraria.NetMessage.buffer[i] = new global::Terraria.MessageBuffer { whoAmI = i, broadcast = i == owner || i == observer };
            NativeNetplay.Clients[observer].TileSectionsCheckTime[0, 0] = NativeMain.GameUpdateCount;
            var key = new NativeProjectileKey(owner, 7, 3);
            NativeMain.projectile[slot] = new NativeProjectile
            {
                active = true, whoAmI = slot, owner = owner, key = key, type = global::Terraria.ID.ProjectileID.WoodenArrowFriendly,
                position = new Microsoft.Xna.Framework.Vector2(160, 160), velocity = new Microsoft.Xna.Framework.Vector2(2, 0)
            };
            hooks.Attach();
            global::Terraria.NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, owner, null, slot);
            Assert.That(ownerSocket.Packets, Is.Empty);
            var received = observerSocket.Packets.OfType<ProjectileNew>().Single();
            Assert.That(received.Key.ToInt32(), Is.EqualTo((int)key));
            Assert.That(received.Type, Is.EqualTo(global::Terraria.ID.ProjectileID.WoodenArrowFriendly));
        }
        finally
        {
            Array.Copy(oldBuffers, global::Terraria.NetMessage.buffer, oldBuffers.Length);
            NativeNetplay.Clients[owner] = oldOwner;
            NativeNetplay.Clients[observer] = oldObserver;
            NativeMain.projectile[slot] = oldProjectile;
            NativeMain.netMode = oldMode;
            NativeMain.dedServ = oldDedicated;
        }
    }

    [Test, NonParallelizable]
    public void NativeNpcAndProjectileHideRevealAndDeactivationUseExactWireIdentity()
    {
        const int ownerSlot = 1, observerSlot = 2, npcSlot = 5, serverProjectileSlot = 12, localProjectileSlot = 7;
        var oldPlayers = NativeMain.player;
        var oldNpc = NativeMain.npc[npcSlot];
        var oldProjectiles = NativeMain.projectile;
        var oldOwner = NativeNetplay.Clients[ownerSlot];
        var oldObserver = NativeNetplay.Clients[observerSlot];
        int oldMode = NativeMain.netMode;
        bool oldDedicated = NativeMain.dedServ;
        int oldKeyIndex = NativeTestAccess.ProjectileIndex[ownerSlot, localProjectileSlot];
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var hooks = new NativeSceneVisibilityHooks(visibility, boundary, WorldId.Primary);
        var requests = new List<(int Type, int Recipient, int Entity, float X, float Y)>();
        void Observe(object? _, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event != HookEvent.Before || args.Result == HookResult.Cancel) return;
            requests.Add((args.MsgType, args.RemoteClient, args.Number, args.Number2, args.Number3));
            args.Result = HookResult.Cancel; // inspect native targeted resync calls, no real socket I/O
        }

        try
        {
            NativeMain.dedServ = true;
            NativeMain.netMode = 2;
            NativeMain.player =
            [
                new global::Terraria.Player(),
                new global::Terraria.Player { active = true, whoAmI = ownerSlot, name = "Owner" },
                new global::Terraria.Player { active = true, whoAmI = observerSlot, name = "Observer" }
            ];
            var npc = NativeMain.npc[npcSlot] = NativeTestAccess.WithGeneration(new NativeNpc
            {
                active = true, whoAmI = npcSlot, type = 3, life = 100, lifeMax = 100
            }, (byte)(7));
            // Vanilla SyncOnePlayer enumerates all 1000 projectile slots on reveal.
            NativeMain.projectile = Enumerable.Range(0, 1001).Select(i => new NativeProjectile { whoAmI = i }).ToArray();
            var nativeKey = new NativeProjectileKey(ownerSlot, localProjectileSlot, 3);
            var projectile = NativeMain.projectile[serverProjectileSlot] = new NativeProjectile
            {
                active = true, whoAmI = serverProjectileSlot, owner = ownerSlot, key = nativeKey
            };
            NativeTestAccess.ProjectileIndex[ownerSlot, localProjectileSlot] = serverProjectileSlot;

            var ownerSocket = new RecordingSocket();
            var observerSocket = new RecordingSocket();
            Activate(ownerSlot, ownerSocket);
            Activate(observerSlot, observerSocket);
            boundary.Opened += opened => visibility.OpenSession(WorldId.Primary, opened);
            boundary.Closed += closed => visibility.CloseSession(WorldId.Primary, closed);
            boundary.Attach();
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(ownerSlot);
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(observerSlot);
            Assert.That(boundary.TryGet(new PlayerId(observerSlot), out var observer), Is.True);
            hooks.Attach();
            Hooks.NetMessage.SendData += Observe;

            using var layer = visibility.CreateSessionLayer(WorldId.Primary, "arena", "test", []);
            layer.Assign(new(SceneEntityKind.Npc, npcSlot));
            layer.Assign(new(SceneEntityKind.Projectile, serverProjectileSlot));
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());

            Assert.That(ownerSocket.Packets, Has.Count.EqualTo(1));
            Assert.That(ownerSocket.Packets.Single(), Is.TypeOf<NpcUpdate>());
            Assert.That(observerSocket.Packets, Has.Count.EqualTo(2));
            Assert.That(ownerSocket.SourceBuffers.Single(), Is.SameAs(observerSocket.SourceBuffers[0]),
                "Neutral NPC removal is serialized once per wire identity.");
            var hiddenNpc = observerSocket.Packets.OfType<NpcUpdate>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(hiddenNpc.NpcSlot, Is.EqualTo(npcSlot));
                Assert.That(hiddenNpc.Generation, Is.EqualTo(npc.generation));
                Assert.That(hiddenNpc.NpcNetId, Is.Zero);
                Assert.That(hiddenNpc.Life, Is.Zero);
                Assert.That(hiddenNpc.PositionX, Is.Zero);
                Assert.That(hiddenNpc.PositionY, Is.Zero);
            });
            var hiddenProjectile = observerSocket.Packets.OfType<ProjectileDestroy>().Single();
            Assert.That(hiddenProjectile.Key, Is.EqualTo(ProjectileKey.FromPacked((int)nativeKey)));
            Assert.That(float.IsNaN(hiddenProjectile.PositionX) && float.IsNaN(hiddenProjectile.PositionY), Is.True);

            // The native packet 29 Number argument is the packed key, not the
            // native slot. Suppress hidden-position metadata on finite cleanup.
            var destroy = new Hooks.NetMessage.SendDataEventArgs
            {
                Event = HookEvent.Before, MsgType = (int)PacketTypes.ProjectileDestroy, RemoteClient = observerSlot,
                IgnoreClient = -1, Number = (int)nativeKey, Number2 = 120, Number3 = 240
            };
            Hooks.NetMessage.InvokeSendData(destroy);
            Assert.That(float.IsNaN(destroy.Number2) && float.IsNaN(destroy.Number3), Is.True);
            requests.Clear();

            layer.SetSessionObservers([SceneSessionObserver.From(observer!)]);
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(requests.Any(r => r.Type == (int)PacketTypes.NpcUpdate && r.Recipient == observerSlot && r.Entity == npcSlot), Is.True);
            Assert.That(requests.Any(r => r.Type == (int)PacketTypes.NpcUpdateBuff && r.Recipient == observerSlot && r.Entity == npcSlot), Is.True);
            Assert.That(requests.Any(r => r.Type == (int)PacketTypes.ProjectileNew && r.Recipient == observerSlot && r.Entity == serverProjectileSlot), Is.True);
            Assert.That(requests.All(r => r.Recipient == observerSlot), Is.True);
            Assert.That(npc.active, Is.True);
            Assert.That(npc.life, Is.EqualTo(100));
            Assert.That(projectile.active, Is.True);
            Assert.That((int)projectile.key, Is.EqualTo((int)nativeKey));

            // An independent layer already allows the projectile. Hiding its owner
            // must still remove it from the observer, without changing its simulation.
            Assert.That(boundary.TryGet(new PlayerId(ownerSlot), out var owner), Is.True);
            using (var hidden = visibility.CreateSessionLayer(WorldId.Primary, "vanish", "test", []))
            {
                Assert.That(hidden.TryAssignPlayerIfUnassigned(SceneSessionObserver.From(owner!)), Is.True);
                Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
                Assert.That(observerSocket.Packets.OfType<ProjectileDestroy>().Count(), Is.EqualTo(2));
                Assert.That(ownerSocket.Packets.OfType<ProjectileDestroy>(), Is.Empty);
                requests.Clear();
                var update = new Hooks.NetMessage.SendDataEventArgs
                {
                    Event = HookEvent.Before, MsgType = (int)PacketTypes.ProjectileNew, RemoteClient = observerSlot,
                    IgnoreClient = -1, Number = serverProjectileSlot
                };
                Hooks.NetMessage.InvokeSendData(update);
                Assert.That(requests, Is.Empty);
            }
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(requests.Count(r => r.Type == (int)PacketTypes.ProjectileNew && r.Recipient == observerSlot && r.Entity == serverProjectileSlot), Is.EqualTo(1));
            Assert.That(projectile.active, Is.True);

            // Native deactivation while an observer is disallowed sends only
            // a neutral removal, not the hidden NPC's actual state.
            layer.SetSessionObservers([]);
            npc.active = false;
            int prior = observerSocket.Packets.Count;
            var deactivation = new Hooks.NetMessage.SendDataEventArgs
            {
                Event = HookEvent.Before, MsgType = (int)PacketTypes.NpcUpdate, RemoteClient = observerSlot,
                IgnoreClient = -1, Number = npcSlot
            };
            Assert.That(Hooks.NetMessage.InvokeSendData(deactivation), Is.EqualTo(HookResult.Cancel));
            Assert.That(observerSocket.Packets.Count, Is.EqualTo(prior + 1));
            Assert.That(((NpcUpdate)observerSocket.Packets.Last()).Life, Is.Zero);
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            NativeMain.player = oldPlayers;
            NativeMain.npc[npcSlot] = oldNpc;
            NativeMain.projectile = oldProjectiles;
            NativeTestAccess.ProjectileIndex[ownerSlot, localProjectileSlot] = oldKeyIndex;
            NativeNetplay.Clients[ownerSlot] = oldOwner;
            NativeNetplay.Clients[observerSlot] = oldObserver;
            NativeMain.netMode = oldMode;
            NativeMain.dedServ = oldDedicated;
        }
    }

    private static PlayerSnapshot Player(int slot) => new(new(slot), "player" + slot, false,
        100, 100, 20, 20, new(0, 0), false, 0) { SessionId = PlayerSessionId.New() };

    private static void Activate(int slot, ISocket socket)
    {
        var client = new global::Terraria.RemoteClient { Id = slot };
        NativeNetplay.Clients[slot] = client;
        client.Activate(socket);
        client.State = 10;
    }

    private sealed class InlineDispatcher : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => true;
    }

    private sealed class RecordingSocket : ISocket
    {
        public List<TerrariaPacket> Packets { get; } = [];
        public List<byte[]> SourceBuffers { get; } = [];
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => throw new NotSupportedException();
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            SourceBuffers.Add(data);
            Packets.Add(TerrariaPacket.Deserialize(data, offset, size));
            callback(state);
        }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
    }
}
