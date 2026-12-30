using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Core.Worlds;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Game = Terraria.Main;
using Creative = Terraria.GameContent.Creative;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    [Test, NonParallelizable]
    public async Task TimeFreezeUsesNativeStateAndRejectsMixedOrForeignPatches()
    {
        var thread = new EventGameThread { OnThread = true };
        var clock = new MonotonicWorldClock(WorldClockOptions.Default with { Enabled = true });
        using var sync = new TerrariaWorldClockSynchronizer(clock, new NullLogger());
        var service = new TerrariaWorldEnvironmentService(thread, WorldId.Primary, clock);
        Creative.CreativePowerManager.Initialize();
        var power = Creative.CreativePowerManager.Instance.GetPower<Creative.CreativePowers.FreezeTime>();
        var previous = (power.Enabled, Game.netMode, Game.gameMenu);
        try
        {
            Game.netMode = 0;
            Game.gameMenu = false;
            power.SetPowerInfo(true);
            var change = new WorldEnvironmentPatch { ToggleTimeFreeze = true };
            Assert.That((await service.PatchAsync(new(new("other"), change, "test"))).IsSuccess, Is.False);
            Assert.That((await service.PatchAsync(new(WorldId.Primary, change with { RainIntensity = .8f }, "test"))).IsSuccess, Is.False);
            Assert.That(power.Enabled, Is.True);
            var resumed = await service.PatchAsync(new(WorldId.Primary, change, "test"));
            Assert.That(resumed.Snapshot?.IsTimeFrozen, Is.False);
            Assert.That(power.Enabled, Is.False);
            sync.OnTick();
            Assert.That(clock.SnapshotWorldClocks(), Has.Count.EqualTo(1));
            power.SetPowerInfo(true); // Direct Journey client change, without a Vega world patch.
            sync.OnTick();
            sync.OnTick();
            Assert.That(clock.SnapshotWorldClocks(), Is.Empty);
            power.SetPowerInfo(false);
            sync.OnTick();
            Assert.That(clock.SnapshotWorldClocks().Single().CorrectionCount, Is.Zero);
            var stopped = await service.PatchAsync(new(WorldId.Primary, change, "test"));
            Assert.That(stopped.Snapshot?.IsTimeFrozen, Is.True);
            Assert.That(power.Enabled, Is.True);
            Assert.That(clock.SnapshotWorldClocks(), Is.Empty);
        }
        finally
        {
            Game.netMode = previous.netMode;
            Game.gameMenu = previous.gameMenu;
            power.SetPowerInfo(previous.Enabled);
        }
    }

    [TestCase(5, true)]
    [TestCase(24, true)]
    [TestCase(60, false)]
    [TestCase(60, true)]
    [NonParallelizable]
    public void WorldClockLetsNativeAccelerationFinishBeforeResumingCorrections(int rate, bool day)
    {
        var clock = new MonotonicWorldClock(WorldClockOptions.Default with { Enabled = true });
        using var sync = new TerrariaWorldClockSynchronizer(clock, new NullLogger());
        Creative.CreativePowerManager.Initialize();
        var power = Creative.CreativePowerManager.Instance.GetPower<Creative.CreativePowers.FreezeTime>();
        var previous = (power.Enabled, Game.dedServ, Game.gameMenu, Game.dayRate, Game.dayTime, Game.time,
            Game.fastForwardTimeToDawn, Game.fastForwardTimeToDusk);
        try
        {
            Game.dedServ = false;
            Game.gameMenu = false;
            power.SetPowerInfo(false);
            Game.dayRate = 1;
            Game.dayTime = day;
            Game.fastForwardTimeToDawn = Game.fastForwardTimeToDusk = false;
            Game.time = 1000;
            sync.OnTick();
            Assert.That(clock.SnapshotWorldClocks(), Has.Count.EqualTo(1));

            if (rate == 60)
            {
                // A dial request may arrive one tick before dayRate changes.
                Game.fastForwardTimeToDawn = !day;
                Game.fastForwardTimeToDusk = day;
                sync.OnTick();
                Assert.That(clock.SnapshotWorldClocks(), Is.Empty);
            }
            Game.dayRate = rate;
            for (int i = 1; i <= 30; i++)
            {
                Game.time += rate;
                sync.OnTick();
                Assert.That(Game.time, Is.EqualTo(1000 + i * rate));
            }
            Assert.That(clock.SnapshotWorldClocks(), Is.Empty);

            Game.fastForwardTimeToDawn = Game.fastForwardTimeToDusk = false;
            Game.dayTime = !day;
            Game.time = 16;
            Game.dayRate = 1;
            sync.OnTick();
            Assert.That(Game.time, Is.EqualTo(16));
            Assert.That(clock.SnapshotWorldClocks().Single().CorrectionCount, Is.Zero);
        }
        finally
        {
            Game.dedServ = previous.dedServ;
            Game.gameMenu = previous.gameMenu;
            Game.fastForwardTimeToDawn = previous.fastForwardTimeToDawn;
            Game.fastForwardTimeToDusk = previous.fastForwardTimeToDusk;
            Game.dayRate = previous.dayRate;
            Game.dayTime = previous.dayTime;
            Game.time = previous.time;
            power.SetPowerInfo(previous.Enabled);
        }
    }

    private sealed class NoPvpBypass : IPlayerAuthorizationService
    {
        public bool HasPermission(PlayerId id, string permission) => false;
    }

    [Test, NonParallelizable]
    public async Task TogglePvpHonorsReadinessModesGearAndVetoBeforeBroadcast()
    {
        const int slot = 230;
        var events = new WorldGameplayEventHub();
        using var players = new TerrariaPlayerBoundary(new EventGameThread { OnThread = true });
        var clients = global::Terraria.Netplay.Clients;
        var backup = (global::Terraria.RemoteClient[])clients.Clone();
        var previous = (Game.netMode, Game.myPlayer, Game.dedServ);
        var oldPlayer = Game.player[slot];
        int sent = 0;
        void Observe(object? sender, global::HookEvents.Terraria.NetMessage.SendDataEventArgs data)
        {
            if (data.msgType != (int)Multiplicity.Packets.PacketTypes.TogglePvp || data.number != slot) return;
            data.ContinueExecution = false;
            if (data.remoteClient == -1) sent++;
        }
        global::HookEvents.Terraria.NetMessage.SendData += Observe;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            players.Attach();
            var live = Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "Pvp", statLife = 100 };
            clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            clients[slot].Activate(new StrikeFixtureSocket());
            clients[slot].State = (int)TerrariaConnectionState.FullyConnected;
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(players.TryGet(new(slot), out var snapshot), Is.True);
            bool ready = false;
            NativeWorldGameplayRules Rules(WorldGameplayRules mode) =>
                new(mode, players, new NoPvpBypass(), new CommandDispatcher([]), _ => ready, events);
            using (var forced = Rules(new(WorldPvpMode.Disabled)))
            {
                forced.Attach();
                Assert.That((await players.TogglePvpAsync(snapshot!)).ErrorCode, Is.EqualTo("pvp.forced_mode"));
            }
            using var rules = Rules(new() { PvpRestrictions = new() { Armor = [1] } });
            rules.Attach();
            Assert.That((await players.TogglePvpAsync(snapshot!)).IsSuccess, Is.False);
            ready = true;
            live.armor[0].type = 1;
            Assert.That((await players.TogglePvpAsync(snapshot!)).ErrorCode, Is.EqualTo("pvp.invalid_gear"));
            live.armor[0].type = 0;
            using (events.SubscribePolicy<PlayerPvpChangeRequestedEvent>(eventData => eventData.RequestedHostile != true))
                Assert.That((await players.TogglePvpAsync(snapshot!)).ErrorCode, Is.EqualTo("pvp.denied"));
            Assert.That((live.hostile, sent), Is.EqualTo((false, 0)));
            Assert.That((await players.TogglePvpAsync(snapshot!)).IsSuccess, Is.True);
            Assert.That((live.hostile, sent), Is.EqualTo((true, 1)));
            Assert.That((await players.SetPvpAsync(snapshot!, true)).IsSuccess, Is.True);
            Assert.That((live.hostile, sent), Is.EqualTo((true, 1)), "An unchanged state is not broadcast.");
            Assert.That((await players.TogglePvpAsync(snapshot!)).IsSuccess, Is.True);
            Assert.That((live.hostile, sent), Is.EqualTo((false, 2)));
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= Observe;
            players.Dispose();
            Game.player[slot] = oldPlayer;
            Array.Copy(backup, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ) = previous;
        }
    }

    [Test, NonParallelizable]
    public async Task AdjustedHitsReachNativeDamageAndEveryObserver()
    {
        const int attacker = 231, target = 232, viewer = 233;
        var thread = new EventGameThread { OnThread = true };
        var events = new WorldGameplayEventHub();
        using var players = new TerrariaPlayerBoundary(thread);
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger())
        {
            Players = new(Directory: players, Operations: players, GameThread: thread),
            World = new(WorldId.Primary, events)
        }, new("Test.Hits", Path.GetTempPath()));
        var clients = global::Terraria.Netplay.Clients;
        var buffers = global::Terraria.NetMessage.buffer;
        var backup = (Clients: clients.ToArray(), Buffers: buffers.ToArray(), Players: Game.player.ToArray());
        var previous = (Game.netMode, Game.myPlayer, Game.dedServ, Game.rand);
        var hits = new List<(int Recipient, int Ignored, int Damage, bool Critical)>();
        var health = new List<(int Recipient, int Player)>();
        void Observe(object? sender, global::HookEvents.Terraria.NetMessage.SendDataEventArgs data)
        {
            data.ContinueExecution = false;
            if (data.msgType == (int)Multiplicity.Packets.PacketTypes.PlayerHurtV2)
                hits.Add((data.remoteClient, data.ignoreClient, (int)data.number2, ((int)data.number4 & 1) != 0));
            if (data.msgType == (int)Multiplicity.Packets.PacketTypes.PlayerHp) health.Add((data.remoteClient, data.number));
        }
        global::HookEvents.Terraria.NetMessage.SendData += Observe;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.rand) = (2, 255, true, new(7));
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            players.Attach();
            foreach (int slot in new[] { attacker, target, viewer })
            {
                Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = $"P{slot}", statLife = 400, statLifeMax = 400, hostile = true };
                clients[slot] = new global::Terraria.RemoteClient { Id = slot };
                clients[slot].Activate(new StrikeFixtureSocket());
                clients[slot].State = (int)TerrariaConnectionState.FullyConnected;
                buffers[slot] = new global::Terraria.MessageBuffer { broadcast = true, whoAmI = slot };
                global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            }
            var victim = Game.player[target];
            PlayerHitRequest? seen = null;
            PlayerHitAdjustment answer = default;
            bool fail = false;
            scope.WorldEvents.AdjustPlayerHits(hit =>
            {
                seen = hit;
                return fail ? throw new InvalidOperationException("fixture") : answer;
            });
            Assert.Throws<InvalidOperationException>(() => scope.WorldEvents.AdjustPlayerHits(_ => default));
            using var rules = new NativeWorldGameplayRules(new(), players, new NoPvpBypass(), new CommandDispatcher([]), _ => true, events);
            rules.Attach();
            int Hit(short damage, bool critical, string? customReason = null)
            {
                (seen, victim.statLife, victim.immune) = (null, 100_000, false);
                hits.Clear();
                health.Clear();
                using var wire = new MemoryStream();
                using var writer = new BinaryWriter(wire);
                writer.Write((byte)Multiplicity.Packets.PacketTypes.PlayerHurtV2);
                writer.Write((byte)target);
                var reason = customReason is null ? global::Terraria.DataStructures.PlayerDeathReason.ByPlayer(attacker)
                    : global::Terraria.DataStructures.PlayerDeathReason.ByCustomReason(customReason);
                reason.WriteSelfTo(writer);
                writer.Write(damage);
                writer.Write((byte)2);
                writer.Write((byte)(critical ? 3 : 2));
                writer.Write((sbyte)-1);
                wire.ToArray().CopyTo(buffers[attacker].readBuffer, 0);
                buffers[attacker].GetData(0, (int)wire.Length, out _);
                global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(System.Diagnostics.Stopwatch.StartNew());
                return 100_000 - victim.statLife;
            }

            Assert.That(Hit(50, false), Is.EqualTo(50));
            Assert.That((seen!.Value.Attacker.Slot, seen.Value.Victim.Slot, seen.Value.Damage, seen.Value.Critical),
                Is.EqualTo((attacker, target, 50, false)));
            Assert.That(health, Is.Empty, "An unchanged hit needs no correction.");

            answer = new(Damage: 20);
            Assert.That(Hit(50, false), Is.EqualTo(20));
            Assert.That(hits, Is.EqualTo(new[] { (-1, attacker, 20, false) }));
            Assert.That(health, Is.EqualTo(new[] { (attacker, target) }));
            Assert.That(Hit(50, false, "variable length reason"), Is.EqualTo(20));

            answer = new(Critical: true);
            Assert.That(Hit(50, false), Is.EqualTo(50), "Terraria does not double critical damage to players.");
            Assert.That(hits.Single().Critical, Is.True);
            answer = new(Critical: false);
            Assert.That(Hit(50, true), Is.EqualTo(50));

            answer = new(Damage: int.MaxValue);
            Hit(50, false);
            Assert.That(hits.Single().Damage, Is.EqualTo(short.MaxValue));

            answer = new(Reject: true);
            Assert.That(Hit(50, false), Is.Zero);
            Assert.That(hits, Is.Empty);
            Assert.That(health, Is.EqualTo(new[] { (attacker, target) }));

            fail = true;
            Assert.That(Hit(50, false), Is.EqualTo(50), "A faulting callback leaves the hit unchanged.");
            await scope.DisposeAsync();
            Assert.That(events.PlayerHitPolicy, Is.Null);
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= Observe;
            players.Dispose();
            backup.Players.CopyTo(Game.player, 0);
            backup.Clients.CopyTo(clients, 0);
            backup.Buffers.CopyTo(buffers, 0);
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.rand) = previous;
        }
    }
}
