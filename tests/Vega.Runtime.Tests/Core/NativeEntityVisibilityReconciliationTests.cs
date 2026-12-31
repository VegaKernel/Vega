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
        using var projection = new NativeEntityVisibilityProjection(visibility, boundary, WorldId.Primary, new(visibility, WorldId.Primary));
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
    public void ArenaCombatChecksNpcPositionAndPlayerSlotLifetimeBeforeNativeDamage()
    {
        const int owner = 1, victim = 2, slot = 6;
        var world = WorldId.Primary;
        var rooms = new SceneVisibilityRuntime();
        var combat = new NativeArenaCombat(rooms, world);
        using var arena = rooms.CreateSandbox(world, "room", "test", Guid.NewGuid(), new(10,10,20,20), 2, default);
        void Join(int player)
        {
            var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(player), "test", DateTimeOffset.UtcNow);
            rooms.OpenSession(world, opened);
            Assert.That(arena.TryEnter(SceneSessionObserver.From(opened)), Is.True);
        }
        var saved = (NativeMain.npc[slot], NativeMain.projectile[slot], NativeMain.player[owner]);
        try
        {
            Join(owner);
            Join(victim);
            var npc = NativeMain.npc[slot] = new NativeNpc { active = true, position = new(320,320) };
            var hit = global::Terraria.DataStructures.PlayerDeathReason.ByNPC(slot);
            Assert.That(combat.AllowsHit(victim, hit), Is.True);
            npc.position.X = 480;
            Assert.That(combat.AllowsHit(victim, hit), Is.False);
            NativeMain.player[owner] = new global::Terraria.Player { active = true, whoAmI = owner };
            NativeMain.projectile[slot] = new NativeProjectile { active = true, type = 1, owner = owner, key = new(owner, 45, 1) };
            combat.OnAllocation(slot, owner);
            var shot = global::Terraria.DataStructures.PlayerDeathReason.ByProjectile(owner, slot);
            Assert.That(combat.AllowsHit(victim, shot), Is.True);
            Join(owner);
            Assert.That(combat.AllowsHit(victim, shot), Is.False, "same slot, same room, different session");
            combat.OnAllocation(slot, owner);
            Assert.That(combat.AllowsHit(victim, shot), Is.True);
        }
        finally { (NativeMain.npc[slot], NativeMain.projectile[slot], NativeMain.player[owner]) = saved; }
    }

    [Test, NonParallelizable]
    public void ArenaMovementRejectsNpcContactAndMovingDropsWithoutRewindingReusedSlots()
    {
        var world = WorldId.Primary;
        var rooms = new SceneVisibilityRuntime();
        var combat = new NativeArenaCombat(rooms, world);
        using var arena = rooms.CreateSandbox(world, "room", "test", Guid.NewGuid(), new(10, 10, 20, 20), 2, default);
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(1), "test", DateTimeOffset.UtcNow);
        rooms.OpenSession(world, opened);
        Assert.That(arena.TryEnter(SceneSessionObserver.From(opened)), Is.True);
        var saved = (NativeMain.npc, NativeMain.item, NativeMain.projectile, NativeMain.netMode);
        try
        {
            NativeMain.netMode = 0;
            var npc = new NativeNpc { active = true, whoAmI = 0, position = new(80, 320) };
            var drop = new global::Terraria.WorldItem(new global::Terraria.Item(global::Terraria.ID.ItemID.StoneBlock))
                { whoAmI = 0, position = new(320, 320), timeSinceItemSpawned = 5 };
            NativeMain.npc = [npc];
            NativeMain.item = [drop];
            NativeMain.projectile = new NativeProjectile[NativeMain.maxProjectiles + 1];
            combat.Reconcile(true);
            npc.position.X = 320;
            drop.position.X = 80;
            var hit = global::Terraria.DataStructures.PlayerDeathReason.ByNPC(0);
            Assert.That(combat.AllowsHit(1, hit), Is.False, "NPC contact before the corrective tick");
            combat.Reconcile(false);
            Assert.That(npc.position.X, Is.EqualTo(80));
            Assert.That(npc.netUpdate, Is.True);
            Assert.That(drop.position.X, Is.EqualTo(320));
            npc = NativeMain.npc[0] = new NativeNpc { active = true, whoAmI = 0, position = new(320, 320) };
            drop.timeSinceItemSpawned = 0;
            drop.position.X = 80;
            combat.Reconcile(false);
            Assert.That(npc.position.X, Is.EqualTo(320));
            Assert.That(combat.AllowsHit(1, hit), Is.True);
            Assert.That(drop.position.X, Is.EqualTo(80));
        }
        finally { (NativeMain.npc, NativeMain.item, NativeMain.projectile, NativeMain.netMode) = saved; }
    }

    [Test, NonParallelizable]
    public void ServerEffectsKeepTheirOriginalArenaUntilTheNativeSlotIsRecycled()
    {
        const int slot = 6, member = 1, other = 2, outsider = 3;
        var world = WorldId.Primary;
        var rooms = new SceneVisibilityRuntime();
        var combat = new NativeArenaCombat(rooms, world);
        var activation = Guid.NewGuid();
        using var left = rooms.CreateSandbox(world, "left", "test", activation, new(10, 10, 20, 20), 2, default);
        using var right = rooms.CreateSandbox(world, "right", "test", activation, new(30, 10, 20, 20), 2, default);
        void Join(int player, ISandboxScene room)
        {
            var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(player), "test", DateTimeOffset.UtcNow);
            rooms.OpenSession(world, opened);
            Assert.That(room.TryEnter(SceneSessionObserver.From(opened)), Is.True);
        }
        Join(member, left);
        Join(other, right);
        var saved = NativeMain.projectile[slot];
        try
        {
            var effect = NativeMain.projectile[slot] = new NativeProjectile
                { whoAmI = slot, active = true, type = 1, owner = 255, key = new(255, slot, 1), position = new(320, 320) };
            combat.OnAllocation(slot, 255);
            var hit = global::Terraria.DataStructures.PlayerDeathReason.ByProjectile(-1, slot);
            Assert.That(combat.AllowsHit(member, hit), Is.True);
            Assert.That(combat.AllowsHit(other, hit), Is.False);
            Assert.That(combat.CanSeeServerShot(outsider, slot), Is.False);
            effect.position.X = 480;
            Assert.That(combat.IsStale(slot), Is.True);
            Assert.That(combat.AllowsHit(other, hit), Is.False, "crossing does not change ownership");
            combat.OnAllocation(slot, 255);
            Assert.That(combat.AllowsHit(other, hit), Is.True);
            right.Dispose();
            using var replacement = rooms.CreateSandbox(world, "next", "test", activation, right.Bounds, 2, default);
            Join(other, replacement);
            Assert.That(combat.AllowsHit(other, hit), Is.False, "a new round must not inherit the old effect");
            combat.OnAllocation(slot, 255);
            effect.position.X = 80;
            Assert.That(combat.AllowsHit(outsider, hit), Is.True);
            effect.position.X = 320;
            Assert.That(combat.AllowsHit(member, hit), Is.False);
        }
        finally { NativeMain.projectile[slot] = saved; }
    }

    [Test, NonParallelizable]
    public void ArenaSwitchCancelsOldShotBeforeSyncAndDespawnsOnlyTheOldLifetime()
    {
        const int owner = 1, observer = 2, wireSlot = 37;
        var world = WorldId.Primary;
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var hooks = new NativeSceneVisibilityHooks(visibility, boundary, world);
        var activation = Guid.NewGuid();
        using var left = visibility.CreateSandbox(world, "left", "test", activation, new(10, 10, 20, 20), 2, default);
        using var right = visibility.CreateSandbox(world, "right", "test", activation, new(30, 10, 20, 20), 2, default);
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(owner), "shooter", DateTimeOffset.UtcNow);
        var other = new PlayerSessionOpened(PlayerSessionId.New(), new(observer), "observer", DateTimeOffset.UtcNow);
        visibility.OpenSession(world, opened);
        visibility.OpenSession(world, other);
        Assert.That(left.TryEnter(SceneSessionObserver.From(opened)), Is.True);
        Assert.That(right.TryEnter(SceneSessionObserver.From(other)), Is.True);
        var oldProjectiles = NativeMain.projectile;
        var oldPlayers = NativeMain.player;
        var old = (NativeMain.netMode, NativeMain.myPlayer, NativeMain.dedServ);
        var index = NativeTestAccess.ProjectileIndex;
        var saved = (int[,])index.Clone();
        int syncs = 0;
        int teleports = 0;
        var removals = new List<int>();
        void Capture(object? sender, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event != HookEvent.Before || args.Result == HookResult.Cancel) return;
            if (args.MsgType == (int)PacketTypes.ProjectileNew) syncs++;
            if (args.MsgType == (int)PacketTypes.Teleport) teleports++;
            if (args.MsgType == (int)PacketTypes.ProjectileDestroy && float.IsNaN(args.Number2) && float.IsNaN(args.Number3))
                removals.Add(args.Number);
            args.Result = HookResult.Cancel;
        }
        static NativeProjectile Allocate(int local, int generation)
        {
            var shot = NativeProjectile.NewProjectileSetup(new(owner, local, generation));
            shot.owner = owner;
            shot.active = true;
            shot.type = global::Terraria.ID.ProjectileID.WoodenArrowFriendly;
            return shot;
        }
        try
        {
            (NativeMain.netMode, NativeMain.myPlayer, NativeMain.dedServ) = (2, 255, true);
            NativeMain.player = [new(), new() { whoAmI = owner }, new() { whoAmI = observer }];
            NativeMain.projectile = Enumerable.Range(0, 1001).Select(i => new NativeProjectile { whoAmI = i }).ToArray();
            hooks.Attach();
            Hooks.NetMessage.SendData += Capture;
            var shot = Allocate(wireSlot, 3);
            int firstKey = shot.key;
            var secondary = Allocate(wireSlot + 1, 1);
            int secondKey = secondary.key;
            Assert.That(shot.whoAmI, Is.Not.EqualTo(wireSlot));
            void Sync(NativeProjectile p) => global::Terraria.NetMessage.SendData((int)PacketTypes.ProjectileNew, observer, -1, null, p.whoAmI);
            Sync(shot);
            Assert.That(syncs, Is.Zero);
            void Teleport() => global::Terraria.NetMessage.SendData((int)PacketTypes.Teleport, observer, -1, null, 0, owner, 600, 240, 1);
            Teleport();
            Assert.That(teleports, Is.Zero, "teleports must respect the same observer filter as movement");
            Assert.That(right.TryEnter(SceneSessionObserver.From(opened)), Is.True);
            Teleport();
            Assert.That(teleports, Is.EqualTo(1));
            Sync(shot);
            Assert.That(syncs, Is.Zero, "old projectile must not follow its owner into a new match");
            var current = Allocate(wireSlot + 2, 1);
            Sync(current);
            Assert.That(syncs, Is.EqualTo(1));
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(removals, Is.EquivalentTo(new[] { firstKey, secondKey }));
            Assert.That(current.active, Is.True);
            var replacement = Allocate(wireSlot, 4);
            Assert.That(replacement.whoAmI, Is.EqualTo(shot.whoAmI));
            Sync(replacement);
            Assert.That(syncs, Is.EqualTo(2));
            Assert.That(right.Leave(SceneSessionObserver.From(opened)), Is.True);
            Assert.That(right.TryEnter(SceneSessionObserver.From(opened)), Is.True);
            Sync(replacement);
            Assert.That(syncs, Is.EqualTo(2), "same-room readmission has a new lifetime");
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(replacement.active, Is.False);
            var last = Allocate(wireSlot, 5);
            visibility.ReleaseSandboxes(activation);
            Sync(last);
            Assert.That(syncs, Is.EqualTo(2), "last room disposed before a reveal");
            Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(last.active, Is.False);
        }
        finally
        {
            Hooks.NetMessage.SendData -= Capture;
            Array.Copy(saved, index, index.Length);
            NativeMain.player = oldPlayers;
            NativeMain.projectile = oldProjectiles;
            (NativeMain.netMode, NativeMain.myPlayer, NativeMain.dedServ) = old;
        }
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

    [TestCase(-1, 1)]
    [TestCase(1, 0)]
    public void SplitTeleportOnlyAwaitsTheMovingPlayersOwnCopy(int ignore, int expected)
    {
        var old = (NativeMain.netMode, NativeMain.dedServ, NativeMain.myPlayer, NativeMain.player);
        var clients = NativeNetplay.Clients.ToArray();
        var buffers = global::Terraria.NetMessage.buffer.ToArray();
        var sockets = new[] { new RecordingSocket(), new RecordingSocket(), new RecordingSocket() };
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(new InlineDispatcher());
        using var hooks = new NativeSceneVisibilityHooks(visibility, boundary, WorldId.Primary);
        try
        {
            (NativeMain.netMode, NativeMain.dedServ, NativeMain.myPlayer) = (2, true, 255);
            NativeMain.player = new global::Terraria.Player[256];
            boundary.Opened += opened => visibility.OpenSession(WorldId.Primary, opened);
            boundary.Attach();
            for (int slot = 1; slot <= 3; slot++)
            {
                NativeMain.player[slot] = new() { active = true, whoAmI = slot, name = $"p{slot}" };
                global::Terraria.NetMessage.buffer[slot] = new() { whoAmI = slot, broadcast = true };
                Activate(slot, sockets[slot - 1]);
                Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            }
            using var room = visibility.CreateSandbox(WorldId.Primary, "test", "test", Guid.NewGuid(),
                new(90, 90, 30, 30), 2, default);
            for (int slot = 1; slot <= 2; slot++)
            {
                Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
                Assert.That(room.TryEnter(new(player!.Id, player.SessionId!.Value)), Is.True);
            }
            hooks.Attach();
            global::Terraria.NetMessage.SendData((int)PacketTypes.Teleport, -1, ignore, null, 0, 1, 1600, 1600, 1);
            Assert.That(sockets[0].Packets.OfType<Teleport>().Count(), Is.EqualTo(expected));
            Assert.That(sockets[1].Packets.OfType<Teleport>().Single().TargetId, Is.EqualTo(1));
            Assert.That(sockets[2].Packets.OfType<Teleport>(), Is.Empty);
            Assert.That(NativeMain.player[1].unacknowledgedTeleports, Is.EqualTo(expected));
        }
        finally
        {
            (NativeMain.netMode, NativeMain.dedServ, NativeMain.myPlayer, NativeMain.player) = old;
            clients.CopyTo(NativeNetplay.Clients, 0);
            buffers.CopyTo(global::Terraria.NetMessage.buffer, 0);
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
