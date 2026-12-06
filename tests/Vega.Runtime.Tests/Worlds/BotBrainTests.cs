using NUnit.Framework;
using Vega.Contracts.Worlds;
using Vega.Modules.Bots;

namespace Vega.Runtime.Tests.Worlds;

public sealed class BotBrainTests
{
    [Test]
    public void GuardReturnsToExactAnchorBeforeAttacking()
    {
        var observation = new BotObservation(WorldBotMode.Guard, false, false, true, true, true, false, false);
        Assert.That(BotBrain.Decide(observation, BotAction.Attack), Is.EqualTo(BotAction.Return));
        Assert.That(BotBrain.Decide(observation with { TargetTooFar = false }, BotAction.Return), Is.EqualTo(BotAction.Attack));
        Assert.That(BotBrain.Decide(observation with { Dead = true }, BotAction.Attack), Is.EqualTo(BotAction.Idle));
    }

    [Test]
    public void MiningFinishesExistingWorkBeforeCollectingAndHealsFirst()
    {
        var observation = new BotObservation(WorldBotMode.Mine, false, false, false, false, false, true, true);
        Assert.That(BotBrain.Decide(observation, BotAction.Idle), Is.EqualTo(BotAction.Collect));
        Assert.That(BotBrain.Decide(observation, BotAction.Mine), Is.EqualTo(BotAction.Mine));
        Assert.That(BotBrain.Decide(observation with { HasOre = false }, BotAction.Mine), Is.EqualTo(BotAction.Collect));
        Assert.That(BotBrain.Decide(observation with { CanHeal = true }, BotAction.Mine), Is.EqualTo(BotAction.Heal));
    }
    [Test]
    public void DuelNeedsAnExactLiveOpponentAndPrioritizesSelfCare()
    {
        var observation = new BotObservation(WorldBotMode.Duel, false, false, true, false, true, false, false);
        Assert.That(BotBrain.Decide(observation, BotAction.Idle), Is.EqualTo(BotAction.Attack));
        Assert.That(BotBrain.Decide(observation with { HasTarget = false }, BotAction.Attack), Is.EqualTo(BotAction.Idle));
        Assert.That(BotBrain.Decide(observation with { CanHeal = true }, BotAction.Attack), Is.EqualTo(BotAction.Heal));
    }
}
