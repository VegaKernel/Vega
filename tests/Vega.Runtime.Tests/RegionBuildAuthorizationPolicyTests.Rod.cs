using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Terraria.ID;
using Vega.Contracts.Items;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Core.Networking;
using Vega.Regions;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Game = global::Terraria.Main;
using Native = global::Terraria;
using Hooks = global::TerrariaRuntime.Hooks;

namespace Vega.Runtime.Tests;

public sealed partial class RegionBuildAuthorizationPolicyTests
{
    private sealed class RodBan : IContentRestrictionPolicy
    {
        internal (RestrictedContentKind, int)? Denied;
        public bool IsAllowed(PlayerId player, RestrictedContentKind kind, int type) => Denied != (kind, type);
    }

    [Test, NonParallelizable]
    public async Task IceRodRequiresPlacementOwnershipPermissionsAndBuildAreaAndNeverTripsWires()
    {
        const int slot = 4, x = 33, y = 20;
        var state = (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY, Game.rand);
        uint tick = Game.GameUpdateCount;
        var grid = Game.tile;
        var oldPlayers = (Game.player[slot], Game.player[255]);
        var entities = (Game.projectile, Game.npc);
        var clients = Native.Netplay.Clients;
        var oldClients = clients.ToArray();
        var buffers = Native.NetMessage.buffer;
        var oldBuffers = buffers.ToArray();
        var events = new WorldGameplayEventHub();
        var thread = new TilePolicyThread();
        var boundary = new TerrariaPlayerBoundary(thread, new TerrariaConnectionMetadataRegistry());
        var hooks = new NativeGameplayEventHooks(WorldId.Primary, events, thread, new TilePolicyLogger(), boundary);
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY) = (2, 255, true, 96, 96);
            Game.rand = new Native.Utilities.UnifiedRandom(7);
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(96, 96));
            Game.projectile = Enumerable.Range(0, entities.projectile.Length).Select(i => new Native.Projectile { whoAmI = i }).ToArray();
            Game.npc = Enumerable.Range(0, entities.npc.Length).Select(i => new Native.NPC { whoAmI = i }).ToArray();
            for (int i = 0; i < clients.Length; i++) clients[i] = new Native.RemoteClient { Id = i };
            Array.Fill(buffers, new Native.MessageBuffer());
            buffers[slot] = new Native.MessageBuffer { broadcast = true, whoAmI = slot };
            Game.player[255] = new Native.Player { whoAmI = 255 };
            var live = Game.player[slot] = new Native.Player { active = true, statLife = 100, whoAmI = slot,
                position = new(x * 16, y * 16), name = "player" };
            live.inventory[0] = new Native.Item();
            live.inventory[0].SetDefaults(ItemID.IceRod);
            var client = clients[slot];
            client.TileSections = new bool[1, 1];
            client.Activate(new PylonSocket());
            client.State = 10;
            client.TileSections[0, 0] = true;
            var ban = new RodBan();
            boundary.ConfigureContentRestrictions(ban);
            boundary.Attach();
            hooks.Attach();
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
            var source = player! with { Connection = new(new(slot), null, null, ConnectionForwardingProvenance.Direct,
                ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected) };
            var user = new PylonUser(source, "explosiverod");
            var rights = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), boundary, new FakeAuthorization([]));
            var authorized = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), boundary,
                new FakeAuthorization([RegionBuildAuthorizationPolicy.BypassPermission]));
            var intents = new PlayerGameplayIntentPolicy(new FakeDirectory(source), boundary, events, thread, WorldId.Primary,
                p => new(p.Position, false, 0), new TilePolicyLogger());
            var pipeline = new PacketProcessorPipeline<PacketView>([rights, intents]);
            using var tiles = new TerrariaWorldTileService(thread, WorldId.Primary);
            tiles.ConfigureSectionEditing(rights.CanEditSection, events);
            await using var plugin = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new TilePolicyLogger())
                {
                    Players = new(Directory: boundary, Operations: boundary, GameThread: thread),
                    World = new(WorldId.Primary, events),
                    Identity = new(Sessions: user, Permissions: user),
                    NativeWorld = new(WorldId.Primary, null, tiles, null, null, null, null)
                }, new("Test.Rod", Path.GetTempPath()));
            var mode = IceRodEffect.Explosion;
            bool fail = false;
            plugin.World.Tiles.Events.ConfigureIceRod("explosiverod", id =>
                fail ? throw new InvalidOperationException("fixture") : id == source.SessionId ? mode : IceRodEffect.None);
            ushort generation = 0;
            var enemy = Game.npc[0] = new Native.NPC { active = true, whoAmI = 0, type = NPCID.Zombie,
                life = 1000, lifeMax = 1000, position = new(x * 16, y * 16), width = 30, height = 40 };
            void Sync(bool landed)
            {
                var packet = new ProjectileNew { Key = new(slot, 6, generation), Type = ProjectileID.IceBlock,
                    PositionX = x * 16, PositionY = y * 16, VelocityX = landed ? 0 : 2,
                    Flags = ProjectileNewFlags.HasAI0, AI0 = landed ? -1 : 0 };
                using var wire = new MemoryStream();
                packet.ToStream(wire, includeHeader: true);
                wire.ToArray().CopyTo(buffers[slot].readBuffer, 0);
                buffers[slot].GetData(2, (int)wire.Length - 2, out _);
            }
            var tile = Game.tile[x, y];
            var wire = Game.tile[x, y + 1];
            wire.type = TileID.PressurePlates;
            wire.active(true);
            wire.wire(true);
            int Count() => Game.projectile.Count(p => p.active && p.owner == 255);
            void Fire(bool sync = true)
            {
                generation++;
                if (sync) Sync(false);
                tile.active(false);
                var click = new Tile { Action = TileAction.PlaceTile, TileX = x, TileY = y, Value = (short)TileID.MagicalIceBlock };
                Assert.That(Process(pipeline, click).Kind, Is.EqualTo(PacketDecisionKind.Allow));
                tile.type = TileID.MagicalIceBlock;
                tile.active(true);
                if (sync) Sync(true);
                Hooks.Main.NotifyDedicatedTickCompleted(System.Diagnostics.Stopwatch.StartNew());
            }
            Fire(false);
            Assert.That(Count(), Is.Zero);
            Fire();
            Assert.That(Count(), Is.Zero);
            user.Permission = true;
            Fire();
            Assert.That(Count(), Is.Zero, "The tile is outside spawn but the explosion overlaps it.");
            tiles.ConfigureSectionEditing(authorized.CanEditSection, events);
            fail = true;
            Assert.That(events.IceRodPolicy!(source, new(x, y, 1, 1)), Is.EqualTo(IceRodEffect.None));
            fail = false;
            foreach (var restriction in new[] { (RestrictedContentKind.Item, (int)ItemID.IceRod),
                (RestrictedContentKind.Projectile, (int)ProjectileID.Explosives), (RestrictedContentKind.Tile, (int)TileID.Explosives),
                (RestrictedContentKind.Projectile, (int)ProjectileID.DD2ExplosiveTrapT3Explosion) })
            {
                ban.Denied = restriction;
                Fire();
                Assert.That(Count(), Is.Zero);
            }
            ban.Denied = null;
            foreach (var effect in new[] { IceRodEffect.Explosion, IceRodEffect.Boulder, IceRodEffect.BouncyBoulder, IceRodEffect.RollingCactus })
            {
                mode = effect;
                enemy.life = 1000;
                enemy.position = new(x * 16, y * 16);
                NativeTestAccess.GameUpdateCount = unchecked(Game.GameUpdateCount + 31);
                Fire();
                Assert.That(Count(), Is.EqualTo(1), effect.ToString());
                Fire();
                Assert.That(Count(), Is.EqualTo(1), "Cooldown");
                var p = Game.projectile.Single(p => p.active && p.owner == 255);
                var start = p.position;
                p.Update(p.whoAmI);
                Assert.That(p.position, Is.EqualTo(start));
                for (int frame = 0; frame < 8; frame++)
                {
                    enemy.position = p.position;
                    Hooks.Main.NotifyDedicatedTickCompleted(System.Diagnostics.Stopwatch.StartNew());
                }
                Assert.That(p.active, Is.True);
                Assert.That(p.damage, Is.Zero);
                Assert.That(enemy.life, Is.LessThan(1000), $"The effect must deal real, server-owned PvE damage ({effect}).");
                if (effect != IceRodEffect.Explosion) Assert.That(p.position, Is.Not.EqualTo(start));
                user.Permission = false;
                Hooks.Main.NotifyDedicatedTickCompleted(System.Diagnostics.Stopwatch.StartNew());
                Assert.That(Count(), Is.Zero);
                user.Permission = true;
                Assert.That(wire.wire() && wire.active() && wire.type == TileID.PressurePlates, Is.True);
            }
        }
        finally
        {
            hooks.Dispose();
            boundary.Dispose();
            NativeTileTestGrid.Set(grid);
            oldClients.CopyTo(clients, 0);
            oldBuffers.CopyTo(buffers, 0);
            (Game.projectile, Game.npc) = entities;
            (Game.player[slot], Game.player[255]) = oldPlayers;
            NativeTestAccess.GameUpdateCount = tick;
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY, Game.rand) = state;
        }
    }
}
