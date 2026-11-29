using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;

namespace Vega.Terraria.Worlds;

/// <summary>Owns an actor's validated movement intent and progress along its patrol route.</summary>
internal struct NpcActorMotion(bool stationary)
{
    private NpcActorIntent intent = new(stationary ? NpcActorIntentKind.Stop : NpcActorIntentKind.Vanilla);
    private int patrolIndex;

    internal readonly NpcActorIntentKind Kind => intent.Kind;

    internal static bool IsInWorld(PlayerPosition position) => float.IsFinite(position.X) && float.IsFinite(position.Y) &&
        position.X >= 0 && position.Y >= 0 && position.X < global::Terraria.Main.rightWorld && position.Y < global::Terraria.Main.bottomWorld;

    internal bool TrySet(NpcActorIntent intent, WorldId world)
    {
        if (intent is null || !intent.IsValid || intent.Follow is { } follow && follow.WorldId != world) return false;
        if (intent.Kind == NpcActorIntentKind.Patrol)
        {
            var route = intent.Waypoints!.Take(33).ToArray();
            if (route.Length is < 2 or > 32 || route.Any(position => !IsInWorld(position))) return false;
            intent = intent with { Waypoints = route };
        }
        patrolIndex = 0;
        this.intent = intent;
        return true;
    }

    internal void Apply(global::Terraria.NPC npc, TerrariaPlayerBoundary? players)
    {
        var movement = intent;
        float centerX = npc.Center.X;
        float? target = movement.Kind switch
        {
            NpcActorIntentKind.MoveTo => movement.Target.X,
            NpcActorIntentKind.FollowPlayer when movement.Follow is { } expected && players?.TryGetSessionPlayer(expected, out var live) == true
                && live is { dead: false } => live.Center.X,
            NpcActorIntentKind.Patrol => PatrolTarget(movement, centerX),
            _ => null
        };
        float previous = npc.velocity.X;
        float dx = target is float x ? x - centerX : 0;
        float desired = Math.Abs(dx) <= movement.StopDistance ? 0 : MathF.CopySign(movement.Speed, dx);
        npc.velocity.X = desired == 0 && movement.Kind == NpcActorIntentKind.Stop ? 0
            : previous + Math.Clamp(desired - previous, -movement.Acceleration, movement.Acceleration);
        if (desired != 0)
        {
            npc.direction = desired < 0 ? -1 : 1;
            npc.spriteDirection = npc.direction;
        }
        if (npc.velocity.X != previous) npc.netUpdate = true;
    }

    private float PatrolTarget(NpcActorIntent movement, float centerX)
    {
        // TrySet owns the detached waypoint array; a plugin cannot mutate the route during a tick.
        var route = (PlayerPosition[])movement.Waypoints!;
        float target = route[patrolIndex].X;
        if (Math.Abs(target - centerX) <= movement.StopDistance)
        {
            patrolIndex = (patrolIndex + 1) % route.Length;
            target = route[patrolIndex].X;
        }
        return target;
    }
}
