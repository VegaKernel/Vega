using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Hooking;
using Vega.Terraria.Players;
using Vega.Terraria.Threading;
using Vega.Terraria.Worlds;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture]
public sealed class WorldCommandAndPvpTests
{
    [TestCase("/рУдЗ", "help", "", false)]
    [TestCase(".к1", "region", "set|1", true)]
    [TestCase("/R1 \"два слова\"", "region", "set|1|два слова", false)]
    [TestCase("/лшсл \"Имя игрока\" test", "kick", "Имя игрока|test", false)]
    [TestCase("/help", "help", "", false)]
    [TestCase(".цфкз сфму", "warp", "cave", true)]
    [TestCase(".цфкз сфму ЫЗФЦТ", "warp", "cave|SPAWN", true)]
    [TestCase(".рщгыу куышяу кшпре 3", "house", "resize|right|3", true)]
    [TestCase(".к1 Фдшсу", "region", "set|1|Alice", true)]
    [TestCase(".цфкз ЭИуфср РщгыуЭ", "warp", "Beach House", true)]
    [TestCase(".warp сфму", "warp", "сфму", true)]
    [TestCase("/цфкз сфму", "warp", "сфму", false)]
    public void CorrectRussianDotCommandsBeforeParsingAndAliasExpansion(string source, string name, string arguments, bool silent)
    {
        var shortcuts = new PlayerCommandNames(new WorldGameplayRules
        {
            FixRussianCommandLayout = true,
            CommandAliases = new() { ["r1"] = "region set 1" }
        });
        Assert.That(CommandTextParser.TryParse(shortcuts.NormalizeInput(source), out var command), Is.True);
        var actual = shortcuts.Resolve(command, new Dispatcher());
        Assert.That(actual.Name, Is.EqualTo(name));
        Assert.That(string.Join('|', actual.Arguments), Is.EqualTo(arguments));
        Assert.That(actual.Silent, Is.EqualTo(silent));
    }

    [Test]
    public void NeverShadowRegisteredCommandsOrChainAliases()
    {
        var rules = new WorldGameplayRules { CommandAliases = new() { ["help"] = "kick" } };
        var resolver = new PlayerCommandNames(rules);
        Assert.That(resolver.NormalizeInput(".цфкз сфму"), Is.EqualTo(".цфкз сфму"));
        var enabled = new PlayerCommandNames(new WorldGameplayRules { FixRussianCommandLayout = true });
        foreach (string text in new[] { " .цфкз сфму", ".warp дом", "текст", ".", "" })
            Assert.That(enabled.NormalizeInput(text), Is.SameAs(text));
        var input = new ParsedCommandText("help", ["Alice"], false);
        Assert.That(resolver.Resolve(input, new Dispatcher()), Is.EqualTo(input));
        Assert.Throws<InvalidDataException>(() => PlayerCommandNames.ParseAliases(new() { ["r1"] = "r2", ["r2"] = "help" }));
        Assert.Throws<InvalidDataException>(() => PlayerCommandNames.ParseAliases(new() { ["r1"] = "help", ["R1"] = "kick" }));
        Assert.Throws<InvalidDataException>(() => PlayerCommandNames.ParseAliases(new() { ["r1"] = "help\nkick" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void JourneyCompatibilityPreservesAllOtherPlayerInfoFields(bool journeyWorld)
    {
        foreach (var difficulty in new[] { PlayerDifficultyFlags.None, PlayerDifficultyFlags.Mediumcore,
                     PlayerDifficultyFlags.Hardcore, PlayerDifficultyFlags.Creative })
        {
            using var buffer = new MemoryStream();
            new PlayerInfo
            {
                Name = "Ёжик 🦔", PlayerId = 7, DifficultyFlags = difficulty | PlayerDifficultyFlags.ExtraAccessory,
                TorchAndCartFlags = (PlayerTorchAndCartFlags)9, ConsumableUnlockFlags = (PlayerConsumableUnlockFlags)65
            }.ToStream(buffer, includeHeader: false);
            var bytes = buffer.ToArray();
            var expected = bytes.ToArray();
            if (journeyWorld) expected[^3] |= 8;
            else expected[^3] &= 0xf7;
            Assert.That(NativeWorldGameplayRules.TryMatchJourneyMode(bytes, journeyWorld), Is.True);
            Assert.That(bytes, Is.EqualTo(expected));
            var truncated = bytes[..^1];
            Assert.That(NativeWorldGameplayRules.TryMatchJourneyMode(truncated, !journeyWorld), Is.False);
            Assert.That(truncated, Is.EqualTo(expected[..^1]));
        }
    }

    [Test]
    public void TombstoneFilterOnlyTargetsTheElevenGraveProjectiles()
    {
        Assert.That(Enumerable.Range(0, 2048).Where(NativeWorldGameplayRules.IsTombstone),
            Is.EqualTo(new[] { 43, 201, 202, 203, 204, 205, 527, 528, 529, 530, 531 }));
    }

    [Test]
    public void RulesAreWorldLocalAndSurviveProtectionChanges()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """{"primary":{"forceSoftcore":true,"supportJourneyClients":true,"disableTombstones":true,"commandAliases":{"ci":"clear item 30000"},"pvpRestrictions":{"weapons":[{"type":7,"allowedPrefix":50}]}}}""");
            WorldGameplayRules.SavePrimaryBuildProtection(file, new(false, true, 200));
            var rules = WorldGameplayRules.Load(file, WorldId.Primary);
            Assert.That(rules.CommandAliases!["ci"], Is.EqualTo("clear item 30000"));
            Assert.That(rules.PvpRestrictions!.Weapons.Single().AllowedPrefix, Is.EqualTo(50));
            Assert.That(rules.ForceSoftcore, Is.True);
            Assert.That(rules.SupportJourneyClients, Is.True);
            Assert.That(WorldGameplayRules.Load(file, new WorldId("arena")).SupportJourneyClients, Is.False);
            Assert.That(rules.DisableTombstones, Is.True);
            Assert.That(WorldGameplayRules.Load(file, new WorldId("arena")).DisableTombstones, Is.False);
            Assert.That(WorldGameplayRules.Load(file, new WorldId("arena")), Is.EqualTo(new WorldGameplayRules()));
            File.WriteAllText(file, """{"primary":{"pvpMode":"Always","pvpRestrictions":{"blockPortals":true}}}""");
            Assert.Throws<InvalidDataException>(() => WorldGameplayRules.Load(file, WorldId.Primary));
            File.WriteAllText(file, """{"primary":{"pvpRestrictions":{"weapons":[{"type":1},{"type":1}]}}}""");
            Assert.Throws<InvalidDataException>(() => WorldGameplayRules.Load(file, WorldId.Primary));
        }
        finally { File.Delete(file); }
    }

    [Test]
    public void PrefixExceptionsAndSeparateUseAndDamagePolicies()
    {
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        using var players = new TerrariaPlayerBoundary(dispatcher);
        var policy = new NativePvpRestrictions(new()
        {
            Weapons = [new(7, 50), new(8, 0, true), new(9, 13, true)],
            Projectiles = [new(21), new(22, true)],
            BlockPortals = true
        }, players, new Authorization());
        Assert.That(policy.BlocksWeapon(7, 50, false), Is.False);
        Assert.That(policy.BlocksWeapon(7, 51, false), Is.True);
        Assert.That(policy.BlocksWeapon(7, 51, true), Is.False);
        Assert.That(policy.BlocksWeapon(8, 0, true), Is.True);
        Assert.That(policy.BlocksWeapon(9, 13, true), Is.False);
        Assert.That(policy.BlocksWeapon(9, 0, true), Is.True);
        Assert.That(policy.BlocksProjectile(21, false), Is.True);
        Assert.That(policy.BlocksProjectile(21, true), Is.False);
        Assert.That(policy.BlocksProjectile(22, true), Is.True);
        Assert.That(policy.BlocksProjectile(601, true), Is.True);
        Assert.That(policy.BlocksProjectile(602, true), Is.True);
        Assert.That(policy.BlocksProjectile(600, true), Is.False);
    }

    [Test]
    public void BlockingPlayerTeleportsInPvpStillAllowsAcknowledgements()
    {
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        using var players = new TerrariaPlayerBoundary(dispatcher);
        var policy = new NativePvpRestrictions(new() { BlockTeleport = true }, players, new Authorization());
        var player = new global::Terraria.Player { hostile = true, active = true, whoAmI = 1 };
        var buffer = new global::Terraria.MessageBuffer { whoAmI = 1 };
        using var wire = new MemoryStream(buffer.readBuffer);
        new Teleport { TargetId = 1, Operation = TeleportOperation.Acknowledge }.ToStream(wire);
        byte id = buffer.readBuffer[2];
        int start = 2, offset = 3, length = (int)wire.Position - 2, type = id;
        void Check(object? sender, TerrariaRuntime.Hooks.MessageBuffer.GetDataEventArgs args) =>
            policy.Check(args, (PacketTypes)args.PacketId, 1, player);
        TerrariaRuntime.Hooks.MessageBuffer.GetData += Check;
        try
        {
            Assert.That(TerrariaRuntime.Hooks.MessageBuffer.InvokeGetData(buffer, ref id, ref offset, ref start,
                ref length, ref type, global::Terraria.ID.MessageID.Count), Is.True);
            Assert.That(player.hostile, Is.True);
        }
        finally { TerrariaRuntime.Hooks.MessageBuffer.GetData -= Check; }
    }

    private sealed class Dispatcher : ICommandDispatcher
    {
        public bool CanDispatch(string name) => name == "help";
        public ValueTask<CommandExecutionResult> DispatchAsync(CommandInvocation invocation,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class Authorization : IPlayerAuthorizationService
    {
        public bool HasPermission(PlayerId playerId, string permission) => false;
    }
}
