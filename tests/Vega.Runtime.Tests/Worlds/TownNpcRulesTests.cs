using NUnit.Framework;
using Terraria;
using Terraria.ID;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Hooking;
using Vega.Terraria.Worlds;
using Main = Terraria.Main;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture, NonParallelizable]
public sealed class TownNpcRulesTests
{
    [Test]
    public void PingNeedsExactlyTwoFiniteTileCoordinates()
    {
        byte[] data = [0, 2, 0, ..BitConverter.GetBytes(128.5f), ..BitConverter.GetBytes(100f)];
        Assert.That(NativeWorldGameplayRules.TryReadPing(data, 1, 10, out var destination), Is.True);
        Assert.That(destination.X, Is.EqualTo(2056f));
        Assert.That(destination.Y, Is.EqualTo(1600f));
        Assert.That(NativeWorldGameplayRules.TryReadPing(data, -1, 10, out _), Is.False);
        Assert.That(NativeWorldGameplayRules.TryReadPing(data, 1, 9, out _), Is.False);
        data[1] = 1;
        Assert.That(NativeWorldGameplayRules.TryReadPing(data, 1, 10, out _), Is.False);
        data[1] = 2;
        BitConverter.GetBytes(float.NaN).CopyTo(data, 3);
        Assert.That(NativeWorldGameplayRules.TryReadPing(data, 1, 10, out _), Is.False);
    }

    [Test]
    public void ScopedRulesSurviveOtherCommandEdits()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"primary":{"sealDressers":true,"townNpcs":{"freeze":true,"godMode":true},
                  "personalNpcLoot":{"excludedNpcIds":[48],"lootGroups":[
                    {"dropChance":0.5,"items":[11,12]},{"dropChance":0.5,"items":[11,12]}]}}}
                """);
            WorldGameplayRules.SaveTownNpcs(path, WorldId.Primary, new(false, true));
            WorldGameplayRules.SavePrimaryBuildProtection(path, new(false, true, 100));
            var primary = WorldGameplayRules.Load(path, WorldId.Primary);
            Assert.That(primary.SealDressers, Is.True);
            Assert.That(primary.TownNpcs, Is.EqualTo(new TownNpcSettings(false, true)));
            Assert.That(primary.PersonalNpcLoot!.LootGroups, Has.Length.EqualTo(2));
            Assert.That(WorldGameplayRules.Load(path, new("other")), Is.EqualTo(new WorldGameplayRules()));
            File.WriteAllText(path, """{"primary":{"personalNpcLoot":{"lootGroups":[{"dropChance":101,"items":[11]}]}}}""");
            Assert.Throws<InvalidDataException>(() => WorldGameplayRules.Load(path, WorldId.Primary));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void PersonalLootExcludesStatuesFriendsHarmlessAndExcludedNpcTypes()
    {
        var rules = new PersonalNpcLoot { ExcludedNpcIds = [NPCID.Bee, -57] };
        rules.Validate();
        var npc = new NPC { active = true, type = NPCID.Zombie, damage = 20 };
        Assert.That(rules.Eligible(npc), Is.True);
        npc.SpawnedFromStatue = true;
        Assert.That(rules.Eligible(npc), Is.False);
        npc.SpawnedFromStatue = false;
        npc.friendly = true;
        Assert.That(rules.Eligible(npc), Is.False);
        npc.friendly = false;
        npc.damage = 0;
        Assert.That(rules.Eligible(npc), Is.False);
        npc.damage = 20;
        npc.netID = -57;
        Assert.That(rules.Eligible(npc), Is.False);
        npc.netID = 0;
        npc.type = NPCID.Bee;
        Assert.That(rules.Eligible(npc), Is.False);
        Assert.Throws<InvalidDataException>(() => new PersonalNpcLoot { LootGroups = [new(1, [0])] }.Validate());
    }

    [Test]
    public void TownProtectionRestoresTheSameGenerationAndPreservesGravity()
    {
        var old = Main.npc[7];
        try
        {
            var npc = Main.npc[7] = new NPC { active = true, type = NPCID.Guide, townNPC = true, whoAmI = 7,
                lifeMax = 250, life = 42, knockBackResist = .5f, takenDamageMultiplier = .75f,
                position = new(32, 32), velocity = new(3, 4) };
            var control = new TownNpcControl(new Inline(), new(true, true));
            Assert.That(control.Update(npc), Is.True);
            Assert.That(npc.velocity.X, Is.Zero);
            Assert.That(npc.velocity.Y, Is.EqualTo(4));
            Assert.That(npc.immortal && npc.lavaImmune && npc.dontTakeDamage, Is.True);
            Assert.That(npc.life, Is.EqualTo(250));
            npc.netUpdate = false;
            Assert.That(control.Update(npc), Is.True);
            Assert.That(npc.netUpdate, Is.False);
            control.Apply(new(false, false));
            Assert.That(npc.dontTakeDamage || npc.immortal || npc.lavaImmune, Is.False);
            Assert.That(npc.knockBackResist, Is.EqualTo(.5f));
            Assert.That(npc.takenDamageMultiplier, Is.EqualTo(.75f));
            control.Apply(new(true, true));
            npc = Main.npc[7] = new NPC { active = true, type = NPCID.Guide, townNPC = true, whoAmI = 7,
                position = new(32, 32), knockBackResist = .9f };
            control.Apply(new(false, false));
            Assert.That(npc.knockBackResist, Is.EqualTo(.9f));
            npc.townNPC = false;
            Assert.That(control.Update(npc), Is.False);
        }
        finally { Main.npc[7] = old; }
    }

    private sealed class Inline : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => step();
    }
}
