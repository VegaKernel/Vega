using NUnit.Framework;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Game = global::Terraria.Main;
using Native = global::Terraria;
using Hooks = global::TerrariaRuntime.Hooks;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    [Test, NonParallelizable]
    public async Task ProjectileOwnerRequiresAllocationSyncAndTheOriginalSessionAndWorld()
    {
        const int shooter = 217, target = 218, slot = 120;
        var world = new WorldId("projectile-owner");
        var events = new WorldGameplayEventHub();
        var thread = new EventGameThread();
        using var players = new TerrariaPlayerBoundary(thread, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, thread, new NullLogger(), players);
        await using var plugin = new HotModuleRegistrationScope(WorldEventHost(events), new("Fixture.Projectiles", Path.GetTempPath()));
        var oldMode = (Game.netMode, Game.myPlayer, Game.dedServ);
        var oldPlayers = (Game.player[shooter], Game.player[target]);
        var clients = Native.Netplay.Clients;
        var oldClients = (clients[shooter], clients[target]);
        var oldShot = Game.projectile[slot];
        var oldWorld = Game.tile;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(20, 20));
            players.Attach();
            hooks.Attach();
            PlayerSessionId Open(int id)
            {
                Game.player[id] = new Native.Player { whoAmI = id, active = true, name = $"P{id}", statLife = 100 };
                var client = clients[id] = new Native.RemoteClient { Id = id };
                client.Activate(new StrikeFixtureSocket());
                client.State = 10;
                Hooks.Netplay.NotifyServerPlayerEnteringWorld(id);
                Assert.That(players.TryGet(new(id), out var snapshot), Is.True);
                return snapshot!.SessionId!.Value;
            }

            var first = Open(shooter);
            Open(target);
            var buffer = new Native.MessageBuffer { whoAmI = shooter };
            var shot = Game.projectile[slot] = new Native.Projectile
            {
                whoAmI = slot, active = true, type = 7, owner = shooter, key = new(shooter, 17, 3)
            };
            var npc = NativeTestAccess.WithGeneration(new Native.NPC { whoAmI = 1, active = true, type = 1 }, (byte)1);
            ProjectileEventSnapshot synced = default, removed = default, strike = default;
            PlayerHurtCompletedEvent hurt = default;
            global::On.Terraria.Projectile.orig_NewProjectileSetup original = _ => shot;
            void Allocate() => hooks.ObserveProjectileAllocation(original, shot.key);
            void Sync() => Hooks.MessageBuffer.NotifyServerProjectileSync(buffer, shot);
            PlayerSessionId? Strike()
            {
                Hooks.NPC.NotifyStrikeCompletedWithSource(10, npc, 10, false, shot);
                Assert.That(strike.Key, Is.EqualTo((int)shot.key));
                return strike.OwnerSessionId;
            }

            // A late subscriber cannot retroactively assign a session to a projectile.
            Allocate();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++) Allocate();
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero, "No observers should require no allocations.");
            plugin.WorldEvents.OnProjectileSynchronized(e => synced = e.Projectile);
            plugin.WorldEvents.OnProjectileRemoved(e => removed = e.Projectile);
            plugin.WorldEvents.OnNpcStrikeCompletedWithSource(e => strike = e.Source.Projectile!.Value);
            plugin.WorldEvents.OnPlayerHurtCompleted(e => hurt = e);
            Sync();
            Assert.That(synced.OwnerSessionId, Is.Null);
            Allocate();
            Assert.That(Strike(), Is.Null);
            Sync();
            Assert.That(synced.OwnerSessionId, Is.EqualTo(first));
            Assert.That(Strike(), Is.EqualTo(first));

            void Hurt(Action? duringHit = null)
            {
                var reason = Native.DataStructures.PlayerDeathReason.ByProjectile(shooter, slot);
                hooks.ObserveProjectilePvpCall((_, _, _) =>
                    hooks.HurtCompleted((_, _, _, _, _, _, _, _, _) => { duringHit?.Invoke(); return 5; },
                        Game.player[target], reason, 5, 0, true, false, false, 0, false), shot, default, 0);
                Assert.That(hurt.SourceKind, Is.EqualTo(PlayerHurtSourceKind.NativeProjectile));
            }
            Hurt();
            Assert.That(hurt.NativeProjectile!.Value.OwnerSessionId, Is.EqualTo(first));
            PlayerSessionId second = default;
            Hurt(() => second = Open(shooter));
            Assert.That(hurt.NativeProjectile!.Value.OwnerSessionId, Is.Null);
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(Strike(), Is.Null);
            Sync();
            Assert.That(synced.OwnerSessionId, Is.Null, "A reused player slot cannot claim an existing shot.");

            Allocate();
            Sync();
            Assert.That(Strike(), Is.EqualTo(second));
            clients[shooter].State = 0;
            Assert.That(Strike(), Is.Null, "A closing connection is no longer an active owner.");
            clients[shooter].State = 10;
            shot.key = new(shooter, 17, 4);
            Assert.That(Strike(), Is.Null, "The wire generation changed on a pooled object.");
            Allocate();
            Sync();
            Game.projectile[slot] = new Native.Projectile { whoAmI = slot, key = shot.key, owner = shooter, type = 7 };
            Assert.That(Strike(), Is.Null, "A detached object no longer represents the slot.");
            shot = Game.projectile[slot];
            shot.active = true;
            Assert.That(Strike(), Is.Null, "A replacement object cannot borrow the old binding.");
            Allocate();
            Sync();
            hooks.ObserveProjectileAllocation(_ => shot, default);
            Assert.That(Strike(), Is.Null, "A server-created effect cannot inherit an owner.");

            Allocate();
            buffer.whoAmI = target;
            Sync();
            Assert.That(synced.OwnerSessionId, Is.Null);
            buffer.whoAmI = shooter;
            Allocate();
            Sync();
            shot.active = false;
            Hooks.MessageBuffer.NotifyServerProjectileRemoval(buffer, shot);
            Assert.That(removed.OwnerSessionId, Is.EqualTo(second));
            Assert.That(Strike(), Is.Null, "The removal retires its allocation.");
            shot.active = true;
            Allocate();
            Sync();
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(20, 20));
            Assert.That(Strike(), Is.Null);
            Assert.That(removed.OwnerSessionId, Is.EqualTo(second), "Published values remain detached.");
        }
        finally
        {
            hooks.Dispose();
            players.Dispose();
            Game.projectile[slot] = oldShot;
            (Game.player[shooter], Game.player[target]) = oldPlayers;
            (clients[shooter], clients[target]) = oldClients;
            NativeTileTestGrid.Set(oldWorld);
            (Game.netMode, Game.myPlayer, Game.dedServ) = oldMode;
        }
    }
}
