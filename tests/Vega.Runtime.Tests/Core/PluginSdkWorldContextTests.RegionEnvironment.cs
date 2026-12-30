using System.Diagnostics;
using NUnit.Framework;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Terraria.Worlds;
using Game = Terraria.Main;
using Native = Terraria;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    [Test, NonParallelizable]
    public void SpawnProtectionExcludesBossesAndStopsOnlyHostilesUntilDisposed()
    {
        var thread = new EventGameThread();
        var mode = Game.netMode;
        var oldWidth = Game.maxTilesX;
        var oldHeight = Game.maxTilesY;
        var oldDedicated = Game.dedServ;
        var npcs = Game.npc;
        var shots = Game.projectile;
        try
        {
            Game.maxTilesX = 1000;
            Game.maxTilesY = 600;
            Game.dedServ = true;
            Game.netMode = 0;
            Game.npc = new Native.NPC[Game.maxNPCs + 1];
            Game.projectile = new Native.Projectile[Game.maxProjectiles + 1];
            Native.NPC Mob(int slot, float x = 1600) => Game.npc[slot] = new Native.NPC
            {
                active = true, position = new(x, 1664), width = 16, height = 16,
                damage = 7, realLife = -1, whoAmI = slot, type = 1
            };
            Native.Projectile Shot(int slot, bool hostile) => Game.projectile[slot] = new Native.Projectile
                { active = true, position = new(1600, 1616), hostile = hostile, width = 8, height = 8, whoAmI = slot };
            var enemy = Mob(0);
            var boss = Mob(1);
            boss.boss = true;
            var citizen = Mob(2);
            citizen.friendly = true;
            var adjacent = Mob(3, 1584);
            var critter = Mob(4);
            critter.damage = 0;
            var hostile = Shot(0, true);
            var friendly = Shot(1, false);
            using var rules = new TerrariaRegionEnvironment(thread, WorldId.Primary, new WorldGameplayEventHub());
            rules.Replace([new(new(100, 100, 10, 10), BanHostile: true)]);
            Assert.Throws<ArgumentOutOfRangeException>(() => rules.Replace([new(new(-1, 0, 20, 20))]));
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(enemy.active, Is.False);
            Assert.That(citizen.active && adjacent.active && critter.active, Is.True);
            Assert.That(boss.active && boss.position.X + boss.width <= 1600 && boss.netUpdate, Is.True);
            Assert.That(hostile.active, Is.False);
            Assert.That(friendly.active, Is.True);
            rules.Dispose();
            enemy.active = true;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Assert.That(enemy.active, Is.True);
            Assert.Throws<ObjectDisposedException>(() => rules.Replace([]));
        }
        finally
        {
            Game.maxTilesX = oldWidth;
            Game.maxTilesY = oldHeight;
            Game.dedServ = oldDedicated;
            Game.netMode = mode;
            Game.npc = npcs;
            Game.projectile = shots;
        }
    }
}
