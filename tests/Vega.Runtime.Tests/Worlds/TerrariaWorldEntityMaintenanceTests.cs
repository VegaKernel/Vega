using NUnit.Framework;
using Vega.Contracts.Threading;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Vega.Terraria.Players;
using Vega.Terraria.Networking;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture]
[NonParallelizable]
public sealed class TerrariaWorldEntityMaintenanceTests
{
    [Test]
    public void SnapshotIsImmutableProjectionAndRemovalRejectsStaleHandles()
    {
        global::Terraria.WorldItem[] originalItems = global::Terraria.Main.item;
        global::Terraria.Projectile[] originalProjectiles = global::Terraria.Main.projectile;
        int originalNetMode = global::Terraria.Main.netMode;
        try
        {
            var item = new global::Terraria.WorldItem
            {
                timeSinceItemSpawned = 600
            };
            item.inner.SetDefaults(1);
            var projectile = new global::Terraria.Projectile
            {
                active = true,
                minion = true,
                sentry = false
            };
            global::Terraria.Main.item = [new global::Terraria.WorldItem(), item];
            global::Terraria.Main.projectile = [projectile];
            global::Terraria.Main.netMode = 0;
            var dispatcher = new GameThreadDispatcher();
            using var players = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry());
            var maintenance = new TerrariaWorldEntityMaintenance(dispatcher, WorldId.Primary, players);

            WorldEntityCleanupSnapshot snapshot = maintenance.Snapshot(WorldId.Primary);
            WorldProjectileCleanupHandle projectileHandle = snapshot.Projectiles.Single().Handle;
            WorldEntityRemovalResult stale = maintenance.Remove(
                new WorldEntityRemovalRequest(
                    WorldId.Primary,
                    [new WorldItemCleanupHandle(1, 601)],
                    [projectileHandle with { Key = projectileHandle.Key + 1 }]));
            WorldEntityRemovalResult current = maintenance.Remove(
                new WorldEntityRemovalRequest(
                    WorldId.Primary,
                    [snapshot.Items.Single().Handle],
                    [projectileHandle]));

            Assert.Multiple(() =>
            {
                Assert.That(snapshot.Items.Count, Is.EqualTo(1));
                Assert.That(snapshot.Items[0].Handle.SpawnAgeTicks, Is.EqualTo(600));
                Assert.That(snapshot.Projectiles.Count, Is.EqualTo(1));
                Assert.That(snapshot.Projectiles[0].IsMinion, Is.True);
                Assert.That(snapshot.Projectiles[0].IsSentry, Is.False);
                Assert.That(stale, Is.EqualTo(new WorldEntityRemovalResult(0, 0, 1, 1)));
                Assert.That(current.RemovedItems, Is.EqualTo(1));
                Assert.That(current.RemovedProjectiles, Is.EqualTo(1));
                Assert.That(dispatcher.AssertCalls, Is.EqualTo(3));
            });
        }
        finally
        {
            global::Terraria.Main.item = originalItems;
            global::Terraria.Main.projectile = originalProjectiles;
            global::Terraria.Main.netMode = originalNetMode;
        }
    }

    [Test]
    public void ClearOriginFollowsTheLivePlayerBetweenDirectoryRefreshes()
    {
        const int slot = 3;
        var oldPlayer = global::Terraria.Main.player[slot];
        var oldClient = global::Terraria.Netplay.Clients[slot];
        bool oldDedicated = global::Terraria.Main.dedServ;
        int oldNetworkMode = global::Terraria.Main.netMode;
        global::Terraria.Net.Sockets.ISocket socket = new global::Terraria.Net.Sockets.TcpSocket();
        var dispatcher = new GameThreadDispatcher();
        var players = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry());
        var maintenance = new TerrariaWorldEntityMaintenance(dispatcher, WorldId.Primary, players);
        try
        {
            global::Terraria.Main.dedServ = true;
            global::Terraria.Main.netMode = 2;
            var player = new global::Terraria.Player { active = true, whoAmI = slot, name = "clear-origin" };
            global::Terraria.Main.player[slot] = player;
            var client = new global::Terraria.RemoteClient { Id = slot };
            global::Terraria.Netplay.Clients[slot] = client;
            client.Activate(socket);
            client.State = 10;
            players.Attach();
            TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(players.TryGet(new(slot), out var snapshot), Is.True);
            player.position.X = 2345;
            player.position.Y = 3456;
            Assert.That(maintenance.GetOrigin(WorldId.Primary, (snapshot!.Id, snapshot.SessionId!.Value)),
                Is.EqualTo(new PlayerPosition(2345, 3456)));
            Assert.That(maintenance.GetOrigin(WorldId.Primary, (snapshot.Id, PlayerSessionId.New())), Is.Null);
            Assert.That(maintenance.GetOrigin(WorldId.Primary, null), Is.EqualTo(new PlayerPosition(
                global::Terraria.Main.spawnTileX * 16f, global::Terraria.Main.spawnTileY * 16f)));
        }
        finally
        {
            players.Dispose();
            socket.Close();
            global::Terraria.Main.player[slot] = oldPlayer;
            global::Terraria.Netplay.Clients[slot] = oldClient;
            global::Terraria.Main.netMode = oldNetworkMode;
            global::Terraria.Main.dedServ = oldDedicated;
        }
    }

    [Test]
    public void NonPrimaryWorldIsRejectedBeforeTerrariaAccess()
    {
        var dispatcher = new GameThreadDispatcher();
        using var players = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry());
        var maintenance = new TerrariaWorldEntityMaintenance(dispatcher, WorldId.Primary, players);

        Assert.Throws<NotSupportedException>(() => maintenance.Snapshot(new WorldId("sandbox")));
    }

    [Test]
    public void SandboxAdapterRejectsPrimaryBeforeTerrariaAccess()
    {
        var dispatcher = new GameThreadDispatcher();
        var world = new WorldId("sandbox");
        using var players = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        var maintenance = new TerrariaWorldEntityMaintenance(dispatcher, world, players);
        Assert.Throws<NotSupportedException>(() => maintenance.Snapshot(WorldId.Primary));
        Assert.That(dispatcher.AssertCalls, Is.Zero);
    }

    private sealed class GameThreadDispatcher : IGameThreadDispatcher
    {
        public int AssertCalls { get; private set; }
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() => AssertCalls++;
        public bool TryPost(string name, Action action)
        {
            action();
            return true;
        }
        public bool TrySchedule(string name, Func<bool> step)
        {
            step();
            return true;
        }
    }
}
