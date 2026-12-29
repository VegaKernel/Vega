using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Items;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Modules.Administration;

namespace Vega.Runtime.Tests.Commands;

[TestFixture]
public sealed class AdministrationGameplayCommandTests
{
    private static readonly WorldId World = new("test");

    [Test]
    public async Task WipeCannotBeRequestedFromAnotherWorldOrRetiredPlayerSession()
    {
        var fixture = new Fixture();
        using var module = new Vega.Modules.Wipe.WipeModule(null!, null!, (_, _) => throw new InvalidOperationException(), World, fixture);
        var command = new Vega.Modules.Wipe.WipeCommand(module);
        var request = fixture.Command("wipe", []);
        Assert.That((await command.ExecuteAsync(request with { WorldId = new("other") }, default)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await command.ExecuteAsync(request with { Principal = new Principal(fixture.Alice with { SessionId = PlayerSessionId.New() }) }, default)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await command.ExecuteAsync(request, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    [Test]
    public async Task NamedPrefixAndLegacyClearSelectorReuseExistingOperations()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new ItemCommand(fixture, fixture, resolvePrefix: name => name == "Legendary" ? 81 : null),
            new ClearCommand(fixture, fixture, fixture)]);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("i", ["Sword", "1", "Legendary"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("item:Alice:Sword:1:81"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("i", ["Sword", "1", "unknown"]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("clear", ["proj"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Removal?.Projectiles, Is.EqualTo(new[] { new WorldProjectileCleanupHandle(2, 20) }));
    }

    [Test]
    public async Task ClearUsesCurrentSessionOrWorldSpawnAndIncludesTheRadiusBoundary()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new ClearCommand(fixture, fixture, fixture)]);
        var command = fixture.Command("clear", ["i"]);
        Assert.That((await dispatcher.DispatchAsync(command)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Removal!.Items.Select(i => i.Slot), Is.EqualTo(new[] { 1, 2 }));
        await dispatcher.DispatchAsync(fixture.Command("clear", ["items", "1"]));
        Assert.That(fixture.Removal!.Items.Select(i => i.Slot), Is.EqualTo(new[] { 1 }));
        await dispatcher.DispatchAsync(command with { Principal = new Principal(fixture.Alice, server: true) });
        Assert.That(fixture.Removal!.Items.Select(i => i.Slot), Is.EqualTo(new[] { 4 }));
        foreach (var invalid in new[] { "0", "-1", "x" })
            Assert.That((await dispatcher.DispatchAsync(fixture.Command("clear", ["i", invalid]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(command with { Principal = new Principal(fixture.Alice with { SessionId = PlayerSessionId.New() }) })).Status,
            Is.EqualTo(CommandExecutionStatus.Failed));
        await dispatcher.DispatchAsync(fixture.Command("clear", ["p", "1", "all"]));
        Assert.That(fixture.Removal!.Projectiles.Select(p => p.Slot), Is.EqualTo(new[] { 1, 2 }));
        await dispatcher.DispatchAsync(fixture.Command("clear", ["n"]));
        Assert.That(fixture.Despawned, Is.EqualTo(new[] { 2, 3, 4 }));
    }

    [Test]
    public async Task ItemHealAndBuffUseSessionBoundTargetsAndValidatedArguments()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new ItemCommand(fixture, fixture), new ItemCommand(fixture, fixture, true),
            new HealCommand(fixture, fixture), new BuffCommand(fixture, fixture), new BuffCommand(fixture, fixture, true)]);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("i", ["Torch", "20", "0"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("item:Alice:Torch:20:0"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("give", ["Torch", "OtherWorld"]))).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("give", ["Torch", "Bob", "0"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("i", ["Blue", "Torch", "20"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("item:Alice:Blue Torch:20:0"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("give", ["Torch", "Bob", "4"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("item:Bob:Torch:4:0"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("heal", ["Bob", "100"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("heal:Bob:100"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("buffplayer", ["Bob", "Regeneration", "60"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Last, Is.EqualTo("buff:Bob:Regeneration:60"));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("buff", ["Regeneration", "3601"]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
    }

    [TestCase("item")]
    [TestCase("give")]
    public async Task AmbiguousItemNamesListNativeNamesAndIdsWithoutDelivery(string command)
    {
        var fixture = new Fixture
        {
            ItemDeliveryFailure = PlayerOperationResult.Failed("item.not_unique") with
            {
                MatchingItems = [(1, "Blue Torch"), (2, "Blue Flame Torch")]
            }
        };
        var dispatcher = new CommandDispatcher([new ItemCommand(fixture, fixture), new ItemCommand(fixture, fixture, true)]);
        var result = await dispatcher.DispatchAsync(fixture.Command(command, command == "item" ? ["Blue", "Tor"] : ["Blue Tor", "Bob"]));
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(result.Messages!.Select(message => message.Key), Is.EqualTo(new[] { "item.matches_heading", "item.matches_line", "item.matches_hint" }));
        Assert.That(result.Messages![1].Arguments.Single(), Is.EqualTo("Blue Torch(1), Blue Flame Torch(2)"));
        Assert.That(fixture.Last, Is.Null);
    }

    [Test]
    public async Task BannedItemDeliveryReportsTheRecipientRestriction()
    {
        var fixture = new Fixture { ItemDeliveryFailure = PlayerOperationResult.Failed("restriction.item_give") };
        var dispatcher = new CommandDispatcher([new ItemCommand(fixture, fixture, true)]);
        var result = await dispatcher.DispatchAsync(fixture.Command("give", ["Torch", "Bob"]));
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(result.Messages!.Single().Key, Is.EqualTo("item.recipient_banned"));
        Assert.That(result.Messages!.Single().Arguments.Single(), Is.EqualTo("Bob"));
    }

    [Test]
    public async Task BroadItemSearchIsBoundedAndMissingItemIsNotReportedAsAmbiguous()
    {
        var fixture = new Fixture
        {
            ItemDeliveryFailure = PlayerOperationResult.Failed("item.not_unique") with
            {
                MatchingItems = Enumerable.Range(1, 100).Select(id => (id, $"Torch {id}")).ToArray()
            }
        };
        var dispatcher = new CommandDispatcher([new ItemCommand(fixture, fixture)]);
        var result = await dispatcher.DispatchAsync(fixture.Command("item", ["Torch"]));
        var lines = result.Messages!.Where(message => message.Key == "item.matches_line").Select(message => (string)message.Arguments.Single()!).ToArray();
        Assert.That(lines.All(line => line.Length <= 80), Is.True);
        Assert.That(string.Join(", ", lines), Does.Contain("Torch 40(40)").And.Not.Contain("Torch 41(41)"));
        Assert.That(result.Messages!.Single(message => message.Key == "item.matches_more").Arguments.Single(), Is.EqualTo(60));
        fixture.ItemDeliveryFailure = PlayerOperationResult.Failed("item.invalid_type");
        result = await dispatcher.DispatchAsync(fixture.Command("item", ["unknown"]));
        Assert.That(result.Messages!.Single().Key, Is.EqualTo("item.invalid_type"));
        Assert.That(fixture.Last, Is.Null);
    }

    [Test]
    public void NativeItemMatcherPrefersExactThenUniquePrefixAndIncludesSubstringAlternatives()
    {
        (int Id, string Name)[] catalog = [(1, "Torch"), (2, "Blue Torch"), (3, "Torch Stand"), (4, "Red Torch"), (5, "Candle")];
        Assert.That(Vega.Terraria.Players.TerrariaPlayerBoundary.FindItemMatches(catalog, "torch").Select(match => match.Id), Is.EqualTo(new[] { 1 }));
        Assert.That(Vega.Terraria.Players.TerrariaPlayerBoundary.FindItemMatches(catalog, "blue").Select(match => match.Id), Is.EqualTo(new[] { 2 }));
        Assert.That(Vega.Terraria.Players.TerrariaPlayerBoundary.FindItemMatches(catalog, "tor").Select(match => match.Id), Is.EqualTo(new[] { 1, 3, 2, 4 }));
        Assert.That(Vega.Terraria.Players.TerrariaPlayerBoundary.FindItemMatches(catalog, "and").Select(match => match.Id), Is.EqualTo(new[] { 3, 5 }));
        Assert.That(Vega.Terraria.Players.TerrariaPlayerBoundary.FindItemMatches(catalog, "missing"), Is.Empty);
    }

    [Test]
    public async Task SpawnCountAndClearAreBoundedAndScopedToCurrentWorld()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new SpawnMobCommand(fixture, fixture, fixture), new ClearCommand(fixture, fixture, fixture),
            new BroadcastCommand(fixture, fixture)]);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sm", ["Slime", "21"]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sm", ["Slime", "3"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Spawns, Has.Count.EqualTo(3));
        Assert.That(fixture.Spawns.All(s => s.WorldId == World && s.Type == 1), Is.True);
        Assert.That(fixture.Spawns.All(s => s.TargetPlayer?.SessionId == fixture.Alice.SessionId && !s.Boss), Is.True);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("clear", ["projectile"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Removal?.Projectiles, Is.EqualTo(new[] { new WorldProjectileCleanupHandle(2, 20) }));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("broadcast", ["Hello"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Messages, Is.EquivalentTo(new[] { new PlayerId(1), new PlayerId(2) }));
    }

    [Test]
    public async Task SpawnAllBossesUsesTheTShockRootListAndBoundedCount()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new SpawnMobCommand(fixture, fixture, fixture, boss: true)]);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sb", ["all"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Spawns.Select(s => s.Type), Is.EqualTo(new[] { 4, 13, 35, 50, 125, 126, 127, 134, 222, 245, 262, 266, 370, 398, 439, 636, 657 }));
        Assert.That(fixture.Spawns.All(s => s.TargetPlayer?.SessionId == fixture.Alice.SessionId && s.WorldId == World), Is.True);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sb", ["*", "6"]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
    }

    [Test]
    public async Task BossAndNpcAdministrationAreScopedAndButcherUsesOnePermission()
    {
        var fixture = new Fixture();
        var dispatcher = new CommandDispatcher([new SpawnMobCommand(fixture, fixture, fixture, boss: true),
            new ButcherCommand(fixture, fixture), new RenameNpcCommand(fixture, fixture)]);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sb", ["Slime"]))).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sb", ["eye", "6"]))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(fixture.Spawns, Is.Empty);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("sb", ["eye"]))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Spawns.Single(), Is.EqualTo(new NpcSpawnRequest(World, 4, fixture.Alice.Position, "Alice", 1)
            { TargetPlayer = fixture.Alice, Boss = true }));
        var stale = fixture.Command("sb", ["eye"]) with { Principal = new Principal(fixture.Alice with { SessionId = PlayerSessionId.New() }) };
        Assert.That((await dispatcher.DispatchAsync(stale)).Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(fixture.Spawns, Has.Count.EqualTo(1));

        Assert.That((await dispatcher.DispatchAsync(fixture.Command("butcher", []))).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Butchered, Is.EqualTo(new NpcButcherRequest(World, null, true, "Alice")));
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("butcher", []) with { Principal = new Principal(fixture.Alice, false) })).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(fixture.Butchered, Is.EqualTo(new NpcButcherRequest(World, null, true, "Alice")));
        var bossButcher = fixture.Command("butcher", ["4"]);
        Assert.That((await dispatcher.DispatchAsync(bossButcher with { Principal = new Principal(fixture.Alice, false) })).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await dispatcher.DispatchAsync(bossButcher)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Butchered, Is.EqualTo(new NpcButcherRequest(World, 4, true, "Alice")));

        Assert.That((await dispatcher.DispatchAsync(fixture.Command("renamenpc", ["Guide", new string('x', 201)]))).Status,
            Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(fixture.Renamed, Is.Null);
        Assert.That((await dispatcher.DispatchAsync(fixture.Command("renamenpc", ["Guide", "Test Guide"]))).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Renamed, Is.EqualTo(new NpcRenameRequest(World, 22, "Test Guide", "Alice")));
    }

    private sealed class Fixture : IPlayerDirectory, IPlayerItemDelivery, IPlayerVitalOperations, IWorldNpcCatalog,
        IWorldNpcService, IWorldEntityMaintenance, IGameThreadDispatcher, IPlayerMessenger
    {
        private readonly PlayerSnapshot alice = Player(1, "Alice", World);
        private readonly PlayerSnapshot bob = Player(2, "Bob", World);
        private readonly PlayerSnapshot other = Player(3, "OtherWorld", new("other"));
        public PlayerSnapshot Alice => alice;
        public string? Last { get; private set; }
        public PlayerOperationResult? ItemDeliveryFailure { get; set; }
        public List<NpcSpawnRequest> Spawns { get; } = [];
        public NpcButcherRequest? Butchered { get; private set; }
        public NpcRenameRequest? Renamed { get; private set; }
        public WorldEntityRemovalRequest? Removal { get; private set; }
        public List<PlayerId> Messages { get; } = [];
        public CommandInvocation Command(string name, string[] args) => new(name, args, new Principal(alice), new Output()) { WorldId = World };
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => [alice, bob, other];
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) => (player = SnapshotOnlinePlayers().FirstOrDefault(p => p.Id == id)) is not null;
        public bool TryFindExact(string name, out PlayerSnapshot? player) => (player = SnapshotOnlinePlayers().FirstOrDefault(p => p.Name == name)) is not null;
        public ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot player, string item, int stack, int prefix, CancellationToken cancellationToken = default)
        {
            if (ItemDeliveryFailure is { } failure) return ValueTask.FromResult(failure);
            Last = $"item:{player.Name}:{item}:{stack}:{prefix}";
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
        public ValueTask<PlayerOperationResult> HealAsync(PlayerSnapshot player, int amount, CancellationToken cancellationToken = default)
        { Last = $"heal:{player.Name}:{amount}"; return ValueTask.FromResult(PlayerOperationResult.Applied()); }
        public ValueTask<PlayerOperationResult> BuffAsync(PlayerSnapshot player, string buff, int seconds, CancellationToken cancellationToken = default)
        { Last = $"buff:{player.Name}:{buff}:{seconds}"; return ValueTask.FromResult(PlayerOperationResult.Applied()); }
        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerId id, string message, CancellationToken cancellationToken = default)
        { Messages.Add(id); return ValueTask.FromResult(PlayerOperationResult.Applied()); }
        public ValueTask<IReadOnlyList<NpcTypeDefinition>> FindTypesAsync(string query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<NpcTypeDefinition>>(query switch
            {
                "4" => [new(4, "Eye of Cthulhu", true)],
                "Guide" => [new(22, "Guide")],
                "Slime" => [new(1, "Slime")],
                _ => []
            });
        public ValueTask<NpcOperationResult> SpawnAsync(NpcSpawnRequest request, CancellationToken cancellationToken = default)
        { Spawns.Add(request); return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Applied)); }
        public ValueTask<IReadOnlyList<NpcSnapshot>> SnapshotAsync(WorldId worldId, CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<NpcSnapshot>>(
            [Npc(1, 2401), Npc(2, 2400), Npc(3, 1600) with { Friendly = true, TownNpc = true }, Npc(4, 1600) with { Boss = true }]);
        private static NpcSnapshot Npc(int slot, int x) => new(new(World, slot, 1, 1), 1, "Slime", new(x, 1600),
            default, 10, 10, false, false, false, 0, DateTimeOffset.UtcNow);
        public List<int> Despawned { get; } = [];
        public ValueTask<NpcSnapshot?> CaptureAsync(NpcHandle handle, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<NpcOperationResult> TeleportAsync(NpcTeleportRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<NpcOperationResult> DespawnAsync(NpcDespawnRequest request, CancellationToken cancellationToken = default)
        { Despawned.Add(request.Expected.Slot); return ValueTask.FromResult(new NpcOperationResult(NpcOperationStatus.Applied)); }
        public ValueTask<NpcBatchOperationResult> ButcherAsync(NpcButcherRequest request, CancellationToken cancellationToken = default)
        { Butchered = request; return ValueTask.FromResult(new NpcBatchOperationResult(NpcOperationStatus.Applied, 1)); }
        public ValueTask<NpcBatchOperationResult> RenameAsync(NpcRenameRequest request, CancellationToken cancellationToken = default)
        { Renamed = request; return ValueTask.FromResult(new NpcBatchOperationResult(NpcOperationStatus.Applied, 1)); }
        public PlayerPosition? GetOrigin(WorldId worldId, (PlayerId Id, PlayerSessionId Session)? player) =>
            player is null ? new(3200, 3200) : player == (alice.Id, alice.SessionId!.Value) ? alice.Position : null;
        public WorldEntityCleanupSnapshot Snapshot(WorldId worldId) => new(worldId,
            [new(new(1, 10), new(1616, 1600)), new(new(2, 20), new(2400, 1600)), new(new(3, 30), new(2401, 1600)), new(new(4, 40), new(3200, 3200)), new(new(5, 50), new(2250, 2250))],
            [new(new(1, 10), true, false, alice.Position), new(new(2, 20), false, false, alice.Position)], DateTimeOffset.UtcNow);
        public WorldEntityRemovalResult Remove(WorldEntityRemovalRequest request)
        { Removal = request; return new(0, request.Projectiles.Count, 0, 0); }
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) { step(); return true; }
    }

    private static PlayerSnapshot Player(int id, string name, WorldId world) => new(new(id), name, false, 100, 100, 20, 20, new(1600, 1600), false, 0)
        { SessionId = PlayerSessionId.New(), WorldId = world };
    private sealed class Principal(PlayerSnapshot player, bool butcherPermission = true, bool server = false) : IPlayerCommandPrincipal
    {
        public string Name => player.Name; public bool IsServer => server; public string CultureSubjectId => Name;
        public PlayerId PlayerId => player.Id; public PlayerSessionId? SessionId => player.SessionId;
        public string PlayerName => player.Name; public string? AccountName => null;
        public bool HasPermission(string permission) => permission != "vega.world.butcher.boss" &&
            (permission != "vega.world.butcher" || butcherPermission);
    }
    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
