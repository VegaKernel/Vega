using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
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

    [TestCase(false, 15, 850)]
    [TestCase(false, 16, 1025)]
    [TestCase(false, 20, 0)]
    [TestCase(true, 3, 50)]
    [TestCase(true, 20, 0)]
    [NonParallelizable]
    public void MoonJoinPreservesAdmissionAndSendsLiveWaveProgress(bool snow, int wave, int required)
    {
        const int slot = 230;
        using var players = new TerrariaPlayerBoundary(new EventGameThread { OnThread = true });
        using var rules = new NativeWorldGameplayRules(new(), players, new NoPvpBypass(), new CommandDispatcher([]), null, null);
        var clients = global::Terraria.Netplay.Clients;
        var old = clients[slot];
        var previous = (Game.netMode, Game.dedServ, Game.pumpkinMoon, Game.snowMoon,
            global::Terraria.NPC.waveNumber, global::Terraria.NPC.waveKills);
        List<int> order = [];
        bool denied = true;
        void Admit(object? sender, TerrariaRuntime.Hooks.MessageBuffer.GetDataEventArgs args)
        {
            if (denied) args.Result = TerrariaRuntime.HookResult.Cancel;
        }
        void Before(int id, global::Terraria.Net.Sockets.ISocket socket) => order.Add(id);
        (int slot, int points, float required, float icon, float wave) progress = default;
        void Send(object? sender, global::HookEvents.Terraria.NetMessage.SendDataEventArgs data)
        {
            data.ContinueExecution = false;
            order.Add(data.msgType);
            if (data.msgType == 78) progress = (data.remoteClient, data.number, data.number2, data.number3, data.number4);
        }
        TerrariaRuntime.Hooks.MessageBuffer.GetData += Admit;
        TerrariaRuntime.Hooks.Netplay.ServerPlayerBeforeWorldData += Before;
        global::HookEvents.Terraria.NetMessage.SendData += Send;
        try
        {
            rules.Attach();
            (Game.netMode, Game.dedServ, Game.pumpkinMoon, Game.snowMoon) = (2, true, !snow, snow);
            (global::Terraria.NPC.waveNumber, global::Terraria.NPC.waveKills) = (wave, 17.5f);
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = 1;
            var request = new global::Terraria.MessageBuffer { whoAmI = slot };
            request.readBuffer[0] = global::Terraria.ID.MessageID.RequestWorldData;
            request.GetData(0, 1, out _);
            Assert.That(client.State, Is.EqualTo(1));
            Assert.That(order, Is.Empty);
            denied = false;
            request.GetData(0, 1, out _);
            Assert.That(client.State, Is.EqualTo(2));
            Assert.That(order, Is.EqualTo(new[] { slot, 7, 78 }));
            Assert.That(progress, Is.EqualTo((slot, 17, (float)required, snow ? 1f : 2f, (float)wave)));
            order.Clear();
            request.GetData(0, 1, out _);
            Assert.That(order, Is.EqualTo(new[] { 7, 78 }));
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= Send;
            TerrariaRuntime.Hooks.Netplay.ServerPlayerBeforeWorldData -= Before;
            TerrariaRuntime.Hooks.MessageBuffer.GetData -= Admit;
            clients[slot] = old;
            (Game.netMode, Game.dedServ, Game.pumpkinMoon, Game.snowMoon,
                global::Terraria.NPC.waveNumber, global::Terraria.NPC.waveKills) = previous;
        }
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
            Assert.That((await players.TogglePvpAsync(snapshot!)).IsSuccess, Is.True);
            Assert.That((live.hostile, sent), Is.EqualTo((false, 2)));
            Assert.That((await players.SetTeamAsync(snapshot!, 6)).IsSuccess, Is.False);
            Assert.That((await players.SetTeamAsync(snapshot!, 2)).IsSuccess, Is.True);
            Assert.That(live.team, Is.EqualTo(2));
            Assert.That((await players.SetTeamAsync(snapshot!, 0)).IsSuccess, Is.True);
            Assert.That(live.team, Is.Zero);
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
}
