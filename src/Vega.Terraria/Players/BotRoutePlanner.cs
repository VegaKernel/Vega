using Microsoft.Xna.Framework;

namespace Vega.Terraria.Players;

/// <summary>Bounded local search for supported body positions. It proposes waypoints, not physics.</summary>
internal static class BotRoutePlanner
{
    internal const int Radius = 16;
    private const int Side = Radius * 2 + 1, Start = Radius * Side + Radius, MaxExpansions = 192, MaxCollisionChecks = 1024;

    internal static Vector2[] Find(Vector2 position, int width, int height, Vector2 goal,
        Func<Vector2, int, int, bool, bool> solid)
    {
        var half = new Vector2(width * .5f, height * .5f);
        Span<short> parents = stackalloc short[Side * Side];
        parents.Fill(-1);
        parents[Start] = Start;
        var frontier = new PriorityQueue<int, float>();
        frontier.Enqueue(Start, 0);
        int best = Start, expanded = 0, checks = 0;
        float bestDistance = Vector2.DistanceSquared(position + half, goal);
        Vector2 Point(int index) => position + new Vector2((index % Side - Radius) * 16, (index / Side - Radius) * 16);
        bool Budgeted(Vector2 p, int w, int h, bool top) =>
            checks++ >= MaxCollisionChecks ? !top : solid(p, w, h, top);

        while (checks < MaxCollisionChecks && expanded++ < MaxExpansions && frontier.TryDequeue(out int current, out _))
        {
            Vector2 from = Point(current);
            float distance = Vector2.DistanceSquared(from + half, goal);
            if (distance + 64 < bestDistance) { best = current; bestDistance = distance; }
            if (distance <= 16 * 16) { best = current; break; }
            foreach (int dx in (ReadOnlySpan<int>)[-1, 1, -2, 2])
            for (int dy = -2; dy <= 3; dy++)
            {
                int x = current % Side + dx, y = current / Side + dy;
                if ((uint)x >= Side || (uint)y >= Side) continue;
                int next = y * Side + x;
                if (parents[next] >= 0) continue;
                Vector2 to = Point(next);
                if (!CanTraverse(from, to, width, height, Budgeted)) continue;
                parents[next] = (short)current;
                frontier.Enqueue(next, Vector2.DistanceSquared(to + half, goal));
            }
        }
        if (best == Start) return [];
        var path = new List<Vector2>();
        for (int at = best; at != Start; at = parents[at]) path.Add(Point(at) + half);
        path.Reverse();
        return path.ToArray();
    }
    // A transition uses at most 14 collision queries (2x3 tile vertical/horizontal leg).
    // Both local and incremental searches use exactly the same native body geometry.
    internal static bool CanTraverse(Vector2 from, Vector2 to, int width, int height,
        Func<Vector2, int, int, bool, bool> solid)
    {
        bool Clear(Vector2 p) => !solid(p + Vector2.One, width - 2, height - 2, false);
        if (!Clear(to) || !solid(to + new Vector2(width / 3, height), Math.Max(2, width / 3), 4, true)) return false;
        float top = Math.Min(from.Y, to.Y);
        if (!Clear(new(from.X, top)) || !Clear(new(to.X, top))) return false;
        for (float py = top; py < Math.Max(from.Y, to.Y); py += 8)
            if (!Clear(new(from.Y > to.Y ? from.X : to.X, py))) return false;
        for (float px = Math.Min(from.X, to.X); px < Math.Max(from.X, to.X); px += 8)
            if (!Clear(new(px, top))) return false;
        return true;
    }
}
