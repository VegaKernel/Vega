using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Modules.Administration;
using Vega.Terraria.Worlds;
using Vega.Contracts.Threading;

namespace Vega.Runtime.Tests.Commands;

[TestFixture]
public sealed class WorldCommandTests
{
    [TestCase("day", true, 0)]
    [TestCase("noon", true, 27000)]
    [TestCase("night", false, 0)]
    [TestCase("midnight", false, 16200)]
    [TestCase("4:29", false, 32340)]
    [TestCase("04:30", true, 0)]
    public async Task TimeUsesWorldContextAndConvertsClockToPhase(string input, bool day, int ticks)
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new TimeCommand(world)]);
        var result = await dispatcher.DispatchAsync(Invocation("time", input));
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request, Is.EqualTo(new WorldEnvironmentMutationRequest(new WorldId("test"),
            new WorldEnvironmentPatch(IsDaytime: day, TimeTicks: ticks), "test-admin")));
    }

    [TestCase("wind", "NaN")]
    [TestCase("wind", "41")]
    [TestCase("time", "24:00")]
    public async Task InvalidValuesNeverReachWorld(string command, string value)
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new TimeCommand(world), new WindCommand(world)]);
        Assert.That((await dispatcher.DispatchAsync(Invocation(command, value))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(world.Request, Is.Null);
    }

    [Test]
    public async Task WindChecksPermissionAndAppliesFiniteSpeed()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WindCommand(world)]);
        var invocation = Invocation("wind", "-40");
        Assert.That((await dispatcher.DispatchAsync(invocation with { Principal = new Principal(false) })).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(world.Request, Is.Null);
        Assert.That((await dispatcher.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.WindSpeed, Is.EqualTo(-0.8f));
    }

    [Test]
    public async Task WorldEventUsageListsSelectorsAndRainHints()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldEventCommand(world)]);
        var empty = await dispatcher.DispatchAsync(Invocation("worldevent", "") with { Arguments = [] });
        Assert.That(empty.Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(empty.Messages!.Select(message => message.Key), Is.EqualTo(new[]
            { "worldevent.usage", "worldevent.valid_events", "worldevent.valid_invasions_event" }));
        Assert.That(empty.Messages![1].Arguments[0], Does.Contain("meteorshower"));
        Assert.That(empty.Messages![2].Arguments[0], Does.Contain("pumpkinmoon"));
        Assert.That(world.Request, Is.Null);
        var invalid = await dispatcher.DispatchAsync(Invocation("worldevent", "unknown"));
        Assert.That(invalid.Messages!.Single().Key, Is.EqualTo("worldevent.invalid_event"));
        var invasion = await dispatcher.DispatchAsync(Invocation("worldevent", "invasion") with { Arguments = ["invasion", "unknown"] });
        Assert.That(invasion.Messages!.Select(message => message.Key), Is.EqualTo(new[] { "worldevent.invasion_usage", "worldevent.valid_invasions" }));
        var rain = await dispatcher.DispatchAsync(Invocation("worldevent", "rain"));
        Assert.That(rain.Messages!.Select(message => message.Key), Is.EqualTo(new[]
            { "worldevent.announcement", "worldevent.rain_slime_hint", "worldevent.rain_coin_hint" }));
    }

    [Test]
    public async Task LegacyWorldEventSelectorsMapToCanonicalNativeActions()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldEventCommand(world)]);
        var call = Invocation("worldevent", "meteor");
        foreach (var (arguments, expected) in new (string[], NativeWorldEvent)[]
        {
            (["meteor"], NativeWorldEvent.Meteor), (["lanterns"], NativeWorldEvent.LanternNight),
            (["meteorshower"], NativeWorldEvent.MeteorShower), (["rain", "coin"], NativeWorldEvent.CoinRain),
            (["rain", "slime"], NativeWorldEvent.SlimeRain), (["invade", "goblins"], NativeWorldEvent.GoblinArmy)
        })
        {
            Assert.That((await dispatcher.DispatchAsync(call with { Arguments = arguments })).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(world.Request?.Patch.NativeEvent, Is.EqualTo(new NativeWorldEventChange(expected, true, Toggle: expected != NativeWorldEvent.Meteor)
                { EndCurrentInvasionIfActive = arguments[0] == "invade" }));
        }
        Assert.That((await dispatcher.DispatchAsync(call with { Arguments = ["meteor", "off"] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        foreach (var selector in new[] { "dropmeteor", "goblinarmy", "coinrain", "lanternnight" })
            Assert.That((await dispatcher.DispatchAsync(call with { Arguments = [selector] })).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
    }

    [TestCase("pumpkin", null, 1)]
    [TestCase("pumpkin", "12", 12)]
    [TestCase("pumpkin", "20", 20)]
    [TestCase("pumpkin", "21", null)]
    [TestCase("frost", "2147483647", null)]
    [TestCase("pumpkin", "0", null)]
    [TestCase("pumpkin", "+2", 2)]
    [TestCase("pirates", "2", 1)]
    public async Task InvasionSelectorAcceptsPositiveWavesOnlyForMoonEvents(string selector, string? wave, int? expectedWave)
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldEventCommand(world)]);
        var invocation = Invocation("worldevent", "invade") with
        {
            Arguments = wave is null ? ["INVADE", selector] : ["INVADE", selector, wave]
        };
        var result = await dispatcher.DispatchAsync(invocation);
        if (expectedWave is null)
        {
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
            Assert.That(world.Request, Is.Null);
            return;
        }
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.NativeEvent, Is.EqualTo(selector == "pirates" ? new NativeWorldEventChange(NativeWorldEvent.PirateInvasion, true, Toggle: true) { EndCurrentInvasionIfActive = true } : new NativeWorldEventChange(NativeWorldEvent.PumpkinMoon, true, Wave: expectedWave)
            { EndCurrentInvasionIfActive = true }));
    }

    [Test]
    public async Task WorldEventSelectsCorrectPhaseAndRequiresEventPermission()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldEventCommand(world), new WorldInfoCommand(world)]);
        var invocation = Invocation("worldevent", "bloodmoon");
        var result = await dispatcher.DispatchAsync(invocation);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.NativeEvent, Is.EqualTo(new NativeWorldEventChange(NativeWorldEvent.BloodMoon, true, Toggle: true)));
        Assert.That((await dispatcher.DispatchAsync(invocation with { Arguments = ["unknown"] })).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        var info = await dispatcher.DispatchAsync(Invocation("worldinfo", "") with { Arguments = [] });
        Assert.That(info.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(info.Messages, Has.Count.EqualTo(3));
    }

    [Test, NonParallelizable]
    public async Task ChatWorldEventsApplyToNativeClockAndBroadcastAfterAuthorization()
    {
        var previous = (global::Terraria.Main.dayTime, global::Terraria.Main.time, global::Terraria.Main.moonPhase,
            global::Terraria.Main.bloodMoon, global::Terraria.Main.eclipse, global::Terraria.Main.netMode);
        var previousInvasion = (global::Terraria.Main.invasionType, global::Terraria.Main.invasionSize, global::Terraria.Main.raining);
        var world = new TerrariaWorldEnvironmentService(new WorldThread(), new("test"));
        var commands = new CommandDispatcher([new WorldEventCommand(world)]);
        int worldPackets = 0;
        void Observe(object? sender, global::HookEvents.Terraria.NetMessage.SendDataEventArgs args)
        {
            if (args.msgType == global::Terraria.ID.MessageID.WorldData) worldPackets++;
            args.ContinueExecution = false;
        }
        global::HookEvents.Terraria.NetMessage.SendData += Observe;
        try
        {
            global::Terraria.Main.netMode = 2;
            global::Terraria.Main.dayTime = true;
            global::Terraria.Main.moonPhase = 5;
            global::Terraria.Main.bloodMoon = false;
            var moon = Invocation("worldevent", "fullmoon") with { Principal = new Grant("vega.world.events", "vega.world.time.fullmoon") };
            Assert.That((await commands.DispatchAsync(moon with { Arguments = ["bloodmoon"] })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
            Assert.That(worldPackets, Is.Zero);
            Assert.That((await commands.DispatchAsync(moon)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That((global::Terraria.Main.dayTime, global::Terraria.Main.time, global::Terraria.Main.moonPhase), Is.EqualTo((false, 0d, 0)));
            global::Terraria.Main.time = 6200;
            var blood = Invocation("worldevent", "bloodmoon") with { Principal = new Grant("vega.world.events", "vega.world.events.bloodmoon") };
            Assert.That((await commands.DispatchAsync(blood)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That((global::Terraria.Main.bloodMoon, global::Terraria.Main.time), Is.EqualTo((true, 0d)));
            Assert.That((await commands.DispatchAsync(blood)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(global::Terraria.Main.bloodMoon, Is.False);
            Assert.That(worldPackets, Is.EqualTo(3));
            global::Terraria.Main.invasionType = global::Terraria.ID.InvasionID.GoblinArmy;
            global::Terraria.Main.invasionSize = 100;
            var invasion = Invocation("worldevent", "invade") with { Arguments = ["invade", "pirates"] };
            var stopped = await commands.DispatchAsync(invasion);
            Assert.That(stopped.Messages!.Single().DefaultText, Is.EqualTo("{0} has ended the current invasion event."));
            Assert.That(global::Terraria.Main.invasionSize, Is.Zero);
            global::Terraria.Main.raining = true;
            var slime = await commands.DispatchAsync(invasion with { Arguments = ["rain", "slime"] });
            Assert.That(slime.ErrorCode, Is.EqualTo("world.event.slime_rain_conflict"));
        }
        finally
        {
            global::HookEvents.Terraria.NetMessage.SendData -= Observe;
            (global::Terraria.Main.invasionType, global::Terraria.Main.invasionSize, global::Terraria.Main.raining) = previousInvasion;
            (global::Terraria.Main.dayTime, global::Terraria.Main.time, global::Terraria.Main.moonPhase,
                global::Terraria.Main.bloodMoon, global::Terraria.Main.eclipse, global::Terraria.Main.netMode) = previous;
        }
    }

    private sealed class Grant(params string[] permissions) : ICommandPrincipal
    {
        public string Name => "player";
        public bool IsServer => false;
        public bool HasPermission(string permission) => permissions.Contains(permission);
    }

    private sealed class WorldThread : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) => throw new NotSupportedException();
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    [Test]
    public async Task SpawnSettingsAndModeUseNativeWorldPatchWithBoundedValues()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldSpawnSettingsCommand(world, true), new WorldSpawnSettingsCommand(world, false), new WorldModeCommand(world)]);
        Assert.That((await dispatcher.DispatchAsync(Invocation("spawnrate", "-1"))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(Invocation("maxspawns", "201"))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(Invocation("worldmode", "journey"))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(world.Request, Is.Null);
        Assert.That((await dispatcher.DispatchAsync(Invocation("spawnrate", "0"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.DefaultSpawnRate, Is.Zero);
        Assert.That((await dispatcher.DispatchAsync(Invocation("spawnrate", "default"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.DefaultSpawnRate, Is.EqualTo(600));
        Assert.That((await dispatcher.DispatchAsync(Invocation("spawnrate", "300"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.DefaultSpawnRate, Is.EqualTo(300));
        Assert.That((await dispatcher.DispatchAsync(Invocation("maxspawns", "20"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.DefaultMaxSpawns, Is.EqualTo(20));
        Assert.That((await dispatcher.DispatchAsync(Invocation("gamemode", "master"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.GameMode, Is.EqualTo(2));
    }

    [Test]
    public async Task SetWorldPointsUseTileCoordinatesAndSeparatePermission()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldPointCommand(world, new EmptyPlayers(), false), new WorldPointCommand(world, new EmptyPlayers(), true)]);
        var invocation = Invocation("setspawn", "100") with { Arguments = ["100", "200"] };
        Assert.That((await dispatcher.DispatchAsync(invocation with { Principal = new Principal(false) })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await dispatcher.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch, Is.EqualTo(new WorldEnvironmentPatch(Spawn: new(100, 200))));
        Assert.That((await dispatcher.DispatchAsync(invocation with { Name = "setdungeon" })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch, Is.EqualTo(new WorldEnvironmentPatch(Dungeon: new(100, 200))));
    }

    [Test]
    public async Task NativeEventsAndSeasonOverridesAreExplicitOperations()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new WorldEventCommand(world), new ForceSeasonCommand(world, true), new ForceSeasonCommand(world, false), new ClearAnglerCommand(world)]);
        var invasionOff = Invocation("worldevent", "invasion");
        Assert.That((await dispatcher.DispatchAsync(invasionOff)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.NativeEvent, Is.EqualTo(new NativeWorldEventChange(NativeWorldEvent.CurrentInvasion, false)));
        Assert.That((await dispatcher.DispatchAsync(Invocation("worldevent", "sandstorm"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.NativeEvent, Is.EqualTo(new NativeWorldEventChange(NativeWorldEvent.Sandstorm, true, Toggle: true)));
        Assert.That((await dispatcher.DispatchAsync(Invocation("forcehalloween", "on"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.ForceHalloween, Is.True);
        Assert.That((await dispatcher.DispatchAsync(Invocation("forcexmas", "off"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.ForceChristmas, Is.False);
        Assert.That((await dispatcher.DispatchAsync(Invocation("clearangler", "") with { Arguments = [] })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.ClearAnglerCompletion, Is.True);
        Assert.That((await dispatcher.DispatchAsync(Invocation("clearangler", "Alice"))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch.ClearAnglerPlayer, Is.EqualTo("Alice"));
    }

    [Test]
    public async Task HardmodeUsesOneAuthorizedNativeToggle()
    {
        var world = new RecordingWorld();
        var dispatcher = new CommandDispatcher([new HardmodeCommand(world)]);
        var call = Invocation("hardmode", "") with { Arguments = [], Principal = new Grant("vega.world.hardmode") };
        Assert.That((await dispatcher.DispatchAsync(call with { Principal = new Grant() })).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(world.Request, Is.Null);
        Assert.That((await dispatcher.DispatchAsync(call)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(world.Request?.Patch, Is.EqualTo(new WorldEnvironmentPatch(ToggleHardmode: true)));
    }

    private sealed class EmptyPlayers : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [];
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) { player = null; return false; }
        public bool TryFindExact(string name, out PlayerSnapshot? player) { player = null; return false; }
    }

    private static CommandInvocation Invocation(string name, string argument) =>
        new(name, [argument], new Principal(true), new Output()) { WorldId = new("test") };

    private sealed class Principal(bool allowed) : ICommandPrincipal
    {
        public string Name => "test-admin";
        public bool IsServer => false;
        public bool HasPermission(string permission) => allowed;
    }

    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class RecordingWorld : IWorldEnvironmentService
    {
        public WorldEnvironmentMutationRequest? Request { get; private set; }
        public ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(WorldId worldId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<WorldEnvironmentSnapshot?>(new(worldId, 4200, 1200, 100, 100, true, 0, 0, false, false, false, 0, 0, false, DateTimeOffset.UtcNow));
        public ValueTask<WorldEnvironmentMutationResult> PatchAsync(WorldEnvironmentMutationRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return ValueTask.FromResult(new WorldEnvironmentMutationResult(WorldEnvironmentMutationStatus.Applied, CaptureAsync(request.WorldId, cancellationToken).Result));
        }
    }
}
