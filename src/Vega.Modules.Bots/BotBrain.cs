using Vega.Contracts.Worlds;

namespace Vega.Modules.Bots;

public enum BotAction { Idle, Return, Attack, Collect, Mine, Heal }

/// <summary>Detached observations; no engine state, mutation or I/O.</summary>
public readonly record struct BotObservation(WorldBotMode Mode, bool Dead, bool CanHeal, bool HasTarget,
    bool TargetTooFar, bool HasEnemy, bool HasItem, bool HasOre);

public static class BotBrain
{
    public static BotAction Decide(BotObservation observation, BotAction previous)
    {
        if (observation.Dead || observation.Mode == WorldBotMode.Idle) return BotAction.Idle;
        if (observation.CanHeal) return BotAction.Heal;
        return observation.Mode switch
        {
            WorldBotMode.Guard when observation.HasTarget && observation.TargetTooFar => BotAction.Return,
            WorldBotMode.Guard when observation.HasEnemy => BotAction.Attack,
            WorldBotMode.Duel when observation.HasTarget && observation.HasEnemy => BotAction.Attack,
            WorldBotMode.Guard or WorldBotMode.Return when observation.HasTarget => BotAction.Return,
            WorldBotMode.Collect when observation.HasItem => BotAction.Collect,
            WorldBotMode.Mine when observation.HasItem && (previous != BotAction.Mine || !observation.HasOre) => BotAction.Collect,
            WorldBotMode.Mine when observation.HasOre => BotAction.Mine,
            _ => BotAction.Idle
        };
    }
}
