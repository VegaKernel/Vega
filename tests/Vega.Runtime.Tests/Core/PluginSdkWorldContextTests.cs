using NUnit.Framework;
using Terraria.Net;
using Terraria.Net.Sockets;
using TerraRuntime.Schematics;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Core.Scenes;
using Vega.PluginSdk;
using Vega.Modules.Scenes;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Scenes;
using Game = Terraria.Main;
using Creative = Terraria.GameContent.Creative;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed partial class PluginSdkWorldContextTests
{
    [Test]
    public async Task NpcActorOwnerIsStampedFromActivationNotDefinition()
    {
        var service = new NpcOwnerCapture();
        var native = new VegaPluginRuntimeServices(WorldId.Primary, null, null, null, null, null, null, NpcActors: service);
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new NullLogger()) { NativeWorld = native },
            new("Actual.Shop", Path.GetTempPath()));
        await scope.World.Npcs.CreateActorAsync(new NpcActorDefinition(17, "Test") { OwnerPlugin = "Forged.Shop" }, new(100, 200));
        Assert.That(service.Definition?.OwnerPlugin, Is.EqualTo("Actual.Shop"));
    }

    private sealed class NpcOwnerCapture : IWorldNpcActorService
    {
        public NpcActorDefinition? Definition { get; private set; }
        public ValueTask<NpcActorCreationResult> CreateAsync(WorldId worldId, NpcActorDefinition definition, PlayerPosition position,
            CancellationToken cancellationToken = default)
        {
            Definition = definition;
            return ValueTask.FromResult(new NpcActorCreationResult(NpcOperationStatus.Invalid));
        }
    }

    [Test]
    public async Task BotsBelongToPluginActivationAndRetireOnUnload()
    {
        var service = new FakeBotService();
        var native = new VegaPluginRuntimeServices(WorldId.Primary, null, null, null, null, null, null, Bots: service);
        var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger()) { NativeWorld = native },
            new("Fixture.Bots", Path.GetTempPath()));
        var bot = await scope.World.Bots.CreateAsync("TestBot", new(100, 200));
        Assert.That(bot, Is.Not.Null);
        Assert.That(await bot!.MoveAsync(new(120, 200)), Is.True);
        Assert.That(await bot.DuelAsync(bot), Is.False, "A bot cannot duel itself.");
        var foreignService = new FakeBotService();
        var foreignRuntime = new VegaPluginRuntimeServices(WorldId.Primary, null, null, null, null, null, null, Bots: foreignService);
        await using (var foreign = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger()) { NativeWorld = foreignRuntime },
            new("Fixture.ForeignBots", Path.GetTempPath())))
        {
            var opponent = await foreign.World.Bots.CreateAsync("ForeignBot");
            Assert.That(opponent, Is.Not.Null);
            Assert.That(await bot.DuelAsync(opponent!), Is.False, "A plugin cannot appropriate another activation's bot.");
        }
        var player = new PluginPlayer(new PlayerSnapshot(new(5), "Alice", false, 100, 100, 20, 20, new(100, 100), true, 0)
            { SessionId = PlayerSessionId.New(), WorldId = WorldId.Primary }, scope.Players, scope.Identity);
        Assert.That(await bot.DuelAsync(player), Is.True);
        Assert.That(service.Bot.LastWeapon, Is.EqualTo(BotWeaponPolicy.Melee));
        Assert.That(await bot.DuelAsync(player, BotWeaponPolicy.Bow), Is.True);
        Assert.That(service.Bot.LastDuelPlayer?.SessionId, Is.EqualTo(player.SessionId));
        Assert.That(service.Bot.LastWeapon, Is.EqualTo(BotWeaponPolicy.Bow));
        Assert.That(await bot.GuardAsync(weapon: BotWeaponPolicy.Summon), Is.True);
        Assert.That(service.Bot.LastWeapon, Is.EqualTo(BotWeaponPolicy.Summon));
        Assert.That(await bot.CaptureAsync(), Is.Not.Null);
        Assert.That(await bot.GuardAsync(weapon: BotWeaponPolicy.Bow), Is.True);
        Assert.That(service.Bot.LastMode, Is.EqualTo(WorldBotMode.Guard));
        Assert.That(service.Bot.LastWeapon, Is.EqualTo(BotWeaponPolicy.Bow));
        var mining = new BotMiningArea(10, 20, 5, 6, 7);
        Assert.That(await bot.MineAsync(mining), Is.True);
        Assert.That(service.Bot.LastArea, Is.EqualTo(mining));
        await scope.DisposeAsync();
        Assert.That(service.Bot.IsRetired, Is.True);
        Assert.That(await bot.MoveAsync(new(140, 200)), Is.False);
        Assert.That(await bot.CaptureAsync(), Is.Null);
        Assert.That(await bot.CollectAsync(), Is.False);
        Assert.That(await bot.DuelAsync(bot), Is.False);
        Assert.That(await bot.DuelAsync(player), Is.False);
        Assert.That(await bot.EquipAsync(new(0, 1, 1)), Is.False);
        Assert.That(await scope.World.Bots.CreateAsync("Late", new(100, 200)), Is.Null);
    }

    private sealed class FakeBotService : IWorldBotService
    {
        public FakeBot Bot { get; } = new();
        public WorldId World => WorldId.Primary;
        public ValueTask<IWorldBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default) => ValueTask.FromResult<IWorldBot?>(Bot);
        public ValueTask<IReadOnlyList<WorldBotSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<WorldBotSnapshot>>(Bot.IsRetired ? [] : [new(Bot.Id, World, 1, "TestBot", new(100, 200), false)]);
        public ValueTask<IWorldBot?> FindAsync(Guid id, CancellationToken cancellationToken = default) => ValueTask.FromResult<IWorldBot?>(!Bot.IsRetired && Bot.Id == id ? Bot : null);
    }

    private sealed class FakeBot : IWorldBot
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool IsRetired { get; private set; }
        public void Dispose() => IsRetired = true;
        public ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<WorldBotSnapshot?>(new(Id, WorldId.Primary, 1, "TestBot", new(100, 200), false));
        public ValueTask<bool> MoveAsync(PlayerPosition destination, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> FollowAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public WorldBotMode LastMode { get; private set; }
        public BotWeaponPolicy LastWeapon { get; private set; }
        public BotMiningArea? LastArea { get; private set; }
        public ValueTask<bool> ConfigureAsync(WorldBotMode mode, PlayerSnapshot? target = null, BotMiningArea? area = null,
            BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default)
        {
            if (IsRetired) return ValueTask.FromResult(false);
            LastMode = mode;
            LastWeapon = weapon;
            LastArea = area;
            return ValueTask.FromResult(true);
        }
        public ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<BotInventoryItem>>([]);
        public ValueTask<bool> DuelAsync(Guid opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public PlayerSnapshot? LastDuelPlayer { get; private set; }
        public ValueTask<bool> DuelPlayerAsync(PlayerSnapshot opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default)
        {
            if (IsRetired) return ValueTask.FromResult(false);
            LastDuelPlayer = opponent;
            LastWeapon = weapon;
            return ValueTask.FromResult(true);
        }
        public ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> StopAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
    }

    [Test]
    [NonParallelizable]
    public async Task NpcStageRulesGateAllocationOverrideScalingAndObservePersistentBestiaryCredits()
    {
        var world = new WorldId("stage");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread { OnThread = true };
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger());
        hooks.Attach();
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new NullLogger()) { World = new(Events: events) },
            new("Fixture.Stages", Path.GetTempPath()));
        var oldFile = Game.ActiveWorldFileData;
        int oldMode = Game.netMode;
        int netId = global::Terraria.ID.NPCID.KingSlime;
        var credits = global::Terraria.ID.ContentSamples.NpcBestiaryCreditIdsByNpcNetIds;
        bool mapped = credits.TryGetValue(netId, out var priorCredit);
        string credit = "Fixture.Stages." + Guid.NewGuid().ToString("N");
        var originalTracker = Game.BestiaryTracker;
        var originalDatabase = Game.BestiaryDB;
        try
        {
            Game.netMode = 0;
            Game.BestiaryTracker = new();
            Game.BestiaryDB = new();
            var kills = Game.BestiaryTracker.Kills;
            Game.ActiveWorldFileData = new() { UniqueId = Guid.NewGuid(), CreationTime = new DateTime(2024, 10, 15) };
            credits[netId] = credit;
            var environment = new Vega.Terraria.Worlds.TerrariaWorldEnvironmentService(dispatcher, world);
            Assert.That((await environment.CaptureAsync(world))!.FileCreationTime, Is.EqualTo(Game.ActiveWorldFileData.CreationTime));
            int count = 4;
            scope.WorldEvents.SetNpcScalingPlayerCount(_ => count);
            Assert.That(global::Terraria.NPC.GetActivePlayerCount(), Is.EqualTo(4));
            count = 256;
            Assert.That(global::Terraria.NPC.GetActivePlayerCount(), Is.EqualTo(1));
            NpcSpawnIntent? attempt = null;
            scope.WorldEvents.AllowNpcSpawn(value => { attempt = value; return false; });
            int allocated = global::Terraria.NPC.NewNPC(null!, 100, 230, netId);
            Assert.That(allocated, Is.EqualTo(Game.maxNPCs));
            Assert.That(attempt, Is.EqualTo(new NpcSpawnIntent(world, netId, new(100, 230))));
            var observed = new List<NpcKillCreditedEvent>();
            scope.WorldEvents.OnNpcKillCredited(observed.Add);
            var npc = new global::Terraria.NPC { type = netId, netID = netId, whoAmI = 8 };
            kills.RegisterKill(npc);
            kills.RegisterKill(npc);
            Assert.That(observed.Select(value => (value.IsFirstKill, value.PreviousCount, value.CurrentCount)), Is.EqualTo(new[] { (true, 0, 1), (false, 1, 2) }));
            Assert.That(observed.All(value => value.WorldFileId == Game.ActiveWorldFileData.UniqueId && value.Npc.Slot == 8), Is.True);
            Assert.That(await environment.GetBestiaryKillCountAsync(world, netId), Is.EqualTo(2));
            Assert.That(await environment.GetBestiaryKillCountAsync(new("other"), netId), Is.Null);
            await scope.DisposeAsync();
            count = 4;
            Assert.That(global::Terraria.NPC.GetActivePlayerCount(), Is.EqualTo(1));
        }
        finally
        {
            if (mapped) credits[netId] = priorCredit!;
            else credits.Remove(netId);
            Game.ActiveWorldFileData = oldFile;
            Game.BestiaryTracker = originalTracker;
            Game.BestiaryDB = originalDatabase;
            Game.netMode = oldMode;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NamedDimensionRedirectRequiresTrustedMetadataAndOriginalSocket()
    {
        const int slot = 238;
        var metadata = new TerrariaConnectionMetadataRegistry();
        metadata.ConfigureDimensions(["127.0.0.1"]);
        using var boundary = new TerrariaPlayerBoundary(new EventGameThread(), metadata, WorldId.Primary);
        var previousPlayer = Game.player[slot];
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousMode = (Game.netMode, Game.myPlayer, Game.dedServ);
        var packets = new List<byte[]>();
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "RedirectFixture" };
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket(packets.Add));
            client.State = (int)TerrariaConnectionState.FullyConnected;
            boundary.Attach();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            await using var scope = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new NullLogger())
                {
                    Players = new(Directory: boundary, Operations: boundary), World = new(Id: WorldId.Primary)
                }, new("Dimensions.Test", Path.GetTempPath()));
            Assert.That(scope.Players.TryGet(new(slot), out var player), Is.True);
            Assert.That((await player!.RedirectToDimensionAsync("fun")).IsSuccess, Is.False);
            metadata.ObserveInboundDetailed(67, Convert.FromHexString("0000093132372E302E302E32"), slot,
                TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:12345");
            foreach (var key in new[] { "", " ", "127.0.0.1:7777", "fun\n", "fun/secret", "a\0b", new string('x', 65) })
                Assert.That((await player.RedirectToDimensionAsync(key)).IsSuccess, Is.False);
            client.State = (int)TerrariaConnectionState.SendingWorld;
            Assert.That((await player.RedirectToDimensionAsync("fun")).IsSuccess, Is.False);
            client.State = (int)TerrariaConnectionState.FullyConnected;
            Assert.That((await player.RedirectToDimensionAsync("fun")).IsSuccess, Is.True);
            metadata.ConfigureDimensions([]);
            Assert.That((await player.RedirectToDimensionAsync("fun")).IsSuccess, Is.False);
            metadata.ConfigureDimensions(["127.0.0.1"]);
            clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            clients[slot].Activate(new StrikeFixtureSocket(packets.Add));
            clients[slot].State = (int)TerrariaConnectionState.FullyConnected;
            Assert.That((await player.RedirectToDimensionAsync("fun")).IsSuccess, Is.False);
            Assert.That(packets, Is.EqualTo(new[] { Convert.FromHexString("09004302000366756E") }));
        }
        finally
        {
            Game.player[slot] = previousPlayer;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ) = previousMode;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeStatusTextUsesZeroProgressAndExactSession()
    {
        const int slot = 238;
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), WorldId.Primary);
        var previousPlayer = Game.player[slot];
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousMode = (Game.netMode, Game.myPlayer, Game.dedServ);
        var packets = new List<(string Text, int Progress, float Flags, int Slot)>();
        void Capture(object? _, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before || e.MsgType != global::Terraria.ID.MessageID.StatusTextSize) return;
            packets.Add((e.Text.ToString(), e.Number, e.Number2, e.RemoteClient));
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
        }
        global::TerrariaRuntime.Hooks.NetMessage.SendData += Capture;
        var socket = new StrikeFixtureSocket();
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "StatusFixture" };
            var client = global::Terraria.Netplay.Clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(socket);
            client.State = (int)TerrariaConnectionState.FullyConnected;
            boundary.Attach();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
            Assert.That((await boundary.SetStatusTextAsync(player!, "Rewards ready")).IsSuccess, Is.True);
            Assert.That((await boundary.SetStatusTextAsync(player!, "", false)).IsSuccess, Is.True);
            Assert.That((await boundary.SetStatusTextAsync(player! with { SessionId = PlayerSessionId.New() }, "stale")).IsSuccess, Is.False);
            Assert.That((await boundary.SetStatusTextAsync(player!, new string('a', 8193))).IsSuccess, Is.False);

            client.State = (int)TerrariaConnectionState.SendingWorld;
            Assert.That((await boundary.SetStatusTextAsync(player!, "loading")).IsSuccess, Is.False);
            Assert.That(packets, Is.EqualTo(new[] { ("Rewards ready", 0, 3f, slot), ("", 0, 1f, slot) }));
        }
        finally
        {
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Capture;
            Game.player[slot] = previousPlayer;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ) = previousMode;
            socket.Close();
        }
    }

    [Test]
    [NonParallelizable]
    public async Task CombatTextRechecksVisibilityAndBothSessionsAtDelivery()
    {
        const int viewerSlot = 238, speakerSlot = 239;
        var dispatcher = new EventGameThread();
        var visibility = new SceneVisibilityRuntime();
        using var boundary = new TerrariaPlayerBoundary(dispatcher);
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger())
        {
            Players = new(Directory: boundary, Operations: boundary),
            World = new(Id: WorldId.Primary),
            NativeWorld = new(WorldId.Primary, null, null, null, null, null, null, visibility)
        }, new("ChatAboveHeads", Path.GetTempPath()));
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousPlayers = (Game.player[viewerSlot], Game.player[speakerSlot]);
        var previousMode = (Game.netMode, Game.myPlayer, Game.dedServ);
        var labels = new List<(string Text, int Color, float X, float Y, int Slot)>();
        void Capture(object? _, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before || e.MsgType != global::Terraria.ID.MessageID.CombatTextString) return;
            labels.Add((e.Text.ToString(), e.Number, e.Number2, e.Number3, e.RemoteClient));
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
        }
        PluginPlayer Connect(int slot)
        {
            Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = $"Chat{slot}" };
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            return scope.Players.FindByNameOrSlot($"tsi:{slot}").Single();
        }

        global::TerrariaRuntime.Hooks.NetMessage.SendData += Capture;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            boundary.Attach();
            var viewer = Connect(viewerSlot);
            var speaker = Connect(speakerSlot);
            var color = new Vega.Contracts.Messaging.ChatColor(17, 34, 51);
            Game.player[speakerSlot].position = new(125.5f, 193f);
            viewer.ShowCombatText("Привет", speaker, color);
            Assert.That((await viewer.ShowCombatTextAsync("Hi", speaker, color)).IsSuccess, Is.True);
            foreach (string invalid in new[] { "", "  ", "a\rb", "c\0d", "a\u2028b", new string('a', 257) })
                Assert.That((await viewer.ShowCombatTextAsync(invalid, speaker, color)).IsSuccess, Is.False);
            var foreign = speaker.Snapshot with { WorldId = new("foreign") };
            Assert.That((await boundary.ShowCombatTextAsync(viewer.Snapshot, "foreign", foreign, color, visibility)).IsSuccess, Is.False);
            clients[viewerSlot].State = (int)TerrariaConnectionState.SendingWorld;
            Assert.That((await viewer.ShowCombatTextAsync("loading", speaker, color)).IsSuccess, Is.False);
            clients[viewerSlot].State = (int)TerrariaConnectionState.FullyConnected;

            dispatcher.OnThread = false;
            var pending = viewer.ShowCombatTextAsync("hidden", speaker, color);
            using (var layer = visibility.CreateLayer(WorldId.Primary, "hidden", "fixture", []))
            {
                layer.Assign(new(SceneEntityKind.Player, speakerSlot));
                dispatcher.RunPending();
                Assert.That((await pending).IsSuccess, Is.False);
            }
            pending = viewer.ShowCombatTextAsync("old speaker", speaker, color);
            dispatcher.OnThread = true;
            var replacement = Connect(speakerSlot);
            dispatcher.RunPending();
            Assert.That((await pending).IsSuccess, Is.False);
            pending = viewer.ShowCombatTextAsync("old viewer", replacement, color);
            dispatcher.OnThread = true;
            var nextViewer = Connect(viewerSlot);
            dispatcher.RunPending();
            Assert.That((await pending).IsSuccess, Is.False);
            dispatcher.OnThread = true;
            await scope.DisposeAsync();
            Assert.That((await nextViewer.ShowCombatTextAsync("retired", replacement, color)).IsSuccess, Is.False);
            await using var reloaded = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger())
            { Players = new(Directory: boundary), World = new(Id: WorldId.Primary) }, new("ChatAboveHeads", Path.GetTempPath()));
            var currentViewer = reloaded.Players.FindByNameOrSlot($"tsi:{viewerSlot}").Single();
            Assert.Throws<ArgumentException>(() => currentViewer.ShowCombatText("retired subject", replacement, color));
            Assert.That(labels, Is.EqualTo(new[] { ("Привет", 0x332211, 125.5f, 225f, viewerSlot), ("Hi", 0x332211, 125.5f, 225f, viewerSlot) }));
        }
        finally
        {
            if (dispatcher.HasPending) dispatcher.RunPending();
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Capture;
            (Game.player[viewerSlot], Game.player[speakerSlot]) = previousPlayers;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ) = previousMode;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeAdminGodModeShowsOneMissForOverlappingHitsAndRetiresOnSlotReuse()
    {
        const int slot = 238, npcSlot = 185;
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), WorldId.Primary);
        var previousPlayer = Game.player[slot];
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousNpc = Game.npc[npcSlot];
        var priorMode = (Game.netMode, Game.myPlayer, Game.dedServ);
        Creative.CreativePowerManager.Initialize();
        var power = Creative.CreativePowerManager.Instance.GetPower<Creative.CreativePowers.GodmodePower>();
        var previousPower = power.IsEnabledForPlayer(slot);
        var messages = new List<(string Text, int Color, float X, float Y, int Recipient)>();
        void Capture(object? _, global::HookEvents.Terraria.NetMessage.SendDataEventArgs e)
        {
            if (e.msgType != global::Terraria.ID.MessageID.CombatTextString) return;
            messages.Add((e.text.ToString(), e.number, e.number2, e.number3, e.remoteClient));
            e.ContinueExecution = false;
        }
        global::Terraria.Player Connect()
        {
            var player = new global::Terraria.Player { active = true, whoAmI = slot, name = "GodModeFixture", statLife = 100 };
            Game.player[slot] = player;
            var client = new global::Terraria.RemoteClient { Id = slot };
            global::Terraria.Netplay.Clients[slot] = client;
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            return player;
        }
        global::HookEvents.Terraria.NetMessage.SendData += Capture;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ) = (2, 255, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            boundary.Attach();
            var target = Connect();
            Assert.That(boundary.TryGet(new(slot), out var snapshot), Is.True);
            Assert.That((await boundary.SetGodModeAsync(snapshot!, true)).Result, Is.EqualTo(PlayerOperationResult.Applied()));
            target.creativeGodMode = true;
            var shot = new global::Terraria.Projectile
            {
                type = global::Terraria.ID.ProjectileID.DeathLaser, active = true, hostile = true, damage = 12,
                width = 8, height = 8, owner = 254, position = target.position + new Microsoft.Xna.Framework.Vector2(150, 0)
            };
            shot.Damage();
            Assert.That(messages, Is.Empty);
            shot.position = target.position;
            shot.Damage();
            shot.Damage();
            boundary.GodMode.ObserveBlockedHurt(target);
            var message = messages.Single();
            Assert.That(message.Text, Is.AnyOf("MISS", "NOPE", "NOT TODAY", "NICE TRY"));
            Assert.That((message.Color, message.X, message.Y, message.Recipient), Is.EqualTo((
                unchecked((int)new Microsoft.Xna.Framework.Color(190, 220, 255).PackedValue), target.Center.X, target.Center.Y, -1)));
            Assert.That(target.statLife, Is.EqualTo(100));
            Assert.That(shot.active, Is.True);
            var replacement = Connect();
            replacement.creativeGodMode = true;
            shot.Damage();
            Assert.That(messages, Has.Count.EqualTo(1));
            Assert.That(boundary.TryGet(new(slot), out snapshot), Is.True);
            Assert.That((await boundary.SetGodModeAsync(snapshot!, true)).Result, Is.EqualTo(PlayerOperationResult.Applied()));
            Game.npc[npcSlot] = new global::Terraria.NPC
            {
                active = true, friendly = false, damage = 8, type = global::Terraria.ID.NPCID.Zombie,
                width = 16, height = 16, position = replacement.position, whoAmI = npcSlot
            };
            boundary.GodMode.ObserveNpcContacts();
            boundary.GodMode.ObserveNpcContacts();
            Assert.That(messages, Has.Count.EqualTo(2));
            Assert.That((await boundary.SetGodModeAsync(snapshot!, false)).Enabled, Is.False);
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= Capture;
            boundary.Dispose();
            power.SetEnabledState(slot, previousPower);
            Game.player[slot] = previousPlayer;
            Game.npc[npcSlot] = previousNpc;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ) = priorMode;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeHurtObservesPositiveReturnAndNeverTreatsDeclaredSourceAsVerifiedAttacker()
    {
        const int attackerSlot = 230, victimSlot = 231;
        var world = new WorldId("hurt-provenance");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread { OnThread = true };
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger(), boundary);
        var oldAttacker = global::Terraria.Main.player[attackerSlot];
        var oldVictim = global::Terraria.Main.player[victimSlot];
        var oldAttackerClient = global::Terraria.Netplay.Clients[attackerSlot];
        var oldVictimClient = global::Terraria.Netplay.Clients[victimSlot];
        int oldMode = global::Terraria.Main.netMode, oldPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ;
        await using var scope = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Fixture.Hurt", Path.GetTempPath()));
        var observed = new List<PlayerHurtCompletedEvent>();
        scope.WorldEvents.OnPlayerHurtCompleted(observed.Add);
        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            boundary.Attach(); hooks.Attach();
            Assert.That(hooks.PlayerHurtObservationAvailable, Is.True, "Pinned runtime HookGen must support the native hurt hooks.");

            global::Terraria.Player Open(int slot)
            {
                var native = new global::Terraria.Player { active = true, whoAmI = slot, name = $"Hurt{slot}", statLife = 100, statLifeMax2 = 100 };
                global::Terraria.Main.player[slot] = native;
                var client = new global::Terraria.RemoteClient { Id = slot };
                global::Terraria.Netplay.Clients[slot] = client;
                client.Activate(new StrikeFixtureSocket());
                client.State = (int)TerrariaConnectionState.FullyConnected;
                global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
                return native;
            }

            var attacker = Open(attackerSlot);
            var victim = Open(victimSlot);
            Assert.That(boundary.TryGet(new(attackerSlot), out var attackerSnapshot), Is.True);
            Assert.That(boundary.TryGet(new(victimSlot), out var victimSnapshot), Is.True);
            var declared = global::Terraria.DataStructures.PlayerDeathReason.ByPlayer(attackerSlot);
            int calls = 0;
            global::On.Terraria.Player.orig_Hurt native = (self, _, _, _, _, _, _, _, _) => { calls++; self.statLife -= 7; return 9.5; };
            double result = hooks.HurtCompleted(native, victim, declared, 15, 0, true, false, true, 0, false);
            Assert.That(result, Is.EqualTo(9.5));
            Assert.That(calls, Is.EqualTo(1));
            var unverified = observed.Single();
            Assert.Multiple(() =>
            {
                Assert.That(unverified.WorldId, Is.EqualTo(world));
                Assert.That(unverified.VictimSession, Is.EqualTo(victimSnapshot!.SessionId));
                Assert.That(unverified.SourceKind, Is.EqualTo(PlayerHurtSourceKind.Unverified));
                Assert.That(unverified.DeclaredPlayerSlot, Is.EqualTo(attackerSlot));
                Assert.That(unverified.NativeAttacker, Is.Null);
                Assert.That(unverified.NativeDamage, Is.EqualTo(9.5));
                Assert.That(unverified.LifeAfter - unverified.LifeBefore, Is.EqualTo(-7));
            });

            // Only a genuine native caller scope may attach an exact player session.
            hooks.ObserveMeleePvpCall((_, _, _, _, _) => hooks.HurtCompleted(native, victim, declared, 15, 0, true, false, false, 0, false),
                attacker, new global::Terraria.Item(), default, 15, 0);
            Assert.That(observed[1].SourceKind, Is.EqualTo(PlayerHurtSourceKind.NativeMeleePlayer));
            Assert.That(observed[1].NativeAttacker, Is.EqualTo(attackerSnapshot!.Id));
            Assert.That(observed[1].NativeAttackerSession, Is.EqualTo(attackerSnapshot.SessionId));
            hooks.HurtCompleted(native, victim, declared, 15, 0, true, false, false, 0, false);
            Assert.That(observed[2].SourceKind, Is.EqualTo(PlayerHurtSourceKind.Unverified), "Native caller scope must be restored.");

            Assert.That(hooks.HurtCompleted((_, _, _, _, _, _, _, _, _) => 0, victim, declared, 15, 0, true, false, false, 0, false), Is.Zero);
            Assert.That(observed, Has.Count.EqualTo(3));
            // Replacing the victim slot during native completion invalidates its exact session.
            hooks.HurtCompleted((_, _, _, _, _, _, _, _, _) => { _ = Open(victimSlot); return 8; }, victim, declared, 15, 0, true, false, false, 0, false);
            Assert.That(observed, Has.Count.EqualTo(3));
            await scope.DisposeAsync();
            Assert.That(events.HasSubscribers<PlayerHurtCompletedEvent>(), Is.False);
        }
        finally
        {
            hooks.Dispose(); boundary.Dispose();
            global::Terraria.Main.player[attackerSlot] = oldAttacker;
            global::Terraria.Main.player[victimSlot] = oldVictim;
            global::Terraria.Netplay.Clients[attackerSlot] = oldAttackerClient;
            global::Terraria.Netplay.Clients[victimSlot] = oldVictimClient;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldPlayer; global::Terraria.Main.dedServ = oldDedicated;
        }
    }
    [Test]
    [NonParallelizable]
    public async Task CommittedTileChangesRequireAcceptedExactSessionAndActualNativeCellChanges()
    {
        const int slot = 232;
        var world = new WorldId("tile-commit");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread { OnThread = true };
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger(), boundary);
        var oldPlayer = global::Terraria.Main.player[slot];
        var oldClient = global::Terraria.Netplay.Clients[slot];
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        int oldMode = global::Terraria.Main.netMode, oldMyPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ;
        await using var scope = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Fixture.TileCommit", Path.GetTempPath()));
        var observed = new List<PlayerTileChangesCommittedEvent>();
        scope.WorldEvents.OnPlayerTileChangesCommitted(observed.Add);
        const int side = 132;
        const ushort framedType = global::Terraria.ID.TileID.Chandeliers;
        bool wasFrameImportant = global::Terraria.Main.tileFrameImportant[framedType];
        var grid = NativeTileTestGrid.Create(side, side);
        for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
                grid[x, y].ClearEverything();
        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = global::Terraria.Main.maxTilesY = side;
            boundary.Attach(); hooks.Attach();
            Assert.That(hooks.TileChangesObservationAvailable, Is.True);
            void Open()
            {
                global::Terraria.Main.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "TileEditor" };
                var client = new global::Terraria.RemoteClient { Id = slot };
                global::Terraria.Netplay.Clients[slot] = client;
                client.Activate(new StrikeFixtureSocket());
                client.State = (int)TerrariaConnectionState.FullyConnected;
                global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            }
            Open();
            Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
            var intent = new PlayerTileInteractionEvent(world, new(slot), player!.SessionId!.Value,
                TileInteractionKind.Tile, TileInteractionAccess.Build, new(5, 5), new(5, 5), TileEditOperation.PlaceTile, 1);
            var buffer = new global::Terraria.MessageBuffer { whoAmI = slot };
            void Observe(Action native)
            {
                hooks.ObserveNativeTileInteraction((global::Terraria.MessageBuffer _, int _, int _, out int messageType) =>
                {
                    native(); messageType = 0;
                }, buffer, 0, 0, out _);
            }
            void Accept(PlayerTileInteractionEvent value) => events.Publish(new PlayerTileInteractionAcceptedEvent(value));
            Worlds.ObjectHistoryTests.WithObservedSign(sign =>
            {
                Observe(() => { Accept(intent with { Kind = TileInteractionKind.Sign }); sign.text = "after"; });
                var metadataOnly = observed.Single();
                Assert.That(metadataOnly.Changes, Is.Empty);
                Assert.That(metadataOnly.ObjectChanges.Single().Bounds, Is.EqualTo(new SceneBounds(4,4,2,2)));
                Assert.That(metadataOnly.ObjectCaptureComplete, Is.True);
            });
            observed.Clear();
            Observe(() => { grid[5, 5].type = 2; }); // No accepted intent.
            Observe(() => Accept(intent)); // Native processing did not modify anything.
            Assert.That(observed, Is.Empty);
            Observe(() =>
            {
                Accept(intent);
                grid[5, 5].type = 3;
                grid[6, 5].type = 4;
            });
            var committed = observed.Single();
            Assert.That(committed.Intent, Is.EqualTo(intent));
            Assert.That(committed.ObservedBounds, Is.EqualTo(new SceneBounds(3, 3, 5, 5)));
            Assert.That(committed.Changes.Select(c => c.Position), Is.EqualTo(new WorldTilePosition[] { new(5, 5), new(6, 5) }));
            Assert.That(committed.Changes[0].Before.TileType, Is.EqualTo(2));
            Assert.That(committed.Changes[0].After.TileType, Is.EqualTo(3));
            // A reversed selection at the History default cap must still observe its entire
            // inclusive rectangle. The decorative padding would exceed the observation budget.
            var wire = intent with { Kind = TileInteractionKind.Wiring, Start = new(129, 129), End = new(2, 2) };
            Observe(() => { Accept(wire); grid[129, 129].wire(true); grid[2, 2].wire2(true); });
            Assert.That(observed[1].ObservedBounds, Is.EqualTo(new SceneBounds(2, 2, 128, 128)));
            Assert.That(observed[1].Changes.Select(c => c.Position), Is.EqualTo(new WorldTilePosition[] { new(2, 2), new(129, 129) }));
            Observe(() => { Accept(wire with { End = new(1, 2) }); grid[2, 2].wire3(true); });
            Observe(() => { Accept(wire with { Start = new(-1, 2) }); grid[2, 2].wire4(true); });
            global::Terraria.Main.tileFrameImportant[framedType] = true;
            grid[0, 3].type = framedType;
            grid[0, 3].active(true);
            var edge = intent with { Start = new(0, 3), End = new(0, 3), Operation = TileEditOperation.BreakTile };
            Observe(() => { Accept(edge); grid[0, 3].active(false); grid[0, 0].wire(true); });
            Assert.That(observed[2].ObservedBounds, Is.EqualTo(new SceneBounds(0, 0, 5, 8)));
            Assert.That(observed[2].Changes.Any(cell => cell.Position == new WorldTilePosition(0, 0)), Is.True);
            Observe(() => { Accept(intent with { End = new(99, 99) }); grid[5, 5].type = 5; });
            Observe(() => { Accept(intent); Open(); grid[5, 5].type = 6; });
            Assert.That(observed, Has.Count.EqualTo(3), "Oversized, out-of-world or stale-session interactions must not emit an attributed commit.");
            Assert.That(committed.Changes[0].Before.TileType, Is.EqualTo(2));
            Assert.That(committed.Changes[0].After.TileType, Is.EqualTo(3), "Retained plugin snapshots must not alias a reused observation buffer.");

            // Exercise exceptional and reentrant native calls with two different
            // observation regions. Each call owns its before image until completion.
            Assert.That(boundary.TryGet(new(slot), out var current), Is.True);
            intent = intent with { SessionId = current!.SessionId!.Value };
            Assert.Throws<InvalidOperationException>(() => Observe(() =>
            {
                Accept(intent);
                throw new InvalidOperationException("fixture native failure");
            }));
            Assert.That(observed, Has.Count.EqualTo(3));
            var nested = intent with { Start = new(15, 15), End = new(15, 15) };
            Observe(() =>
            {
                Accept(intent);
                Observe(() => { Accept(nested); grid[15, 15].type = 9; });
                grid[5, 5].type = 8;
            });
            Assert.That(observed, Has.Count.EqualTo(5));
            Assert.That(observed[3].Changes.Single().Position, Is.EqualTo(new WorldTilePosition(15, 15)));
            Assert.That(observed[3].Changes.Single().After.TileType, Is.EqualTo(9));
            Assert.That(observed[4].Changes.Single().Position, Is.EqualTo(new WorldTilePosition(5, 5)));
            Assert.That(observed[4].Changes.Single().Before.TileType, Is.EqualTo(6));
            Assert.That(observed[4].Changes.Single().After.TileType, Is.EqualTo(8));
        }
        finally
        {
            hooks.Dispose(); boundary.Dispose();
            global::Terraria.Main.player[slot] = oldPlayer; global::Terraria.Netplay.Clients[slot] = oldClient;
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.tileFrameImportant[framedType] = wasFrameImportant;
            global::Terraria.Main.maxTilesX = oldWidth; global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldMyPlayer; global::Terraria.Main.dedServ = oldDedicated;
        }
    }
    [Test]
    [NonParallelizable]
    public async Task FallingSandPublishesNativeLandingWhileSessionAtSpawnIsStillCurrent()
    {
        const int slot = 233, projectileSlot = 37, side = 64, x = 31, y = 32;
        var world = new WorldId("falling-sand");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread { OnThread = true };
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger(), boundary);
        var oldClient = global::Terraria.Netplay.Clients[slot];
        var oldProjectile = global::Terraria.Main.projectile[projectileSlot];
        var oldPlayers = global::Terraria.Main.player;
        var oldGrid = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        int oldMode = global::Terraria.Main.netMode, oldMyPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ, oldSolid = global::Terraria.Main.tileSolid[1];
        var grid = NativeTileTestGrid.Create(side, side);
        for (int tx = 0; tx < side; tx++)
            for (int ty = 0; ty < side; ty++) grid[tx, ty].ClearEverything();
        await using var scope = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Fixture.FallingSand", Path.GetTempPath()));
        var observed = new List<FallingBlockLandedEvent>();
        scope.WorldEvents.OnFallingBlockLanded(observed.Add);
        var relayed = new List<WorldTilePosition>();
        void CaptureTileBroadcast(object? sender, global::HookEvents.Terraria.NetMessage.SendDataEventArgs args)
        {
            if (args.msgType != global::Terraria.ID.MessageID.TileManipulation) return;
            if (args.number == 1) relayed.Add(new((int)args.number2, (int)args.number3));
            args.ContinueExecution = false;
        }
        global::HookEvents.Terraria.NetMessage.SendData += CaptureTileBroadcast;
        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = global::Terraria.Main.maxTilesY = side;
            global::Terraria.Main.tileSolid[1] = true;
            // Native SlopeTile inspects every player's collision box when flattening a half brick.
            global::Terraria.Main.player = new global::Terraria.Player[oldPlayers.Length];
            Array.Fill(global::Terraria.Main.player, new global::Terraria.Player { active = false });
            grid[x, y + 1].active(true); grid[x, y + 1].type = 1;
            boundary.Attach(); hooks.Attach();
            Assert.That(hooks.FallingBlockObservationAvailable, Is.True);
            void Open()
            {
                global::Terraria.Main.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "SandEditor" };
                var client = new global::Terraria.RemoteClient { Id = slot };
                global::Terraria.Netplay.Clients[slot] = client;
                client.Activate(new StrikeFixtureSocket());
                client.State = (int)TerrariaConnectionState.FullyConnected;
                global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            }
            Open();
            Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
            var intent = new PlayerTileInteractionEvent(world, new(slot), player!.SessionId!.Value,
                TileInteractionKind.Tile, TileInteractionAccess.Build, new(x, y), new(x, y));
            var shot = global::Terraria.Main.projectile[projectileSlot] = new global::Terraria.Projectile
            {
                whoAmI = projectileSlot, aiStyle = 10, type = 42, active = true, owner = 255,
                width = 10, height = 10, position = new(x * 16f - 1, y * 16f),
                key = new global::Terraria.DataStructures.ProjectileKey(255, projectileSlot, 1)
            };
            hooks.ObserveNativeTileInteraction((global::Terraria.MessageBuffer _, int _, int _, out int type) =>
            {
                events.Publish(new PlayerTileInteractionAcceptedEvent(intent));
                hooks.ObserveProjectileAllocation(_ => shot, default);
                type = 17;
            }, new global::Terraria.MessageBuffer { whoAmI = slot }, 0, 0, out _);

            shot.Kill_ExplodeTiles();
            var landing = observed.Single();
            Assert.That(landing.SourceInteraction, Is.EqualTo(intent));
            Assert.That(landing.WorldFileId, Is.EqualTo(global::Terraria.Main.ActiveWorldFileData?.UniqueId));
            Assert.That(landing.Landing.Position, Is.EqualTo(new WorldTilePosition(x, y)));
            Assert.That(relayed.Single(), Is.EqualTo(landing.Landing.Position));
            Assert.That(landing.Landing.Before.Flags.HasFlag(SceneTileFlags.Active), Is.False);
            Assert.That(landing.Landing.After.TileType, Is.EqualTo(global::Terraria.ID.TileID.Sand));
            Assert.That(landing.Projectile.Owner, Is.EqualTo(255));
            shot.noDropItem = true; shot.Kill_ExplodeTiles(); shot.noDropItem = false;
            Assert.That(observed, Has.Count.EqualTo(1));

            grid[x, y].ClearTile();
            Open();
            shot.Kill_ExplodeTiles();
            Assert.That(observed, Has.Count.EqualTo(2));
            Assert.That(observed[1].SourceInteraction, Is.Null, "A replacement player must never inherit an old landing.");

            hooks.ObserveProjectileAllocation(_ => shot, default);
            grid[x, y].type = 1; grid[x, y].halfBrick(true);
            shot.velocity.Y = 2;
            shot.Kill_ExplodeTiles();
            var raised = observed[2];
            Assert.That(raised.Landing.Position, Is.EqualTo(new WorldTilePosition(x, y - 1)));
            Assert.That(raised.Landing.Position, Is.EqualTo(relayed.Last()));
            Assert.That(raised.Support?.Position, Is.EqualTo(new WorldTilePosition(x, y)));
            Assert.That(raised.Support?.After.Flags.HasFlag(SceneTileFlags.HalfBlock), Is.False);
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= CaptureTileBroadcast;
            hooks.Dispose(); boundary.Dispose();
            global::Terraria.Main.player = oldPlayers; global::Terraria.Netplay.Clients[slot] = oldClient;
            global::Terraria.Main.projectile[projectileSlot] = oldProjectile; NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth; global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldMyPlayer; global::Terraria.Main.dedServ = oldDedicated;
            global::Terraria.Main.tileSolid[1] = oldSolid;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task HardmodeObservationPublishesOnlyActualTransitionsAfterBaseline()
    {
        var world = new WorldId("hardmode-events");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread { OnThread = true };
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger());
        bool original = global::Terraria.Main.hardMode;
        hooks.Attach();
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new NullLogger()) { World = new(Events: events) },
            new("Fixture.Progression", Path.GetTempPath()));
        var observed = new List<WorldHardmodeChangedEvent>();
        scope.WorldEvents.OnHardmodeChanged(observed.Add);
        try
        {
            global::Terraria.Main.hardMode = false;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);
            Assert.That(observed, Is.Empty);
            global::Terraria.Main.hardMode = true;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);
            Assert.That(observed.Single().Hardmode, Is.True);
            Assert.That(observed.Single().PreviousHardmode, Is.False);
            Assert.That(observed.Single().WorldId, Is.EqualTo(world));
        }
        finally { global::Terraria.Main.hardMode = original; }
    }
    [Test]
    [NonParallelizable]
    public async Task RegionFacadeExposesOnlyDetachedSnapshotsFromHostedWorld()
    {
        WorldId world = new("regions");
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alice" };
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "builders" };
        var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { ["build"] = false };
        var legitimate = new RegionSnapshot(1, "home", 0, 0, 10, 10, "Alice")
        { WorldId = world, Members = members, Groups = groups, Flags = flags };
        var foreign = legitimate with { Id = 2, Name = "foreign", WorldId = new("other"), Priority = 10, Width = 20 };
        var service = new RegionReadFixture([legitimate, foreign]);
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, null, null, Regions: service);
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Regions", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;
        var regions = plugin.World.Regions;
        Assert.That(regions.IsAvailable, Is.True);
        var snapshot = regions.Snapshot();
        var top = regions.FindTop(1, 1)!;
        var byName = regions.FindByName(" HOME ")!;
        var byId = regions.FindById(legitimate.Id)!;
        Assert.That(byName.Id, Is.EqualTo(legitimate.Id));
        Assert.That(byId.Name, Is.EqualTo(legitimate.Name));
        Assert.That(regions.FindById(foreign.Id), Is.Null);
        Assert.That(regions.FindByName(foreign.Name), Is.Null);
        Assert.That(regions.FindByName("hom"), Is.Null);
        var containing = regions.FindContaining(1, 1);
        Assert.That(containing.Single().Id, Is.EqualTo(legitimate.Id));
        Assert.That(regions.FindContaining(10, 1), Is.Empty);
        Assert.That(service.LastWorld, Is.EqualTo(world));
        Assert.That(snapshot.Select(region => region.Id), Is.EqualTo(new[] { legitimate.Id }));
        members.Clear(); groups.Clear(); flags["build"] = true;
        Assert.That(snapshot[0].Members.Contains("alice"), Is.True);
        Assert.That(snapshot[0].Groups.Contains("BUILDERS"), Is.True);
        Assert.That(top.Flags["BUILD"], Is.False);
        Assert.That(byName.Groups.Contains("BUILDERS"), Is.True);
        Assert.That(byId.Members.Contains("alice"), Is.True);
        Assert.That(containing[0].Members.Contains("alice"), Is.True);
        Assert.That(containing[0].Flags["build"], Is.False);
        Assert.That(top.Id, Is.EqualTo(legitimate.Id));
        Assert.That(regions.FindTop(10, 1), Is.Null);
    }

    [Test]
    public async Task RegionPointLookupOrdersOnlyMatchingRegionsByProtectionPrecedence()
    {
        var large = new RegionSnapshot(1, "large", 0, 0, 100, 100, null);
        var first = large with { Id = 2, Width = 10 };
        var second = first with { Id = 3 };
        var priority = large with { Id = 4, Priority = 1 };
        var outside = priority with { Id = 5, X = 10 };
        var service = new RegionReadFixture([large, outside, second, priority, first]);
        var nativeWorld = new VegaPluginRuntimeServices(WorldId.Primary, null, null, null, null, null, null, Regions: service);
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Regions", Path.GetTempPath()));
        IVegaPluginContext plugin = scope;

        var matches = plugin.World.Regions.FindContaining(1, 1);
        Assert.That(matches.Select(region => region.Id), Is.EqualTo(new[] { 4, 2, 3, 1 }));
    }

    [Test]
    public async Task MissingRegionSnapshotDeniesPoliciesWithoutSqlOrPluginQuarantine()
    {
        var home = new RegionSnapshot(1, "home", 0, 0, 10, 10, null);
        var service = new RegionReadFixture([home]) { Ready = false };
        var events = new WorldGameplayEventHub();
        var native = VegaPluginRuntimeServices.Empty with { WorldId = WorldId.Primary, Regions = service };
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = native, World = new(Events: events) },
            new("Plugin.Regions", Path.GetTempPath()));
        var regions = scope.World.Regions;
        Assert.Throws<RegionSnapshotUnavailableException>(() => regions.Snapshot());
        Assert.Throws<RegionSnapshotUnavailableException>(() => regions.FindById(home.Id));
        Assert.Throws<RegionSnapshotUnavailableException>(() => regions.FindContaining(1, 1));
        Assert.That((await regions.UpdateAsync(home, new(Width: 11))).Code, Is.EqualTo("region.mutation-unavailable"));
        scope.WorldEvents.AllowProjectileSync(_ => regions.FindTop(15, 1) is null);
        bool edited = false;
        scope.WorldEvents.OnTileInteractionRequested(_ => edited = regions.FindTop(15, 1) is null);
        for (int i = 0; i < 6; i++)
        {
            Assert.That(events.Allows(default(ProjectileSyncRequest)), Is.False);
            events.Publish(default(PlayerTileInteractionEvent));
        }
        Assert.That(edited, Is.False);
        Assert.That(scope.Faults.Count, Is.Zero);
        service.Ready = true;
        Assert.That(events.Allows(default(ProjectileSyncRequest)), Is.True);
        events.Publish(default(PlayerTileInteractionEvent));
        Assert.That(edited, Is.True);
    }

    private sealed class RegionReadFixture(IReadOnlyList<RegionSnapshot> snapshots) : IRegionService
    {
        public WorldId? LastWorld { get; private set; }
        public bool Ready { get; set; } = true;
        public IReadOnlyList<RegionSnapshot> SnapshotRegions() => throw new NotSupportedException();
        public RegionSnapshot? FindTopRegion(int x, int y) => throw new NotSupportedException();
        public IReadOnlyList<RegionSnapshot> SnapshotRegions(WorldId worldId) => throw new NotSupportedException();
        public RegionSnapshot? FindTopRegion(WorldId worldId, int x, int y) => throw new NotSupportedException();
        public bool TrySnapshotRegions(WorldId worldId, out IReadOnlyList<RegionSnapshot> snapshot)
        {
            LastWorld = worldId;
            snapshot = snapshots;
            return Ready;
        }
        public ValueTask<RegionMutationResult> CreateAsync(WorldId worldId, string name, int x, int y, int width, int height, int priority, string? owner, string actor, CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> DeleteAsync(WorldId worldId, string name, long revision, string actor, CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> UpdateAsync(WorldId worldId, string name, RegionUpdate update, long revision, string actor, CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask<RegionMutationResult> SetAccessAsync(WorldId worldId, string name, RegionAccessKind kind, string subject, bool enabled, long revision, string actor, CancellationToken token = default) => throw new NotSupportedException();
    }

    [Test]
    [NonParallelizable]
    public async Task CustomNpcActorOwnsNativeGenerationMotionShopAndPluginLifetime()
    {
        var world = new WorldId("actors");
        var oldNpc = global::Terraria.Main.npc[0];
        var oldRight = global::Terraria.Main.rightWorld;
        var oldBottom = global::Terraria.Main.bottomWorld;
        var oldMode = global::Terraria.Main.netMode;
        var dispatcher = new EventGameThread();
        bool substitute = false;
        using var actors = new Vega.Terraria.Worlds.TerrariaNpcActorService(dispatcher, world, null, new WorldGameplayEventHub(), new NullLogger())
        {
            SpawnNative = (x, y, type) =>
            {
                global::Terraria.Main.npc[0] = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 0, active = true, type = substitute ? 22 : type, townNPC = true, life = 100, width = 18, height = 40 }, (byte)(1));
                return 0;
            }
        };
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, null, null, NpcActors: actors);
        var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Actor", Path.GetTempPath()));
        try
        {
            global::Terraria.Main.rightWorld = global::Terraria.Main.bottomWorld = 10000;
            global::Terraria.Main.netMode = 0;
            global::Terraria.Main.npc[0] = new global::Terraria.NPC();
            var shop = new NpcShopCatalog([new("torch", 8, 5, 100, CoinPrice: 100)]);
            var api = ((IVegaPluginContext)scope).World.Npcs;
            substitute = true;
            Assert.That((await api.CreateActorAsync(new NpcActorDefinition(17, "Rejected"), new(100, 200))).Status, Is.EqualTo(NpcOperationStatus.Failed));
            Assert.That(global::Terraria.Main.npc[0].active, Is.False);
            substitute = false;
            var created = await api.CreateActorAsync(new NpcActorDefinition(17, "Trader", Shop: shop), new(100, 200));
            Assert.That(created.Status, Is.EqualTo(NpcOperationStatus.Applied));
            var actor = created.Actor!;
            var native = global::Terraria.Main.npc[0];
            Assert.That(native.GivenName, Is.EqualTo("Trader"));
            Assert.That(native.friendly && native.immortal && native.dontTakeDamage, Is.True);
            native.velocity = new(5, 2);
            Assert.That(global::HookEvents.Terraria.NPC.InvokeAI(native, () => { }).ContinueExecution, Is.False);
            Assert.That(native.velocity.X, Is.Zero);
            Assert.That(native.velocity.Y, Is.EqualTo(2));
            Assert.That(await actor.MoveToAsync(new(500, 200)), Is.True);
            Assert.That(global::HookEvents.Terraria.NPC.InvokeAI(native, () => { }).ContinueExecution, Is.False);
            Assert.That(native.velocity.X, Is.GreaterThan(0));
            Assert.That(await actor.RenameAsync("New Trader"), Is.True);
            Assert.That(await actor.TeleportAsync(new(150, 200)), Is.True);
            Assert.That(await actor.SetShopAsync(new NpcShopCatalog([new("stone", 2, 1, 50)])), Is.True);
            var snapshot = await actor.CaptureAsync();
            Assert.That(snapshot!.Name, Is.EqualTo("New Trader"));
            Assert.That(snapshot.ShopRevision, Is.EqualTo(2));
            Assert.That(snapshot.Npc.Position, Is.EqualTo(new PlayerPosition(150, 200)));

            // Even byte-generation and type reuse must not let the old lease mutate the new actor.
            var replacement = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 0, active = true, type = 17}, (byte)(1));
            global::Terraria.Main.npc[0] = replacement;
            Assert.That(await actor.RenameAsync("wrong"), Is.False);
            actor.Dispose();
            Assert.That(replacement.active, Is.True);
            replacement.active = false;
            var next = await api.CreateActorAsync(new NpcActorDefinition(17, "Another"), new(200, 200));
            Assert.That(next.Actor, Is.Not.Null);
            await scope.DisposeAsync();
            Assert.That(global::Terraria.Main.npc[0].active, Is.False);
        }
        finally
        {
            await scope.DisposeAsync();
            global::Terraria.Main.npc[0] = oldNpc;
            global::Terraria.Main.rightWorld = oldRight;
            global::Terraria.Main.bottomWorld = oldBottom;
            global::Terraria.Main.netMode = oldMode;
        }
    }
    [Test]
    [NonParallelizable]
    public async Task NativeStrikeCompletionReportsReturnedDamageAndPostStrikeSnapshotWithoutChangingVanilla()
    {
        var world = new WorldId("strike-events");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread();
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger());
        hooks.Attach();
        await using var faulty = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultyStrike", Path.GetTempPath()) { FaultThreshold = 1 });
        await using var healthy = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.HealthyStrike", Path.GetTempPath()));
        int oldMode = global::Terraria.Main.netMode, oldPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ;
        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            var npc = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 7, type = 1, active = true, life = 100, lifeMax = 100,
                defense = 0, realLife = -1, takenDamageMultiplier = 1, knockBackResist = 0, position = new(100, 200) }, (byte)(4));
            Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1), Is.EqualTo(10));
            Assert.That(npc.life, Is.EqualTo(90));
            faulty.WorldEvents.OnNpcStrikeCompleted(_ => throw new InvalidOperationException("fixture"));
            var observed = new List<NpcStrikeCompletedEvent>();
            healthy.WorldEvents.OnNpcStrikeCompleted(observed.Add);
            int dealt = npc.StrikeNPC(10, 0, 0, true, true, 1);
            Assert.That(dealt, Is.EqualTo(20));
            Assert.That(npc.life, Is.EqualTo(70));
            Assert.That(observed.Single(), Is.EqualTo(new NpcStrikeCompletedEvent(
                new NpcEventSnapshot(world, 7, 4, 1, new(100, 200), 70, false, false), 10, dealt, true)));
            Assert.That(faulty.Faults.Quarantined, Is.True);
            npc.position = new(300, 400);
            npc.active = false;
            Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1), Is.Zero);
            Assert.That(observed, Has.Count.EqualTo(1));
            Assert.That(observed[0].Npc.Position, Is.EqualTo(new PlayerPosition(100, 200)));
            await healthy.DisposeAsync();
            await faulty.DisposeAsync();
            Assert.That(events.HasSubscribers<NpcStrikeCompletedEvent>(), Is.False);
            npc.active = true;
            Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1), Is.EqualTo(10));
            Assert.That(observed, Has.Count.EqualTo(1));
        }
        finally { global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldPlayer; global::Terraria.Main.dedServ = oldDedicated; }
    }

    [Test]
    [NonParallelizable]
    public async Task SourceAwareNativeStrikeObservesExactSessionsWithoutInferringProjectileOwnership()
    {
        const int slot = 5;
        var world = new WorldId("strike-source-events");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger(), boundary);
        var oldNativePlayer = global::Terraria.Main.player[slot];
        var oldClient = global::Terraria.Netplay.Clients[slot];
        int oldMode = global::Terraria.Main.netMode, oldPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ;
        await using var faulty = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultySource", Path.GetTempPath()) { FaultThreshold = 1 });
        await using var healthy = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.HealthySource", Path.GetTempPath()));
        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            boundary.Attach();
            hooks.Attach();
            global::Terraria.Player Open()
            {
                var player = new global::Terraria.Player { active = true, whoAmI = slot, name = "Fighter" };
                global::Terraria.Main.player[slot] = player;
                var client = new global::Terraria.RemoteClient { Id = slot };
                global::Terraria.Netplay.Clients[slot] = client;
                client.Activate(new StrikeFixtureSocket());
                client.State = 10;
                return player;
            }

            var original = Open();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new PlayerId(slot), out var first), Is.True);
            Assert.That(first!.SessionId, Is.Not.Null);

            var npc = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 7, type = 1, active = true, life = 200, lifeMax = 200,
                defense = 0, realLife = -1, takenDamageMultiplier = 1, knockBackResist = 0 }, (byte)(4));
            var observed = new List<NpcStrikeCompletedWithSourceEvent>();
            var legacy = new List<NpcStrikeCompletedEvent>();
            faulty.WorldEvents.OnNpcStrikeCompletedWithSource(_ => throw new InvalidOperationException("fixture"));
            healthy.WorldEvents.OnNpcStrikeCompletedWithSource(observed.Add);
            healthy.WorldEvents.OnNpcStrikeCompleted(legacy.Add);
            NpcStrikeCompletedWithSourceEvent Strike(global::Terraria.Entity? source)
            {
                Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1, source), Is.EqualTo(10));
                Assert.That(legacy.Count, Is.EqualTo(observed.Count));
                Assert.That(legacy[^1], Is.EqualTo(observed[^1].Strike));
                return observed[^1];
            }

            var firstStrike = Strike(original);
            Assert.That(firstStrike.Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Player, first.Id, first.SessionId)));
            Assert.That(firstStrike.Strike.Npc.Life, Is.EqualTo(190));
            Assert.That(faulty.Faults.Quarantined, Is.True);

            var projectile = new global::Terraria.Projectile { whoAmI = 3, key = (global::Terraria.DataStructures.ProjectileKey)123,
                type = 7, owner = slot, position = new(10, 20) };
            var projectileStrike = Strike(projectile);
            projectile.position = new(30, 40);
            Assert.That(projectileStrike.Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Projectile,
                Projectile: new ProjectileEventSnapshot(world, 3, 123, 7, slot, new(10, 20)))));
            Assert.That(Strike(null).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Unknown)));
            Assert.That(Strike(new global::Terraria.NPC()).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Other)));

            // A same-slot entity reference is not enough to establish a connection identity.
            var unrelated = new global::Terraria.Player { whoAmI = slot, active = true };
            Assert.That(Strike(unrelated).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Player)));
            var replacement = Open();
            Assert.That(Strike(replacement).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Player)),
                "Socket replacement invalidates the old snapshot immediately.");
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new PlayerId(slot), out var current), Is.True);
            Assert.That(current!.SessionId, Is.Not.Null.And.Not.EqualTo(first.SessionId));
            Assert.That(Strike(original).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Player)));
            Assert.That(Strike(replacement).Source, Is.EqualTo(new NpcStrikeSourceSnapshot(NpcStrikeSourceKind.Player, current.Id, current.SessionId)));
            Assert.That(firstStrike.Source.SessionId, Is.EqualTo(first.SessionId), "Previously observed metadata is detached.");

            int count = observed.Count;
            npc.active = false;
            Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1, replacement), Is.Zero);
            dispatcher.OnThread = false;
            global::TerrariaRuntime.Hooks.NPC.NotifyStrikeCompletedWithSource(10, npc, 10, false, replacement);
            dispatcher.OnThread = true;
            Assert.That(observed, Has.Count.EqualTo(count));
            hooks.Dispose();
            global::TerrariaRuntime.Hooks.NPC.NotifyStrikeCompletedWithSource(10, npc, 10, false, replacement);
            Assert.That(observed, Has.Count.EqualTo(count), "Retired native notification adapter must not invoke the SDK.");
            hooks.Attach();
            await healthy.DisposeAsync(); await faulty.DisposeAsync();
            Assert.That(events.HasSubscribers<NpcStrikeCompletedWithSourceEvent>(), Is.False);
            Assert.That(events.HasSubscribers<NpcStrikeCompletedEvent>(), Is.False);
            npc.active = true;
            Assert.That(npc.StrikeNPC(10, 0, 0, false, true, 1, replacement), Is.EqualTo(10));
            Assert.That(observed, Has.Count.EqualTo(count));
        }
        finally
        {
            hooks.Dispose(); boundary.Dispose();
            global::Terraria.Main.player[slot] = oldNativePlayer;
            global::Terraria.Netplay.Clients[slot] = oldClient;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldPlayer; global::Terraria.Main.dedServ = oldDedicated;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task RefreshTileTargetsClickedCoordinatesAndRejectsSessionReplacementAfterDispatch()
    {
        const int slot = 220, bystander = 221, side = 30, x = 18, y = 12;
        var world = new WorldId("inspection");
        var dispatcher = new EventGameThread { OnThread = true };
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger())
            {
                Players = new(Directory: boundary, Operations: boundary),
                World = new(Id: world)
            },
            new("Fixture.Inspection", Path.GetTempPath()));
        var oldPlayer = global::Terraria.Main.player[slot];
        var oldClient = global::Terraria.Netplay.Clients[slot];
        var oldBystander = global::Terraria.Netplay.Clients[bystander];
        var oldBuffer = global::Terraria.NetMessage.buffer[slot];
        var oldGrid = global::Terraria.Main.tile;
        var oldConnection = global::Terraria.Netplay.Connection;
        var oldDiagnostics = NativeTestAccess.Diagnostics;
        int oldMode = global::Terraria.Main.netMode, oldMyPlayer = global::Terraria.Main.myPlayer;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        bool oldDedicated = global::Terraria.Main.dedServ;
        try
        {
            var grid = NativeTileTestGrid.Create(side, side);
            for (int tx = 0; tx < side; tx++)
                for (int ty = 0; ty < side; ty++) grid[tx, ty].ClearEverything();
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = global::Terraria.Main.maxTilesY = side;
            global::Terraria.Main.netMode = 2;
            global::Terraria.Main.myPlayer = 255;
            global::Terraria.Main.dedServ = true;
            NativeTestAccess.Diagnostics = new global::Terraria.UI.EmptyDiagnosticsUI();
            global::Terraria.NetMessage.buffer[slot] = new global::Terraria.MessageBuffer { whoAmI = slot };
            global::Terraria.Main.player[slot] = new global::Terraria.Player { whoAmI = slot, name = "Reader", active = true };
            static void Connect(int index, StrikeFixtureSocket socket)
            {
                var client = global::Terraria.Netplay.Clients[index] = new global::Terraria.RemoteClient { Id = index };
                client.Activate(socket);
                client.State = (int)TerrariaConnectionState.FullyConnected;
            }
            var packets = new List<byte[]>();
            int otherSends = 0;
            Connect(slot, new StrikeFixtureSocket(packets.Add));
            Connect(bystander, new StrikeFixtureSocket(_ => otherSends++));
            boundary.Attach();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new(slot), out var player), Is.True);
            var actions = scope.Players.Actions;
            Assert.That(actions.TileRefreshAvailable, Is.True);
            grid[x, y].wire(true);
            Assert.That((await actions.RefreshTileAsync(player!, x, y)).IsSuccess, Is.True);
            Assert.That((await actions.RefreshTileAsync(player!, x, side)).Status, Is.EqualTo(PlayerOperationStatus.Failed));
            Assert.That((await actions.RefreshTileAsync(player!, 0, y)).Status, Is.EqualTo(PlayerOperationStatus.Failed));
            var scenes = new SceneRuntime();
            using var overlay = scenes.CreateScene(world, "virtual", "fixture");
            overlay.AddOverlay(new SceneOverlayDefinition(default, "tile", new(x, y, 1, 1), 1, SceneObserverScope.Global,
                SceneTileArea.Fill(1, 1, SceneTile.Air)));
            using var renderer = new TerrariaSceneRenderSink(dispatcher, boundary, new NullLogger(), world);
            renderer.Attach(scenes, boundary);
            using var sceneHooks = new NativeSceneNetworkHooks(scenes, renderer, boundary, world, dispatcher, new NullLogger());
            sceneHooks.Attach();
            Assert.That((await actions.RefreshTileAsync(player!, x, y)).IsSuccess, Is.True);
            Assert.That(dispatcher.RenderStep is not null, Is.True, "A targeted native refresh on an overlay must enter scene composition.");
            dispatcher.OnThread = false;
            var queued = actions.RefreshTileAsync(player!, x, y).AsTask();
            Assert.That(queued.IsCompleted, Is.False);
            Connect(slot, new StrikeFixtureSocket(_ => otherSends++));
            dispatcher.RunPending();
            Assert.That((await queued).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
            dispatcher.OnThread = true;
            // One tick may yield after rendering its batch, before finalizing the request.
            bool done = dispatcher.RenderStep!();
            Assert.That(done || dispatcher.RenderStep(), Is.True);
            Assert.That(otherSends, Is.Zero);
            byte[] packet = packets.Single();
            Assert.That(packet[2], Is.EqualTo(20));
            global::Terraria.Main.netMode = 1;
            global::Terraria.Main.myPlayer = slot;
            global::Terraria.Netplay.Connection = new global::Terraria.RemoteServer();
            grid[x, y].wire(false);
            grid[x + 1, y].wire(true);
            var decoder = new global::Terraria.MessageBuffer { whoAmI = 256 };
            packet.AsSpan(2).CopyTo(decoder.readBuffer);
            decoder.GetData(0, packet.Length - 2, out int kind);
            Assert.That(kind, Is.EqualTo(20));
            Assert.That(grid[x, y].wire(), Is.True);
            Assert.That(grid[x + 1, y].wire(), Is.True);
        }
        finally
        {
            NativeTileTestGrid.Set(oldGrid);
            global::Terraria.Main.maxTilesX = oldWidth; global::Terraria.Main.maxTilesY = oldHeight;
            global::Terraria.Main.player[slot] = oldPlayer;
            global::Terraria.Netplay.Clients[slot] = oldClient; global::Terraria.Netplay.Clients[bystander] = oldBystander;
            global::Terraria.NetMessage.buffer[slot] = oldBuffer;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldMyPlayer;
            global::Terraria.Main.dedServ = oldDedicated;
            global::Terraria.Netplay.Connection = oldConnection; NativeTestAccess.Diagnostics = oldDiagnostics;
        }
    }

    private sealed class StrikeFixtureSocket(Action<byte[]>? sent = null) : ISocket
    {
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => new TcpAddress(System.Net.IPAddress.Loopback, 12345);
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            sent?.Invoke(data.AsSpan(offset, size).ToArray());
            callback(state);
        }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
    }

    [Test]
    [NonParallelizable]
    public async Task NativePlayerStateEventsObserveConsecutiveTicksWithoutInventingCombatAttribution()
    {
        const int slot = 6;
        var world = new WorldId("player-state-events");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger(), boundary);
        var oldNative = global::Terraria.Main.player[slot];
        var oldClient = global::Terraria.Netplay.Clients[slot];
        int oldMode = global::Terraria.Main.netMode, oldPlayer = global::Terraria.Main.myPlayer;
        bool oldDedicated = global::Terraria.Main.dedServ;
        await using var faulty = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultyPlayerState", Path.GetTempPath()) { FaultThreshold = 1 });
        await using var scope = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.PlayerState", Path.GetTempPath()));
        var vitals = new List<PlayerVitalsChangedEvent>();
        var deaths = new List<PlayerDeathObservedEvent>();
        var respawns = new List<PlayerRespawnObservedEvent>();
        var counters = new List<PlayerDeathCountersChangedEvent>();
        var pvp = new List<PlayerPvpChangedEvent>();
        var buffs = new List<PlayerBuffsChangedEvent>();
        faulty.WorldEvents.OnPlayerVitalsChanged(_ => throw new InvalidOperationException("fixture"));
        scope.WorldEvents.OnPlayerVitalsChanged(vitals.Add);
        scope.WorldEvents.OnPlayerDeathObserved(deaths.Add);
        scope.WorldEvents.OnPlayerRespawnObserved(respawns.Add);
        scope.WorldEvents.OnPlayerDeathCountersChanged(counters.Add);
        scope.WorldEvents.OnPlayerPvpChanged(pvp.Add);
        scope.WorldEvents.OnPlayerBuffsChanged(buffs.Add);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        void Tick() => global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);

        try
        {
            global::Terraria.Main.netMode = 2; global::Terraria.Main.myPlayer = 255; global::Terraria.Main.dedServ = true;
            boundary.Attach(); hooks.Attach();
            global::Terraria.Player Open(bool dead = false)
            {
                var native = new global::Terraria.Player { active = true, whoAmI = slot, name = "PlayerState", dead = dead,
                    statLife = dead ? 0 : 100, statLifeMax2 = 100, statMana = 20, statManaMax2 = 20 };
                global::Terraria.Main.player[slot] = native;
                var client = new global::Terraria.RemoteClient { Id = slot };
                global::Terraria.Netplay.Clients[slot] = client;
                client.Activate(new StrikeFixtureSocket());
                client.State = (int)TerrariaConnectionState.FullyConnected;
                return native;
            }

            var player = Open();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Assert.That(boundary.TryGet(new PlayerId(slot), out var first), Is.True);
            Tick(); // capture baseline, not a synthetic death/heal/buff event on join
            Assert.That(vitals, Is.Empty); Assert.That(buffs, Is.Empty);
            player.statLife = 91; player.statMana = 18; player.hostile = true; player.team = 2;
            player.buffType[0] = 2;
            Tick();
            Assert.That(vitals.Single().LifeDelta, Is.EqualTo(-9));
            Assert.That(vitals[0].ManaDelta, Is.EqualTo(-2));
            Assert.That(vitals[0].After.WorldId, Is.EqualTo(world));
            Assert.That(vitals[0].After.SessionId, Is.EqualTo(first!.SessionId));
            Assert.That(faulty.Faults.Quarantined, Is.True);
            Assert.That(pvp.Single().After.IsHostile, Is.True);
            Assert.That(buffs.Single().After, Is.EqualTo(new[] { 2 }));
            Assert.Throws<NotSupportedException>(() => ((IList<int>)buffs[0].After)[0] = 99);

            player.buffType[0] = 0; player.buffType[1] = 2; Tick();
            Assert.That(buffs, Has.Count.EqualTo(1), "Slot reordering is not buff membership change.");
            player.dead = true; player.statLife = 0; player.numberOfDeathsPVP++;
            dispatcher.OnThread = false; Tick(); dispatcher.OnThread = true;
            Assert.That(deaths, Is.Empty);
            Tick(); Tick();
            Assert.That(deaths.Single().Kind, Is.EqualTo(PlayerObservedDeathKind.Pvp));
            Assert.That(counters.Single().After.DeathsPvp, Is.EqualTo(counters[0].Before.DeathsPvp + 1));
            player.dead = false; player.statLife = 100; player.buffType[1] = 0; Tick();
            Assert.That(respawns, Has.Count.EqualTo(1));
            Assert.That(buffs[1].After, Is.Empty);
            Assert.That(buffs[0].After, Is.EqualTo(new[] { 2 }), "Earlier observations remain detached.");

            var replacement = Open(dead: true);
            Tick(); // old slot snapshot cannot identify the new socket
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Tick(); // fresh baseline, no false death across sessions
            Assert.That(deaths, Has.Count.EqualTo(1));
            replacement.dead = false; replacement.statLife = 100; Tick();
            Assert.That(respawns, Has.Count.EqualTo(2));
            Assert.That(respawns[1].After.SessionId, Is.Not.EqualTo(first.SessionId));
            replacement.dead = true; replacement.statLife = 0; Tick();
            Assert.That(deaths[^1].Kind, Is.EqualTo(PlayerObservedDeathKind.Unknown), "No same-tick counter change, no inferred attribution.");
            replacement.numberOfDeathsPVE++; Tick();
            Assert.That(deaths, Has.Count.EqualTo(2));
            Assert.That(counters[^1].After.DeathsPve, Is.EqualTo(counters[^1].Before.DeathsPve + 1));
            int count = vitals.Count;
            await scope.DisposeAsync(); await faulty.DisposeAsync();
            replacement.statLife = 55; Tick();
            Assert.That(vitals, Has.Count.EqualTo(count));
            Assert.That(events.HasSubscribers<PlayerVitalsChangedEvent>(), Is.False);
            await using var resumed = new HotModuleRegistrationScope(
                WorldEventHost(events),
                new("Plugin.ResumedPlayerState", Path.GetTempPath()));
            resumed.WorldEvents.OnPlayerVitalsChanged(vitals.Add);
            replacement.statLife = 54; Tick();
            Assert.That(vitals, Has.Count.EqualTo(count), "A new observation subscription establishes a fresh baseline.");
            replacement.statLife = 53; Tick();
            Assert.That(vitals[^1].LifeDelta, Is.EqualTo(-1));
        }
        finally
        {
            hooks.Dispose(); boundary.Dispose();
            global::Terraria.Main.player[slot] = oldNative;
            global::Terraria.Netplay.Clients[slot] = oldClient;
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.myPlayer = oldPlayer; global::Terraria.Main.dedServ = oldDedicated;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeNpcNotificationsAreWorldScopedDetachedGuardedAndUnsubscribed()
    {
        var world = new WorldId("event-world");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread();
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger());
        hooks.Attach();
        var faulty = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultyEvents", Path.GetTempPath()) { FaultThreshold = 2 });
        var healthy = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.HealthyEvents", Path.GetTempPath()));
        try
        {
            int failures = 0;
            var observed = new List<NpcEventSnapshot>();
            faulty.WorldEvents.OnNpcKilled(_ => { failures++; throw new InvalidOperationException("plugin failure"); });
            healthy.WorldEvents.OnNpcKilled(value => observed.Add(value.Npc));
            var npc = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 7, type = 22, life = 0, position = new(100, 200) }, (byte)(4));
            global::TerrariaRuntime.Hooks.NPC.InvokeKilled(npc);
            npc.position = new(300, 400);
            global::TerrariaRuntime.Hooks.NPC.InvokeKilled(npc);
            global::TerrariaRuntime.Hooks.NPC.InvokeKilled(npc);
            Assert.That(failures, Is.EqualTo(2));
            Assert.That(faulty.Faults.Quarantined, Is.True);
            Assert.That(observed.Count, Is.EqualTo(3));
            Assert.That(observed[0], Is.EqualTo(new NpcEventSnapshot(world, 7, 4, 22, new(100, 200), 0, false, false)));
            var projectiles = new List<ProjectileEventSnapshot>();
            healthy.WorldEvents.OnProjectileSynchronized(e => projectiles.Add(e.Projectile));
            healthy.WorldEvents.OnProjectileRemoved(e => projectiles.Add(e.Projectile));
            bool previousDedicated = global::Terraria.Main.dedServ;
            try
            {
                global::Terraria.Main.dedServ = true;
                var projectile = new global::Terraria.Projectile { whoAmI = 2, key = (global::Terraria.DataStructures.ProjectileKey)123, type = 7, owner = 3, position = new(14, 16) };
                var buffer = new global::Terraria.MessageBuffer { whoAmI = 3 };
                global::TerrariaRuntime.Hooks.MessageBuffer.NotifyServerProjectileSync(buffer, projectile);
                projectile.position = new(20, 30);
                global::TerrariaRuntime.Hooks.MessageBuffer.NotifyServerProjectileRemoval(buffer, projectile);
                Assert.That(projectiles, Is.EqualTo(new[] { new ProjectileEventSnapshot(world, 2, 123, 7, 3, new(14, 16)),
                    new ProjectileEventSnapshot(world, 2, 123, 7, 3, new(20, 30)) }));
            }
            finally { global::Terraria.Main.dedServ = previousDedicated; }
            dispatcher.OnThread = false;
            global::TerrariaRuntime.Hooks.NPC.InvokeKilled(npc);
            Assert.That(observed.Count, Is.EqualTo(3));
            await faulty.DisposeAsync();
            await healthy.DisposeAsync();
            Assert.That(events.HasSubscribers<NpcKilledEvent>(), Is.False);
            Assert.That(events.HasSubscribers<ProjectileSynchronizedEvent>(), Is.False);
            Assert.That(events.HasSubscribers<ProjectileRemovedEvent>(), Is.False);
        }
        finally { await faulty.DisposeAsync(); await healthy.DisposeAsync(); }
    }

    private sealed class EventGameThread : IGameThreadDispatcher
    {
        public bool OnThread { get; set; } = true;
        public bool RejectPosts { get; set; }
        public int Posts { get; private set; }
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => OnThread;
        public void AssertGameThread() { }
        private Action? pending;
        public bool HasPending => Volatile.Read(ref pending) is not null;
        public bool TryPost(string name, Action action) { Posts++; if (RejectPosts) return false; pending = action; return true; }
        public void RunPending() { OnThread = true; var action = pending; pending = null; action!(); OnThread = false; }
        public Func<bool>? RenderStep { get; private set; }
        public bool TrySchedule(string name, Func<bool> step) { RenderStep = step; return true; }
    }

    [Test]
    [NonParallelizable]
    public async Task NativeTickAndSaveCompletionAreWorldLocalGuardedAndRetired()
    {
        var world = new WorldId("lifecycle-events");
        var events = new WorldGameplayEventHub();
        var dispatcher = new EventGameThread();
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new NullLogger());
        hooks.Attach();
        await using var faulty = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultyLifecycle", Path.GetTempPath()) { FaultThreshold = 2 });
        await using var healthy = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.HealthyLifecycle", Path.GetTempPath()));
        bool previousDedicated = global::Terraria.Main.dedServ;
        try
        {
            global::Terraria.Main.dedServ = true;
            dispatcher.OnThread = false;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveCompleted(true, null);
            Assert.That(dispatcher.Posts, Is.Zero, "No subscribers means no dispatch.");

            var ticks = new List<WorldTickCompletedEvent>();
            var saves = new List<WorldSaveCompletedEvent>();
            int faults = 0;
            faulty.WorldEvents.OnTickCompleted(_ => { faults++; throw new InvalidOperationException("plugin fault"); });
            healthy.WorldEvents.OnTickCompleted(e => { Assert.That(dispatcher.IsGameThread, Is.True); ticks.Add(e); });
            healthy.WorldEvents.OnSaveCompleted(e => { Assert.That(dispatcher.IsGameThread, Is.True); saves.Add(e); });

            var timer = System.Diagnostics.Stopwatch.StartNew();
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);
            Assert.That(ticks, Is.Empty);
            dispatcher.OnThread = true;
            for (int i = 0; i < 3; i++) global::TerrariaRuntime.Hooks.Main.NotifyDedicatedTickCompleted(timer);
            Assert.That(faults, Is.EqualTo(2));
            Assert.That(faulty.Faults.Quarantined, Is.True);
            Assert.That(ticks.Count, Is.EqualTo(3));
            Assert.That(ticks.All(tick => tick.WorldId == world && tick.Duration >= TimeSpan.Zero), Is.True);
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveCompleted(true, null);
            Assert.That(saves, Is.EqualTo(new[] { new WorldSaveCompletedEvent(world, true, null) }));

            dispatcher.OnThread = false;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveFailure(new IOException("not exposed to plugins"));
            Assert.That(saves.Count, Is.EqualTo(1));
            Assert.That(dispatcher.Posts, Is.EqualTo(1));
            dispatcher.RunPending();
            Assert.That(saves[1], Is.EqualTo(new WorldSaveCompletedEvent(world, false, nameof(IOException))));

            dispatcher.RejectPosts = true;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveCompleted(false, null);
            Assert.That(saves.Count, Is.EqualTo(2));
            dispatcher.RejectPosts = false;
            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveCompleted(true, null);
            // In-flight queued notification must not cross adapter retirement/reattachment.
            hooks.Dispose();
            hooks.Attach();
            dispatcher.RunPending();
            Assert.That(saves.Count, Is.EqualTo(2));

            global::TerrariaRuntime.Hooks.Main.NotifyDedicatedWorldSaveCompleted(true, null);
            await healthy.DisposeAsync();
            await faulty.DisposeAsync();
            Assert.That(events.HasSubscribers<WorldTickCompletedEvent>(), Is.False);
            Assert.That(events.HasSubscribers<WorldSaveCompletedEvent>(), Is.False);
            dispatcher.RunPending();
            Assert.That(saves.Count, Is.EqualTo(2), "Pending save cannot invoke retired plugins.");
        }
        finally { global::Terraria.Main.dedServ = previousDedicated; }
    }

    [Test]
    [NonParallelizable]
    public async Task NpcTransformPoliciesFailOpenOnPluginFaultAndRespectExplicitVeto()
    {
        var events = new WorldGameplayEventHub();
        using var hooks = new NativeGameplayEventHooks(WorldId.Primary, events, new EventGameThread(), new NullLogger());
        hooks.Attach();
        var suspect = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.FaultyPolicy", Path.GetTempPath()));
        var policy = new HotModuleRegistrationScope(
            WorldEventHost(events),
            new("Plugin.TransformPolicy", Path.GetTempPath()));
        try
        {
            suspect.WorldEvents.AllowNpcTransform(_ => throw new InvalidOperationException("policy fault"));
            policy.WorldEvents.AllowNpcTransform(value => value.RequestedType != 23);
            var npc = NativeTestAccess.WithGeneration(new global::Terraria.NPC { whoAmI = 1, type = 22}, (byte)(1));
            bool Invoke(int requested)
            {
                float a = 0, b = 0, c = 0, d = 0;
                bool reposition = false;
                return global::TerrariaRuntime.Hooks.NPC.InvokeTransforming(npc, ref requested, ref a, ref b, ref c, ref d, ref reposition);
            }
            Assert.That(Invoke(23), Is.False);
            Assert.That(Invoke(24), Is.True);
            Assert.That(suspect.Faults.Count, Is.EqualTo(2));
            NpcLootCreatingEvent? loot = null;
            policy.WorldEvents.AllowNpcLoot(value => { loot = value; return false; });
            int cancelledSlot = global::TerrariaRuntime.Hooks.NPC.InvokeDropLoot(new global::Terraria.DataStructures.EntitySource_DebugCommand(),
                10, 20, 4, 4, 8, 3, false, 0, default, null, default, npc);
            Assert.That(cancelledSlot, Is.EqualTo(global::Terraria.Main.maxItems));
            Assert.That(loot!.Value.ItemType, Is.EqualTo(8));
            Assert.That(loot.Value.Stack, Is.EqualTo(3));
            await policy.DisposeAsync();
            Assert.That(Invoke(23), Is.True);
            Assert.That(events.HasPolicies<NpcLootCreatingEvent>(), Is.False);
            await suspect.DisposeAsync();
            Assert.That(events.HasPolicies<NpcTransformingEvent>(), Is.False);
        }
        finally { await policy.DisposeAsync(); await suspect.DisposeAsync(); }
    }

    [Test]
    public async Task PluginSchematicCaptureHasBoundedAdmissionAndReturnsDetachedCodecData()
    {
        var world = new WorldId("schematic-world");
        var dispatcher = new EventGameThread { OnThread = false };
        var source = new TestSchematicSource(dispatcher);
        var service = new SchematicSnapshotService(world, source, dispatcher);
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, null, null, Schematics: service);
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Schematic", Path.GetTempPath()));
        var api = ((IVegaPluginContext)scope).World.Schematics;
        var pending = api.CaptureAsync(new SceneBounds(10, 20, 2, 2));
        Assert.That(pending.IsCompleted, Is.False);
        Assert.That((await api.CaptureAsync(new SceneBounds(10, 20, 2, 2))).Status, Is.EqualTo(WorldSchematicCaptureStatus.Busy));
        Assert.That(source.Captures, Is.Zero);
        dispatcher.RunPending();
        var result = await pending;
        Assert.That(result.Status, Is.EqualTo(WorldSchematicCaptureStatus.Captured));
        Assert.That(SchematicBinary.Deserialize(result.Data.Span).Npcs.Single().NpcType, Is.EqualTo(22));
        Assert.That(source.Captures, Is.EqualTo(1));
        var template = api.CaptureStaticAsync(new SceneBounds(10, 20, 2, 2));
        dispatcher.RunPending();
        var document = SchematicBinary.Deserialize((await template).Data.Span);
        Assert.That(document.Npcs, Is.Empty);
        Assert.That(document.WorldItems, Is.Empty);
        Assert.That(document.Tiles, Has.Length.EqualTo(4));
        Assert.That((await service.CaptureAsync(WorldId.Primary, new SceneBounds(10, 20, 2, 2))).Status, Is.EqualTo(WorldSchematicCaptureStatus.Invalid));
    }

    private sealed class TestSchematicSource(IGameThreadDispatcher dispatcher) : ISchematicCaptureSource
    {
        public int Captures { get; private set; }
        public SchematicDocument Capture(in SchematicBounds bounds, bool includeActors = true)
        {
            Assert.That(dispatcher.IsGameThread, Is.True);
            Captures++;
            return new SchematicDocument { ContentVersion = 279, Width = bounds.Width, Height = bounds.Height,
                Tiles = new SchematicTile[bounds.Width * bounds.Height], Npcs = includeActors ? [new(22, 16, 16)] : [],
                WorldItems = includeActors ? [new(new(8, 1), 1, 1)] : [] };
        }
    }

    [TestCase("primary")]
    [TestCase("arena")]
    public async Task SchematicPlacementDispatchesSupportedRecordsButRefusesUnrepresentableTiles(string worldName)
    {
        var world = new WorldId(worldName);
        var dispatcher = new EventGameThread();
        int placed = 0;
        var service = new SchematicSnapshotService(world, new TestSchematicSource(dispatcher), dispatcher,
            (document, tiles, bounds) =>
            {
                placed++;
                Assert.That(bounds, Is.EqualTo(new SceneBounds(50, 60, 2, 2)));
                Assert.That(document.Npcs.Single().NpcType, Is.EqualTo(22));
                Assert.That(document.WorldItems.Single().Item, Is.EqualTo(new SchematicItemStack(8, 1)));
                Assert.That(document.Chests.Single().Capacity, Is.EqualTo(80));
                Assert.That(document.Chests.Single().Items[79], Is.EqualTo(new SchematicItemStack(8, 2)));
                return new(WorldSchematicPlacementStatus.Applied, document.Npcs.Length);
            });
        byte[] Encode(bool unsupported) => SchematicBinary.Serialize(new SchematicDocument
        {
            ContentVersion = 279, Width = 2, Height = 2,
            Tiles = [default(SchematicTile) with { Shape = unsupported ? (byte)6 : (byte)0 }, default, default, default],
            Npcs = [new(22, 16, 16)], WorldItems = [new(new(8, 1), 0, 0)],
            Chests = [new(0, 0, "Expanded", Enumerable.Repeat(default(SchematicItemStack), 79).Append(new(8, 2)).ToArray()) { Capacity = 80 }]
        });
        Assert.That((await service.PlaceAsync(new WorldId("other"), Encode(false), 50, 60)).Status, Is.EqualTo(WorldSchematicPlacementStatus.Unavailable));
        Assert.That((await service.PlaceAsync(world, Encode(true), 50, 60)).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
        Assert.That(placed, Is.Zero);
        Assert.That((await service.PlaceAsync(world, Encode(false), 50, 60)).Status, Is.EqualTo(WorldSchematicPlacementStatus.Applied));
        Assert.That(placed, Is.EqualTo(1));
    }

    [Test]
    public async Task RoomPlacementReservesDecodedAreaBeforeEditingAndReleasesOnFailure()
    {
        var dispatcher = new EventGameThread();
        var world = WorldId.Primary;
        var visibility = new SceneVisibilityRuntime();
        var activation = Guid.NewGuid();
        var status = WorldSchematicPlacementStatus.Failed;
        int edits = 0;
        var service = new SchematicSnapshotService(world, new TestSchematicSource(dispatcher), dispatcher,
            (document, _, bounds) =>
            {
                Assert.That(visibility.SnapshotLayers().Single().RoomBounds, Is.EqualTo(bounds));
                if (edits == 2) Assert.That(document.Npcs.Length + document.WorldItems.Length, Is.Zero);
                edits++;
                return new(status);
            });
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.trschem");
        try
        {
            await File.WriteAllBytesAsync(path, SchematicBinary.Serialize(new SchematicDocument
                { ContentVersion = 279, Width = 8, Height = 6, Tiles = new SchematicTile[48] }));
            ValueTask<WorldSchematicPlacementResult> Place() => service.PlaceRoomAsync(path, 120, 80,
                area => visibility.CreateSandbox(world, "room", "Vega.TUI", activation, area, 4, default), default);
            Assert.That((await Place()).Status, Is.EqualTo(WorldSchematicPlacementStatus.Failed));
            Assert.That(visibility.HasArenas, Is.False);
            status = WorldSchematicPlacementStatus.Applied;
            Assert.That((await Place()).Status, Is.EqualTo(status));
            var room = visibility.SnapshotLayers().Single();
            Assert.That(room.RoomBounds, Is.EqualTo(new SceneBounds(120, 80, 8, 6)));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Place());
            Assert.That(edits, Is.EqualTo(2));
            Assert.That(visibility.CloseEmptyRoom(room.Id, activation), Is.True);
            Assert.That(visibility.HasArenas, Is.False);
            var copy = await service.CopyRoomAsync(new(60, 80, 4, 9), 200, 180,
                area => visibility.CreateSandbox(world, "copy", "Vega.TUI", activation, area, 3, default), default);
            Assert.That(copy.Status, Is.EqualTo(WorldSchematicPlacementStatus.Applied));
            Assert.That(visibility.SnapshotLayers().Single().RoomBounds, Is.EqualTo(new SceneBounds(200, 180, 4, 9)));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task PluginSchematicPlacementRevalidatesTheEditorOnTheWorldThread()
    {
        var world = WorldId.Primary;
        var dispatcher = new EventGameThread { OnThread = false };
        var editor = new PlayerSnapshot(new(1), "editor", false, 100, 100, 20, 20, default, false, 0)
        { WorldId = world, SessionId = PlayerSessionId.New() };
        var bounds = new SceneBounds(10, 20, 2, 2);
        bool authorized = true;
        int placements = 0, checks = 0;
        var service = new SchematicSnapshotService(world, new TestSchematicSource(dispatcher), dispatcher,
            (document, _, target) =>
            {
                Assert.That(dispatcher.IsGameThread, Is.True);
                Assert.That(target, Is.EqualTo(bounds));
                placements++;
                return new(WorldSchematicPlacementStatus.Applied, document.Npcs.Length);
            },
            authorizePlacement: (candidate, target) =>
            {
                Assert.That(dispatcher.IsGameThread, Is.True);
                Assert.That(target, Is.EqualTo(bounds));
                checks++;
                return authorized && candidate == editor;
            });
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, null, null, Schematics: service);
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Schematic", Path.GetTempPath()));
        var api = ((IVegaPluginContext)scope).World.Schematics;
        byte[] encoded = SchematicBinary.Serialize(new SchematicDocument
        { ContentVersion = 279, Width = 2, Height = 2, Tiles = new SchematicTile[4], Npcs = [new(22, 16, 16)] });
        Assert.That((await api.PlaceAsync(editor with { SessionId = null }, encoded, bounds.X, bounds.Y)).Status,
            Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
        Assert.That((await api.PlaceAsync(editor with { WorldId = new("another") }, encoded, bounds.X, bounds.Y)).Status,
            Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
        Assert.That(checks, Is.Zero);

        var pending = api.PlaceAsync(editor, encoded, bounds.X, bounds.Y);
        Assert.That(SpinWait.SpinUntil(() => dispatcher.HasPending, TimeSpan.FromSeconds(5)), Is.True);
        authorized = false;
        dispatcher.RunPending();
        Assert.That((await pending).Status, Is.EqualTo(WorldSchematicPlacementStatus.Invalid));
        Assert.That(placements, Is.Zero);

        authorized = true;
        pending = api.PlaceAsync(editor, encoded, bounds.X, bounds.Y);
        Assert.That(SpinWait.SpinUntil(() => dispatcher.HasPending, TimeSpan.FromSeconds(5)), Is.True);
        dispatcher.RunPending();
        Assert.That(await pending, Is.EqualTo(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Applied, 1)));
        Assert.That(checks, Is.EqualTo(2));
        Assert.That(placements, Is.EqualTo(1));
    }

    [Test]
    public async Task PluginVirtualChestOwnsRevisionedContentsAndProviderLifetime()
    {
        var world = new WorldId("plugin-chests");
        var scenes = new SceneRuntime();
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, scenes, null);
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(1), "viewer", DateTimeOffset.UtcNow);
        scenes.OpenSession(world, opened);
        var player = new PlayerSnapshot(opened.PlayerId, opened.PlayerName, false, 100, 100, 20, 20, new(160, 160), false, 0)
        { WorldId = world, SessionId = opened.SessionId };
        var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.Chests", Path.GetTempPath()));
        try
        {
            var fake = ((IVegaPluginContext)scope).World.FakeProvider;
            Assert.That(fake.SupportsVirtualChests, Is.True);
            Assert.That(fake.SupportsVirtualSigns, Is.True);
            var provider = fake.CreatePersonal("display", new(10, 10, 4, 4),
                SceneTileArea.Fill(4, 4, new SceneTile(21, Flags: SceneTileFlags.Active)), [SceneSessionObserver.From(opened)]);
            using var chest = provider.CreateVirtualChest(0, 0, "Rewards", [new(0, 1, 5, 0)]);
            using var sign = provider.CreateVirtualSign(2, 0, "Welcome");
            Assert.That(sign.TrySetText(1, "Updated text"), Is.True);
            Assert.That(sign.TrySetText(1, "stale"), Is.False);
            Assert.That(scenes.TryRequestVirtualSignRead(player, 12, 10), Is.True);
            Assert.That(sign.TryTakeReadRequest(out var read), Is.True);
            Assert.That(read!.Value.Sign.Definition.Text, Is.EqualTo("Updated text"));
            Assert.That(chest.Definition.Revision, Is.EqualTo(1));
            Assert.That(chest.TryReplace(1, "Rewards", [new(0, 1, 10, 0)]), Is.True);
            Assert.That(chest.TryReplace(1, "stale", []), Is.False);
            Assert.That(chest.Definition.Items.Single().Stack, Is.EqualTo(10));
            Assert.Throws<ArgumentException>(() => provider.CreateVirtualChest(1, 1, "overlap", []));
            Assert.That(scenes.TryRequestVirtualChestOpen(player, 10, 10), Is.True);
            Assert.That(chest.TryTakeOpenRequest(out var request), Is.True);
            Assert.That(request!.Value.Chest.Definition.Id, Is.EqualTo(chest.Id));
            Assert.That(request.Value.Chest.Definition.Revision, Is.EqualTo(2));
            bool unexpected = false;
            // Tiered JIT can still transition after a short warm-up on a slow CI
            // runner. Require two consecutive steady-state windows under the
            // original limit; a per-poll allocation fails every window.
            var pollAllocations = new long[4];
            int stableWindows = 0, measuredWindows = 0;
            for (; measuredWindows < pollAllocations.Length && stableWindows < 2; measuredWindows++)
            {
                long beforePolls = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10_000; i++)
                    unexpected |= chest.TryTakeOpenRequest(out _) | sign.TryTakeReadRequest(out _);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - beforePolls;
                pollAllocations[measuredWindows] = allocated;
                stableWindows = allocated <= 4096 ? stableWindows + 1 : 0;
            }
            Assert.That(unexpected, Is.False);
            Assert.That(stableWindows, Is.EqualTo(2),
                $"Empty SDK polling must not allocate a closure or enumerator per call. Samples: {string.Join(", ", pollAllocations.Take(measuredWindows))} bytes.");
            provider.Move(5, 0);
            Assert.That(scenes.TryResolveVirtualChest(world, SceneSessionObserver.From(opened), 15, 10, out _), Is.True);
            Assert.That(scenes.TryResolveVirtualSign(world, SceneSessionObserver.From(opened), 17, 10, out _), Is.True);
            using var second = provider.CreateVirtualChest(2, 2, "Other", []);
            chest.Dispose();
            Assert.That(scenes.TryResolveVirtualChest(world, SceneSessionObserver.From(opened), 15, 10, out _), Is.False);
            Assert.That(scenes.TryResolveVirtualChest(world, SceneSessionObserver.From(opened), 17, 12, out _), Is.True);
            Assert.That(scenes.TryResolveVirtualSign(world, SceneSessionObserver.From(opened), 17, 10, out _), Is.True);
            sign.Dispose();
            Assert.That(scenes.TryResolveVirtualSign(world, SceneSessionObserver.From(opened), 17, 10, out _), Is.False);
            Assert.That(scenes.TryResolveVirtualChest(world, SceneSessionObserver.From(opened), 17, 12, out _), Is.True);
            Assert.Throws<ObjectDisposedException>(() => _ = chest.Definition);
            await scope.DisposeAsync();
            Assert.That(scenes.HasActiveOverlays, Is.False);
            Assert.Throws<ObjectDisposedException>(() => _ = second.Definition);
        }
        finally { await scope.DisposeAsync(); }
    }

    [Test]
    public async Task SandboxScenesReserveBoundsAndMoveExactSessionsOnlyWithinTheirActivation()
    {
        var world = new WorldId("arena");
        var visibility = new SceneVisibilityRuntime();
        var services = new VegaPluginRuntimeServices(world, null, null, null, null, null, null, visibility);
        HotModuleRegistrationScope Open() => new(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = services }, new("Games", Path.GetTempPath()));
        await using var scope = Open();
        await using var other = Open();
        var first = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(1), "a", DateTimeOffset.UtcNow);
        var second = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(2), "b", DateTimeOffset.UtcNow);
        visibility.OpenSession(world, first);
        visibility.OpenSession(world, second);
        var a = SceneSessionObserver.From(first);
        var b = SceneSessionObserver.From(second);
        var lobby = scope.Sandboxes.CreateScene("lobby", new(0, 0, 100, 100));
        var game = scope.Sandboxes.CreateScene("game", new(100, 0, 100, 100), 1);
        using var foreign = other.Sandboxes.CreateScene("game", new(200, 0, 100, 100));
        Assert.Throws<InvalidOperationException>(() => other.Sandboxes.CreateScene("overlap", new(99, 0, 3, 1)));
        Assert.That(lobby.TryEnter(a) && lobby.TryEnter(b), Is.True);
        Assert.That(foreign.TryEnter(a), Is.False);
        long revision = visibility.Revision;
        Assert.That(game.TryEnter(a) && game.TryEnter(a), Is.True);
        Assert.That(game.TryEnter(b) || lobby.Leave(a), Is.False);
        Assert.That(visibility.Revision, Is.EqualTo(revision + 1));
        Assert.That((lobby.PlayerCount, game.PlayerCount), Is.EqualTo((1, 1)));
        Assert.That(game.SharedChat && scope.Sandboxes.UsesSharedChat(a), Is.True);
        game.SharedChat = false;
        Assert.That(other.Sandboxes.UsesSharedChat(a), Is.False);
        Assert.That(other.Sandboxes.UsesSharedChat(b), Is.True);
        Assert.That(visibility.CanObserve(world, a.Player, new(SceneEntityKind.Player, b.Player.Slot)), Is.False);
        Assert.That(visibility.CanObserve(world, b.Player, new(SceneEntityKind.Player, a.Player.Slot)), Is.False);
        using var layer = visibility.CreateSessionLayer(world, "other", "external", [a]);
        Assert.That(layer.AssignPlayerSession(a), Is.False);
        visibility.OpenSession(world, new(PlayerSessionId.New(), a.Player, "new", DateTimeOffset.UtcNow));
        Assert.That(scope.Sandboxes.UsesSharedChat(a), Is.False);
        Assert.That(game.PlayerCount, Is.Zero);
        Assert.That(game.TryEnter(a), Is.False);
        Assert.That(game.TryEnter(b), Is.True);
        await scope.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => game.TryEnter(b));
        Assert.Throws<ObjectDisposedException>(() => game.SharedChat = true);
        Assert.That(other.Sandboxes.UsesSharedChat(b), Is.True);
        using var reuse = other.Sandboxes.CreateScene("replacement", game.Bounds);
        Assert.That(reuse.TryEnter(b), Is.True);
        game.Dispose();
        Assert.That(reuse.PlayerCount, Is.EqualTo(1));
    }

    [Test]
    public async Task FakeProviderUsesScopedLeasesAndExactSessionMembershipAcrossReloads()
    {
        var world = new WorldId("sandbox-fake");
        var scenes = new SceneRuntime();
        var visibility = new SceneVisibilityRuntime();
        var nativeWorld = new VegaPluginRuntimeServices(world, null, null, null, null, scenes, null, visibility);
        var first = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(1), "first", DateTimeOffset.UtcNow);
        var second = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(2), "second", DateTimeOffset.UtcNow);
        scenes.OpenSession(world, first); scenes.OpenSession(world, second);
        visibility.OpenSession(world, first); visibility.OpenSession(world, second);
        var a = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.A", Path.GetTempPath()));
        var b = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Plugin.B", Path.GetTempPath()));
        try
        {
            IPluginFakeProvider ownerA = ((IVegaPluginContext)a).World.FakeProvider;
            IPluginFakeProvider ownerB = ((IVegaPluginContext)b).World.FakeProvider;
            var bounds = new SceneBounds(10, 10, 2, 2);
            var stone = SceneTileArea.Fill(2, 2, new SceneTile(1, Flags: SceneTileFlags.Active));
            var air = SceneTileArea.Fill(2, 2, SceneTile.Air);
            var global = ownerA.CreateGlobal("same-name", bounds, stone);
            var competing = ownerB.CreateGlobal("same-name", bounds, air);
            Assert.That(scenes.TryResolveTile(world, first.PlayerId, 10, 10, out var tile, out _), Is.True);
            Assert.That(tile, Is.EqualTo(SceneTile.Air));
            global.SetTop();
            Assert.That(scenes.TryResolveTile(world, first.PlayerId, 10, 10, out tile, out _), Is.True);
            Assert.That(tile.TileType, Is.EqualTo(1));
            var personal = ownerA.CreatePersonal("private", new SceneBounds(20, 20, 2, 2), stone,
                [SceneSessionObserver.From(first), SceneSessionObserver.From(second)], fillOutsideWithAir: true, layer: 10);
            Assert.That(scenes.HasPersonalAirMask(world, first.PlayerId), Is.True);
            personal.SetFillOutsideWithAir(false);
            Assert.That(scenes.HasPersonalAirMask(world, first.PlayerId), Is.False);
            personal.SetFillOutsideWithAir(true);
            personal.Move(1, 0);
            personal.Draw();
            Assert.That(scenes.TryResolveTile(world, first.PlayerId, 21, 20, out _, out _), Is.True);
            var layerA = ownerA.CreateVisibilityLayer("arena", [SceneSessionObserver.From(first)]);
            var layerB = ownerB.CreateVisibilityLayer("arena", [SceneSessionObserver.From(second)]);
            layerA.AssignNpc(7);
            layerB.AssignNpc(7);
            Assert.That(layerA.RemoveNpc(7), Is.False);
            Assert.That(visibility.CanObserve(world, first.PlayerId, new(SceneEntityKind.Npc, 7)), Is.False);
            Assert.That(layerA.AssignPlayer(SceneSessionObserver.From(first)), Is.True);

            var oldClosed = new PlayerSessionClosed(first.SessionId, first.PlayerId, first.PlayerName, DateTimeOffset.UtcNow);
            scenes.CloseSession(world, oldClosed); visibility.CloseSession(world, oldClosed);
            var replacement = first with { SessionId = PlayerSessionId.New() };
            scenes.OpenSession(world, replacement); visibility.OpenSession(world, replacement);
            Assert.That(scenes.HasPersonalAirMask(world, replacement.PlayerId), Is.False);
            Assert.That(scenes.HasPersonalAirMask(world, second.PlayerId), Is.True);
            personal.Move(1, 0); // old requested session cannot be re-added by a later update
            Assert.That(scenes.TryResolveTile(world, replacement.PlayerId, 22, 20, out _, out _), Is.False);
            Assert.That(scenes.TryResolveTile(world, second.PlayerId, 22, 20, out _, out _), Is.True);
            Assert.That(layerA.AssignPlayer(SceneSessionObserver.From(first)), Is.False);
            Assert.That(layerA.AssignPlayer(SceneSessionObserver.From(replacement)), Is.True);
            Assert.That(layerA.RemovePlayer(SceneSessionObserver.From(first)), Is.False);
            personal.SetObservers([SceneSessionObserver.From(replacement)]);
            Assert.That(scenes.TryResolveTile(world, replacement.PlayerId, 22, 20, out _, out _), Is.True);
            // A delayed duplicate notification for the old generation must not clear the new one.
            scenes.CloseSession(world, oldClosed); visibility.CloseSession(world, oldClosed);
            Assert.That(scenes.TryResolveTile(world, replacement.PlayerId, 22, 20, out _, out _), Is.True);
            personal.SetEnabled(false);
            Assert.That(scenes.TryResolveTile(world, replacement.PlayerId, 22, 20, out _, out _), Is.False);
            Assert.That(scenes.HasPersonalAirMask(world, replacement.PlayerId), Is.False);
            personal.SetEnabled(true);
            for (int i = 0; i < 100; i++) ownerA.CreateGlobal("temporary", bounds, air).Dispose();
            Assert.That(scenes.SnapshotScenes(), Has.Count.EqualTo(3));

            await a.DisposeAsync();
            Assert.That(scenes.HasPersonalAirMask(world, replacement.PlayerId), Is.False);
            Assert.That(scenes.SnapshotScenes().Single().Owner, Is.EqualTo("Plugin.B"));
            Assert.That(visibility.SnapshotLayers().Single().Owner, Is.EqualTo("Plugin.B"));
            Assert.That(visibility.CanObserve(world, first.PlayerId, new(SceneEntityKind.Npc, 7)), Is.False);
            Assert.Throws<ObjectDisposedException>(() => personal.Move(1, 0));
            Assert.Throws<ObjectDisposedException>(() => ownerA.CreateGlobal("late", bounds, air));
            Assert.Throws<ObjectDisposedException>(() => ((IVegaPluginContext)a).World.Scenes.Create("late-legacy"));
            Assert.That(scenes.SnapshotScenes(), Has.Count.EqualTo(1));
            competing.Dispose(); competing.Dispose();
            Assert.That(scenes.HasActiveOverlays, Is.False);
        }
        finally { await a.DisposeAsync(); await b.DisposeAsync(); }
        Assert.That(visibility.SnapshotLayers(), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CapturedWorldAndInventoryBelongToOneActivation(bool callerSuppliesToken)
    {
        var release = new TaskCompletionSource<PlayerInventorySnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken nativeToken = default;
        var previousServices = new VegaPluginRuntimeServices(new("old"), new RecordingEnvironment(), null, null, null, null,
            new RecordingInventory(token => { nativeToken = token; return new(release.Task); }));
        var host = new ServerPluginHostServices(new NullCommandRegistry(), new NullLogger()) { NativeWorld = previousServices };
        var activation = new PluginActivation("SamePlugin", Path.GetTempPath());
        await using var previous = new HotModuleRegistrationScope(host, activation);
        var oldWorld = previous.World;
        var oldInventory = previous.Players.Inventory;
        using var caller = new CancellationTokenSource();
        var read = oldInventory.CaptureAsync(new PlayerId(1), callerSuppliesToken ? caller.Token : default);
        Task drained = previous.DrainForRetirementAsync(default);
        try
        {
            Assert.That(nativeToken.IsCancellationRequested, Is.True);
            Assert.That(caller.IsCancellationRequested, Is.False);
            Assert.That(drained.IsCompleted, Is.False);
            var nextHost = host with { NativeWorld = previousServices with { WorldId = new("new"), Inventory = new RecordingInventory() } };
            await using var next = new HotModuleRegistrationScope(nextHost, activation);
            Assert.That((await next.World.Environment.CaptureAsync())?.WorldId, Is.EqualTo(new WorldId("new")));
            Assert.That(await next.Players.Inventory.CaptureAsync(new PlayerId(1)), Is.Not.Null);
            Assert.That(oldWorld.Current, Is.EqualTo(new WorldId("old")));
            Assert.That(await oldWorld.Environment.CaptureAsync(), Is.Null);
            Assert.That(await oldInventory.CaptureAsync(new PlayerId(1)), Is.Null);
        }
        finally { release.TrySetResult(null); }
        await read;
        await drained.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task WorldAndInventoryFacadesUseTypedRuntimeCapabilitiesAndTrackSceneLifetime()
    {
        string dataDirectory = Path.Combine(
            Path.GetTempPath(), "vega-plugin-sdk-world-tests", Guid.NewGuid().ToString("N"));
        var environment = new RecordingEnvironment();
        var tiles = new RecordingTiles();
        var chests = new RecordingChests();
        var npcs = new RecordingNpcs();
        var scenes = new RecordingScenes();
        var inventory = new RecordingInventory(world: new("sandbox-a"));
        var nativeWorld = new VegaPluginRuntimeServices(
            new WorldId("sandbox-a"),
            environment,
            tiles,
            chests,
            npcs,
            scenes,
            inventory);

        var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger()) { NativeWorld = nativeWorld },
            new("Vega.Test.World", dataDirectory));
        IVegaPluginContext plugin = scope;

        WorldEnvironmentSnapshot? environmentSnapshot = await plugin.World.Environment.CaptureAsync();
        WorldTileAreaSnapshot? tileSnapshot = await plugin.World.Tiles.CaptureAsync(new SceneBounds(10, 20, 2, 2));
        ChestSnapshot? chestSnapshot = await plugin.World.Chests.CaptureAsync(30, 40);
        Assert.That((await plugin.World.Chests.FindAtAsync(30, 40))?.Identity.WorldId, Is.EqualTo(nativeWorld.WorldId));
        Assert.That((await plugin.World.Chests.SearchAsync(new()))?.Matches.Single().Identity.WorldId, Is.EqualTo(nativeWorld.WorldId));
        Assert.That((await plugin.World.Chests.PlaceAsync(new(10, 20))).After?.Identity.WorldId, Is.EqualTo(nativeWorld.WorldId));
        IReadOnlyList<NpcSnapshot> npcSnapshot = await plugin.World.Npcs.SnapshotAsync();
        PlayerInventorySnapshot? inventorySnapshot = await plugin.Players.Inventory.CaptureAsync(new PlayerId(3));
        ISceneLease lease = plugin.World.Scenes.Create("test-scene");

        Assert.Multiple(() =>
        {
            Assert.That(plugin.World.Current, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(environmentSnapshot?.WorldId, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(tileSnapshot?.WorldId, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(chestSnapshot?.Identity.WorldId, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(npcSnapshot.Single().Handle.WorldId, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(inventorySnapshot?.PlayerId, Is.EqualTo(new PlayerId(3)));
            Assert.That(scenes.LastOwner, Is.EqualTo("Vega.Test.World"));
            Assert.That(scenes.LastWorld, Is.EqualTo(new WorldId("sandbox-a")));
            Assert.That(((RecordingSceneLease)lease).Disposed, Is.False);
        });

        WorldEnvironmentMutationResult environmentMutation = await plugin.World.Environment.PatchAsync(
            new WorldEnvironmentPatch(IsDaytime: false, TimeTicks: 1200));
        WorldTileMutationResult tileMutation = await plugin.World.Tiles.ReplaceAsync(
            tileSnapshot!,
            tileSnapshot!.Tiles);
        ChestMutationResult chestMutation = await plugin.World.Chests.ReplaceAsync(
            chestSnapshot!,
            chestSnapshot!.Items,
            "renamed");
        NpcOperationResult npcMutation = await plugin.World.Npcs.TeleportAsync(
            npcSnapshot.Single().Handle,
            new PlayerPosition(100, 200));
        InventoryMutationResult inventoryMutation = await plugin.Players.Inventory.ReplaceSlotsAsync(
            inventorySnapshot!, [new(0, 1, 1)]);

        var wrongWorld = await plugin.Players.Inventory.ReplaceSlotsAsync(inventorySnapshot! with { WorldId = new("elsewhere") }, [new(0, 1, 1)]);
        Assert.That(wrongWorld.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
        Assert.That(inventory.ExactWrites, Is.EqualTo(1));

        Assert.Multiple(() =>
        {
            Assert.That(environmentMutation.IsSuccess, Is.True);
            Assert.That(tileMutation.IsSuccess, Is.True);
            Assert.That(chestMutation.IsSuccess, Is.True);
            Assert.That(npcMutation.IsSuccess, Is.True);
            Assert.That(inventoryMutation.IsSuccess, Is.True);
            Assert.That(environment.LastActor, Is.EqualTo("Vega.Test.World"));
            Assert.That(tiles.LastActor, Is.EqualTo("Vega.Test.World"));
            Assert.That(chests.LastActor, Is.EqualTo("Vega.Test.World"));
            Assert.That(npcs.LastActor, Is.EqualTo("Vega.Test.World"));
        });

        await scope.DisposeAsync();
        Assert.That(((RecordingSceneLease)lease).Disposed, Is.True);
        if (Directory.Exists(dataDirectory)) Directory.Delete(dataDirectory, recursive: true);
    }

    private sealed class RecordingEnvironment : IWorldEnvironmentService
    {
        public string? LastActor { get; private set; }

        public ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<WorldEnvironmentSnapshot?>(new WorldEnvironmentSnapshot(
                worldId, 8400, 2400, 100, 200, true, 1000, 0, false, false,
                false, 0, 0, false, DateTimeOffset.UtcNow));

        public ValueTask<WorldEnvironmentMutationResult> PatchAsync(
            WorldEnvironmentMutationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            return ValueTask.FromResult(new WorldEnvironmentMutationResult(
                WorldEnvironmentMutationStatus.Applied,
                new WorldEnvironmentSnapshot(
                    request.WorldId, 8400, 2400, 100, 200,
                    request.Patch.IsDaytime ?? true,
                    request.Patch.TimeTicks ?? 1000,
                    0, false, false, false, 0, 0, false, DateTimeOffset.UtcNow)));
        }
    }

    [Test]
    public async Task SectionHelpersKeepRevisionReceiptsAndDoNotApplyStaleUndo()
    {
        var world = WorldId.Primary;
        var bounds = new SceneBounds(1, 2, 2, 2);
        var native = new RecordingTiles
        {
            Section = new(world, Guid.NewGuid(), 1, bounds,
                new(SceneTileArea.Fill(2, 2, SceneTile.Air), []))
        };
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger())
            { NativeWorld = new VegaPluginRuntimeServices(world, null, native, null, null, null, null) },
            new("Plugin.Section", Path.GetTempPath()));
        var snapshot = new PlayerSnapshot(new(1), "editor", false, 100, 100, 20, 20, default, false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var editor = new PluginPlayer(snapshot, scope.Players, scope.Identity);
        var tiles = scope.World.Tiles;
        var air = (await tiles.CopyAsync(bounds))!;
        var solid = new SceneTile(1, Flags: SceneTileFlags.Active);
        var fill = await tiles.FillAsync(editor, bounds, solid);
        Assert.That(fill.Status, Is.EqualTo(WorldTileMutationStatus.Applied));
        Assert.That(fill.After!.Image.Tiles[0, 0], Is.EqualTo(solid));
        var undo = await tiles.ReverseSectionAsync(editor, fill);
        Assert.That(undo.After!.Image.Tiles[0, 0], Is.EqualTo(SceneTile.Air));
        Assert.That((await tiles.ReverseSectionAsync(editor, fill)).Status, Is.EqualTo(WorldTileMutationStatus.RevisionConflict));
        var redo = await tiles.ReverseSectionAsync(editor, undo);
        Assert.That(redo.After!.Image.Tiles[0, 0], Is.EqualTo(solid));
        var paste = await tiles.PasteSectionAsync(editor, bounds.X, bounds.Y, air);
        Assert.That(paste.After!.Image.Tiles[0, 0], Is.EqualTo(SceneTile.Air));
        Assert.That(native.LastSectionEditor, Is.EqualTo(snapshot));
    }
    [Test]
    public async Task MaterialReadsAndRepairsFollowTheCurrentWorldAndPluginLifetime()
    {
        var world = WorldId.Primary;
        var native = new RecordingTiles { Materials = new(325, 32, [new(0, "Dirt", true, false)], [], []) };
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger())
            { NativeWorld = new VegaPluginRuntimeServices(world, null, native, null, null, null, null) },
            new("Plugin.Materials", Path.GetTempPath()));
        var hosted = scope.World;
        Assert.That(hosted.Materials, Is.SameAs(native.Materials));
        var editor = new PlayerSnapshot(new(1), "editor", false, 100, 100, 20, 20, default, false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        var area = new SceneBounds(4, 4, 2, 2);
        var result = await hosted.Tiles.RepairObjectsAsync(editor with { WorldId = new("elsewhere") }, area, WorldObjectRepairMode.RegisterMissing);
        Assert.That(result.Status, Is.EqualTo(WorldTileMutationStatus.Invalid));
        Assert.That(native.LastSectionEditor, Is.Null);
        await hosted.Tiles.RepairObjectsAsync(editor, area, WorldObjectRepairMode.RegisterMissing);
        Assert.That(native.LastSectionEditor, Is.SameAs(editor));
        await hosted.Tiles.RepairObjectsAsServerAsync(area, WorldObjectRepairMode.RemoveEmptyOrphans);
        Assert.That(native.ServerRepairs, Is.EqualTo(1));
        await scope.DisposeAsync();
        Assert.That(hosted.Materials.IsAvailable, Is.False);
        Assert.That((await hosted.Tiles.RepairObjectsAsServerAsync(area, WorldObjectRepairMode.RemoveEmptyOrphans)).Status,
            Is.EqualTo(WorldTileMutationStatus.Failed));
        Assert.That(native.ServerRepairs, Is.EqualTo(1));
    }

    private sealed class RecordingTiles : IWorldTileService
    {
        public WorldMaterialCatalog Materials { get; init; } = WorldMaterialCatalog.Unavailable;
        public int ServerRepairs { get; private set; }
        public ValueTask<WorldObjectRepairResult> RepairObjectsAsync(PlayerSnapshot editor, SceneBounds bounds,
            WorldObjectRepairMode mode, WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default)
        {
            LastSectionEditor = editor;
            return ValueTask.FromResult(new WorldObjectRepairResult(WorldTileMutationStatus.Applied));
        }

        public ValueTask<WorldObjectRepairResult> RepairObjectsAsServerAsync(SceneBounds bounds, WorldObjectRepairMode mode,
            WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default)
        {
            ServerRepairs++;
            return ValueTask.FromResult(new WorldObjectRepairResult(WorldTileMutationStatus.Applied));
        }
        public WorldSectionSnapshot? Section { get; set; }
        public PlayerSnapshot? LastSectionEditor { get; private set; }

        public ValueTask<bool> CanBuildAsync(PlayerSnapshot editor, SceneBounds bounds, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Section is { } section && section.WorldId == editor.WorldId && section.Bounds == bounds);

        public ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(WorldId world, SceneBounds bounds, CancellationToken token = default) =>
            ValueTask.FromResult(Section is { } section && section.WorldId == world && section.Bounds == bounds ? section : null);

        public ValueTask<WorldSectionEditResult> ReplaceSectionAsync(PlayerSnapshot editor, WorldSectionSnapshot expected,
            WorldSectionImage replacement, CancellationToken token = default, IReadOnlyList<WorldTilePlacement>? placements = null)
        {
            LastSectionEditor = editor;
            if (Section != expected) return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.RevisionConflict));
            Section = expected with { Revision = expected.Revision + 1, Image = replacement };
            return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Applied, expected, Section));
        }
        public string? LastActor { get; private set; }

        public ValueTask<WorldTileAreaSnapshot?> CaptureAsync(
            WorldId worldId,
            SceneBounds bounds,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<WorldTileAreaSnapshot?>(new WorldTileAreaSnapshot(
                worldId,
                bounds,
                7,
                new SceneTileArea(bounds.Width, bounds.Height,
                    Enumerable.Repeat(SceneTile.Air, bounds.Width * bounds.Height).ToArray()),
                DateTimeOffset.UtcNow));

        public ValueTask<WorldTileMutationResult> ReplaceAsync(
            WorldTileMutationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            return ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Applied));
        }
    }

    private sealed class RecordingChests : IChestService
    {
        public string? LastActor { get; private set; }
        public WorldId LastSearchWorld { get; private set; }

        public ValueTask<ChestSearchMatch?> FindAtAsync(WorldId world, int x, int y, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ChestSearchMatch?>(new(new(world, x, y), "test"));
        public ValueTask<ChestSearchPage?> SearchAsync(WorldId world, ChestSearchQuery query, CancellationToken cancellationToken = default)
        {
            LastSearchWorld = world;
            return ValueTask.FromResult<ChestSearchPage?>(new([new(new(world, 10, 20), "test")], null));
        }
        public ValueTask<ChestMutationResult> PlaceAsync(WorldId world, ChestPlacementRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChestMutationResult(ChestMutationStatus.Applied, After:
                new(new(world, request.X, request.Y), request.Name ?? "", 1, request.Items ?? [], DateTimeOffset.UtcNow)));

        public ValueTask<ChestSnapshot?> CaptureAsync(
            ChestIdentity identity,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ChestSnapshot?>(new ChestSnapshot(
                identity,
                "test",
                4,
                [new ChestItemSnapshot(0, 1, 1, 0)],
                DateTimeOffset.UtcNow));

        public ValueTask<ChestMutationResult> ReplaceAsync(
            ChestMutationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            return ValueTask.FromResult(new ChestMutationResult(ChestMutationStatus.Applied));
        }
    }

    [Test]
    public async Task NpcCatalogHistoryAndTargetedSpawnsStayBoundToTheHostedWorld()
    {
        var world = new WorldId("arena");
        var npcs = new RecordingNpcs();
        var history = new RecordingBossHistory();
        await using var scope = new HotModuleRegistrationScope(
            new(new NullCommandRegistry(), new NullLogger())
            {
                NativeWorld = new VegaPluginRuntimeServices(world, null, null, null, npcs, null, null, BossDamage: history)
            }, new("Plugin.NpcCatalog", Path.GetTempPath()));
        var api = scope.World.Npcs;
        Assert.That(await api.FindTypesAsync("Blue Slime"), Is.EqualTo(new[] { new NpcTypeDefinition(1, "Blue Slime") }));
        Assert.That((await api.GetBossDamageHistoryAsync())!.WorldId, Is.EqualTo(world));
        Assert.That(history.LastWorld, Is.EqualTo(world));
        var target = new PlayerSnapshot(new(1), "Viewer", false, 100, 100, 20, 20, new(10, 20), false, 0)
            { WorldId = world, SessionId = PlayerSessionId.New() };
        Assert.That((await api.SpawnAsync(1, new(10, 20), new PluginPlayer(target, scope.Players, scope.Identity))).IsSuccess, Is.True);
        Assert.That(npcs.LastSpawn!.TargetPlayer, Is.EqualTo(target));
        Assert.That(npcs.LastSpawn.TargetPlayerSlot, Is.Null);
        Assert.That((await api.SpawnAsync(1, new(10, 20), new PluginPlayer(target with { WorldId = WorldId.Primary }, scope.Players, scope.Identity))).Status, Is.EqualTo(NpcOperationStatus.Invalid));
        Assert.That((await api.SpawnAsync(1, new(10, 20), new PluginPlayer(target with { SessionId = null }, scope.Players, scope.Identity))).Status, Is.EqualTo(NpcOperationStatus.Invalid));
        Assert.That(npcs.LastSpawn.TargetPlayer, Is.EqualTo(target));
    }

    private sealed class RecordingBossHistory : IBossDamageHistory
    {
        public WorldId LastWorld { get; private set; }
        public ValueTask<BossDamageHistorySnapshot?> RecentAsync(WorldId worldId, CancellationToken cancellationToken = default)
        {
            LastWorld = worldId;
            return ValueTask.FromResult<BossDamageHistorySnapshot?>(new(worldId, []));
        }
    }

    private sealed class RecordingNpcs : IWorldNpcService, IWorldNpcCatalog
    {
        public string? LastActor { get; private set; }
        public NpcSpawnRequest? LastSpawn { get; private set; }

        public ValueTask<IReadOnlyList<NpcTypeDefinition>> FindTypesAsync(string query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<NpcTypeDefinition>>(query == "Blue Slime" ? [new(1, "Blue Slime")] : []);

        public ValueTask<IReadOnlyList<NpcSnapshot>> SnapshotAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<NpcSnapshot>>([
                Npc(worldId)
            ]);

        public ValueTask<NpcSnapshot?> CaptureAsync(
            NpcHandle handle,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<NpcSnapshot?>(Npc(handle.WorldId));

        public ValueTask<NpcOperationResult> SpawnAsync(
            NpcSpawnRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            LastSpawn = request;
            return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Applied, Npc(request.WorldId)));
        }

        public ValueTask<NpcOperationResult> TeleportAsync(
            NpcTeleportRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Applied, Npc(request.Expected.WorldId)));
        }

        public ValueTask<NpcOperationResult> DespawnAsync(
            NpcDespawnRequest request,
            CancellationToken cancellationToken = default)
        {
            LastActor = request.Actor;
            return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Applied, Npc(request.Expected.WorldId)));
        }

        private static NpcSnapshot Npc(WorldId worldId) => new(
            new NpcHandle(worldId, 5, 1, 9),
            1,
            "Blue Slime",
            new PlayerPosition(10, 20),
            new WorldVelocity(0, 0),
            25,
            25,
            false,
            false,
            false,
            0,
            DateTimeOffset.UtcNow);
    }

    private sealed class RecordingScenes : ISceneRuntime
    {
        public bool HasActiveOverlays => false;
        public string? LastOwner { get; private set; }
        public WorldId LastWorld { get; private set; }

        public ISceneLease CreateScene(WorldId worldId, string name, string owner)
        {
            LastWorld = worldId;
            LastOwner = owner;
            return new RecordingSceneLease();
        }

        public IReadOnlyList<SceneSnapshot> SnapshotScenes() => [];
        public void ReportFailure(SceneId sceneId, string? failure) { }

        public bool TryResolveTile(
            WorldId worldId,
            PlayerId observer,
            int tileX,
            int tileY,
            out SceneTile tile,
            out OverlayId overlayId)
        {
            tile = default;
            overlayId = default;
            return false;
        }
    }

    private sealed class RecordingSceneLease : ISceneLease
    {
        public SceneId Id { get; } = SceneId.New();
        public bool Disposed { get; private set; }
        public OverlayId AddOverlay(SceneOverlayDefinition definition) => OverlayId.New();
        public bool UpdateOverlay(OverlayId overlayId, SceneOverlayDefinition definition) => true;
        public bool RemoveOverlay(OverlayId overlayId) => true;
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingInventory(Func<CancellationToken, ValueTask<PlayerInventorySnapshot?>>? capture = null, WorldId? world = null) : IPlayerInventoryService
    {
        public ValueTask<InventoryMutationResult> RefillAsync(PlayerInventorySnapshot expected, bool all,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.Applied, expected));

        public int ExactWrites { get; private set; }

        public ValueTask<InventoryMutationResult> ReplaceSlotsAsync(PlayerInventorySnapshot expected, IReadOnlyList<InventorySlotReplacement> replacements, CancellationToken cancellationToken = default)
        {
            ExactWrites++;
            return ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.Applied));
        }

        public ValueTask<PlayerInventorySnapshot?> CaptureAsync(
            PlayerId playerId,
            CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main) =>
            capture?.Invoke(cancellationToken) ?? ValueTask.FromResult<PlayerInventorySnapshot?>(new PlayerInventorySnapshot(
                playerId,
                "player",
                3,
                [new InventoryItemSnapshot(0, 1, 1, 0, false, "Stone")],
                DateTimeOffset.UtcNow) { SessionId = PlayerSessionId.New(), WorldId = world ?? WorldId.Primary });

        public ValueTask<InventoryMutationResult> ReplaceSlotAsync(
            PlayerId playerId,
            long expectedRevision,
            InventorySlotReplacement replacement,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.Applied));
    }

    private static ServerPluginHostServices WorldEventHost(IWorldGameplayEvents events) =>
        new(new NullCommandRegistry(), new NullLogger()) { World = new(Events: events) };

    private sealed class NullCommandRegistry : ICommandRegistry
    {
        public IDisposable Register(ICommandHandler handler) => new NullRegistration();
    }

    private sealed class NullRegistration : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class NullLogger : IOperationsLogger
    {
        public void Log(
            OperationsLogLevel level,
            string source,
            string text,
            Exception? exception = null,
            string? correlationId = null) { }
    }
}
