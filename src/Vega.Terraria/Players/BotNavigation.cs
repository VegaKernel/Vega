using Microsoft.Xna.Framework;

namespace Vega.Terraria.Players;

internal readonly record struct BotSteering(bool Left, bool Right, bool Jump, bool Reached = false, bool Blocked = false);

/// <summary>Bounded walking navigation. Native Terraria remains the movement and collision authority.</summary>
internal sealed class BotNavigation
{
    private const uint ProgressTimeout = 180, RetryInterval = 60, JumpHold = 15;
    private Vector2 lastGoal, progressOrigin;
    private uint progressAt, blockedAt, jumpAt;
    private bool initialized, blocked, jumping;

    public void Reset() => initialized = blocked = jumping = false;

    internal BotSteering Step(Vector2 position, Vector2 velocity, int width, int height, Vector2 goal, int distance,
        bool releaseJump, uint tick, Func<Vector2, int, int, bool, bool> solid, float flightTicks = 0)
    {
        Vector2 center = position + new Vector2(width * .5f, height * .5f);
        float dx = goal.X - center.X, dy = goal.Y - center.Y;
        if (Math.Abs(dx) <= distance && Math.Abs(dy) <= Math.Max(24, distance))
        {
            // Native Player.Update decelerates after controls are released.
            // Keep the intent until it has actually stopped inside the tolerance.
            if (Math.Abs(velocity.X) <= .1f && Math.Abs(velocity.Y) <= .1f)
            { Reset(); return new(false, false, false, Reached: true); }
            return new(false, false, false);
        }

        if (!initialized || Vector2.DistanceSquared(goal, lastGoal) > 32 * 32)
        {
            initialized = true;
            blocked = jumping = false;
            lastGoal = goal;
            progressOrigin = center;
            progressAt = tick;
        }
        if (blocked)
        {
            if (unchecked(tick - blockedAt) < RetryInterval) return new(false, false, false, Blocked: true);
            blocked = false;
            progressOrigin = center;
            progressAt = tick;
        }
        // Measure progress toward the intended destination, not oscillating motion.
        if (Vector2.DistanceSquared(center, goal) + 64 < Vector2.DistanceSquared(progressOrigin, goal))
        { progressOrigin = center; progressAt = tick; }
        if (unchecked(tick - progressAt) >= ProgressTimeout) return Block(tick);

        int direction = dx < -distance ? -1 : dx > distance ? 1 : 0;
        bool grounded = Math.Abs(velocity.Y) < .05f && Supported(position, width, height, solid);
        if (jumping)
        {
            if (!grounded && unchecked(tick - jumpAt) < JumpHold)
                return new(direction < 0, direction > 0, true);
            jumping = false;
            // Release the control for at least one update before starting another jump.
            return new(direction < 0, direction > 0, false);
        }
        if (!grounded)
        {
            bool lift = flightTicks > 0 && dy < -16 && Clear(position - new Vector2(0, 8), width, height, solid);
            if (flightTicks <= 0 && direction != 0 && !CanLandAhead(position, velocity, width, height, direction, solid))
                direction = Math.Abs(velocity.X) > .5f ? -Math.Sign(velocity.X) : 0;
            return new(direction < 0, direction > 0, lift);
        }

        // Release directional controls before the target instead of relying on
        // an instantaneous stop. Native friction still determines the trajectory.
        if (direction != 0 && Math.Sign(velocity.X) == direction &&
            Math.Abs(dx) <= distance + velocity.X * velocity.X / .4f && Math.Abs(dy) <= Math.Max(24, distance))
            return new(false, false, false);

        // TerraRuntime's traversal separates route selection and movement intent.
        // For an unassisted native player, only consider reachable, supported landings.
        bool obstacle = direction != 0 && !Clear(position + new Vector2(direction * 16, 0), width, height, solid);
        int lookahead = Math.Clamp((int)Math.Ceiling(Math.Abs(velocity.X) * 8), 24, 48);
        bool ledge = direction != 0 && !obstacle && !Supported(position + new Vector2(direction * lookahead, 0), width, height, solid);
        bool ascend = dy < -24 && Math.Abs(dx) < 160;
        if (!(obstacle || ledge || ascend)) return new(direction < 0, direction > 0, false);

        if (!releaseJump) return new(direction < 0 && !obstacle && !ledge, direction > 0 && !obstacle && !ledge, false);
        if (!CanJump(position, width, height, direction, ascend, ledge ? lookahead : 16, solid) &&
            !(flightTicks >= 20 && ascend && Clear(position - new Vector2(0, 16), width, height, solid))) return Block(tick);
        jumping = true;
        jumpAt = tick;
        return new(direction < 0, direction > 0, true);
    }

    private static bool CanLandAhead(Vector2 position, Vector2 velocity, int width, int height, int direction,
        Func<Vector2, int, int, bool, bool> solid)
    {
        int lookahead = Math.Clamp((int)(Math.Abs(velocity.X) * 10), 24, 48);
        Vector2 projected = position + new Vector2(direction * lookahead, 0);
        // ponytail: normal jumps only qualify landing within the local vertical reach.
        for (int drop = 0; drop <= 224; drop += 16)
        {
            Vector2 landing = projected + new Vector2(0, drop);
            if (!Clear(landing, width, height, solid)) return drop > 0;
            if (Supported(landing, width, height, solid)) return true;
        }
        return false;
    }

    private BotSteering Block(uint tick)
    {
        blocked = true;
        blockedAt = tick;
        jumping = false;
        return new(false, false, false, Blocked: true);
    }

    private static bool CanJump(Vector2 position, int width, int height, int direction, bool ascend, int minimumLanding,
        Func<Vector2, int, int, bool, bool> solid)
    {
        // A candidate path is at most four tiles horizontally and three tiles up.
        // Do not search the whole world, fly, dig or teleport through terrain.
        for (int rise = 16; rise <= 48; rise += 16)
        {
            Vector2 raised = position - new Vector2(0, rise);
            if (!Clear(raised, width, height, solid)) break;
            if (direction == 0) return ascend;
            for (int step = 16; step <= 64; step += 16)
            {
                Vector2 ahead = raised + new Vector2(direction * step, 0);
                if (!Clear(ahead, width, height, solid)) break;
                if (step < minimumLanding) continue;
                // Landing may be above, level with, or a few tiles below the start.
                for (int drop = 0; drop <= rise + 48; drop += 16)
                {
                    Vector2 landing = ahead + new Vector2(0, drop);
                    if (!Clear(landing, width, height, solid)) break;
                    if (Supported(landing, width, height, solid)) return true;
                }
            }
        }
        return false;
    }

    private static bool Clear(Vector2 position, int width, int height, Func<Vector2, int, int, bool, bool> solid) =>
        !solid(position + Vector2.One, width - 2, height - 2, false);

    private static bool Supported(Vector2 position, int width, int height, Func<Vector2, int, int, bool, bool> solid) =>
        solid(position + new Vector2(1, height), width - 2, 4, true);
}
