using Microsoft.Xna.Framework;

namespace Vega.Terraria.Players;

/// <summary>Owns the route cursor and retry budget; the existing native steering owns each leg.</summary>
internal sealed class BotRouteNavigation
{
    private readonly BotNavigation steering = new();
    private Vector2[] route = [];
    private Vector2 destination, searchOrigin;
    private BotLongRouteSearch? longSearch;
    private int next;
    private uint lastSearch;
    private bool initialized, searched;
    internal bool WantsSearch { get; private set; }

    public void Reset()
    {
        steering.Reset();
        route = [];
        longSearch = null;
        next = 0;
        initialized = searched = WantsSearch = false;
    }

    internal BotSteering Step(Vector2 position, Vector2 velocity, int width, int height, Vector2 goal, int distance,
        bool releaseJump, uint tick, Func<Vector2, int, int, bool, bool> solid, float flightTicks = 0, Func<uint, bool>? trySearch = null)
    {
        if (!initialized || Vector2.DistanceSquared(destination, goal) > 32 * 32)
        {
            Reset();
            destination = goal;
            initialized = true;
        }
        WantsSearch = false;
        if (longSearch is not null)
        {
            WantsSearch = true;
            if (Vector2.DistanceSquared(position, searchOrigin) > 32 * 32) { longSearch = null; WantsSearch = false; }
            else
            {
                if (trySearch is not null && !trySearch(tick) || !longSearch.Advance()) return new(false, false, false, Blocked: true);
                route = longSearch.Path();
                longSearch = null;
                WantsSearch = false;
                next = 0;
                lastSearch = tick;
                if (route.Length == 0) return new(false, false, false, Blocked: true);
                steering.Reset();
            }
        }
        if (next < route.Length)
        {
            var leg = steering.Step(position, velocity, width, height, route[next], 5, releaseJump, tick, solid, flightTicks);
            if (!leg.Reached && !leg.Blocked) return leg;
            if (leg.Reached) next++;
            else { route = []; next = 0; }
            steering.Reset();
            if (next < route.Length) return new(false, false, false);
            route = [];
            next = 0;
        }
        var direct = steering.Step(position, velocity, width, height, goal, distance, releaseJump, tick, solid, flightTicks);
        if (!direct.Blocked || searched && unchecked(tick - lastSearch) < 120) return direct;
        WantsSearch = true;
        if (trySearch is not null && !trySearch(tick)) return direct;
        searched = true;
        lastSearch = tick;
        route = BotRoutePlanner.Find(position, width, height, goal, solid);
        next = 0;
        if (route.Length == 0)
        {
            searchOrigin = position;
            longSearch = new(position, width, height, goal, solid);
            return direct;
        }
        WantsSearch = false;
        steering.Reset();
        return new(false, false, false);
    }
}
