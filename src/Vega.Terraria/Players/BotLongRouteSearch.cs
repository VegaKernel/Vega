using Microsoft.Xna.Framework;

namespace Vega.Terraria.Players;

/// <summary>Resumable search over native-supported positions. Only the game thread advances it.</summary>
internal sealed class BotLongRouteSearch
{
    private const int MaxVisited = 8192, SliceChecks = 512, MaxEdgeChecks = 14;
    private readonly Vector2 origin, half, goal;
    private readonly int width, height;
    private readonly Func<Vector2, int, int, bool, bool> solid, budgeted;
    private readonly Dictionary<Point, Point> parents = new();
    private readonly PriorityQueue<Point, float> frontier = new();
    private Point current, best;
    private int edge, checks;
    private float bestDistance;
    private bool pendingNode, complete;

    public BotLongRouteSearch(Vector2 position, int width, int height, Vector2 goal,
        Func<Vector2, int, int, bool, bool> solid)
    {
        origin = position;
        half = new(width * .5f, height * .5f);
        this.width = width;
        this.height = height;
        this.goal = goal;
        this.solid = solid;
        budgeted = Check;
        bestDistance = Distance(Point.Zero);
        parents[Point.Zero] = Point.Zero;
        frontier.Enqueue(Point.Zero, bestDistance);
    }

    internal bool Advance()
    {
        if (complete) return true;
        checks = 0;
        int transitions = 0;
        while (checks <= SliceChecks - MaxEdgeChecks && transitions++ < 128 && parents.Count < MaxVisited)
        {
            if (!pendingNode)
            {
                if (!frontier.TryDequeue(out current, out _)) return complete = true;
                float distance = Distance(current);
                if (distance + 64 < bestDistance) { best = current; bestDistance = distance; }
                if (distance <= 16 * 16) { best = current; return complete = true; }
                pendingNode = true;
                edge = 0;
            }
            int dx = edge / 6 switch { 0 => -1, 1 => 1, 2 => -2, _ => 2 };
            int dy = edge % 6 - 2;
            if (++edge == 24) pendingNode = false;
            var next = new Point(current.X + dx, current.Y + dy);
            if (parents.ContainsKey(next) || !BotRoutePlanner.CanTraverse(Position(current), Position(next), width, height, budgeted))
                continue;
            parents.Add(next, current);
            frontier.Enqueue(next, Distance(next));
        }
        if (parents.Count >= MaxVisited) complete = true;
        return complete;
    }

    internal Vector2[] Path()
    {
        if (!complete || best == Point.Zero) return [];
        var route = new List<Vector2>();
        for (Point at = best; at != Point.Zero; at = parents[at]) route.Add(Position(at) + half);
        route.Reverse();
        return route.ToArray();
    }

    private Vector2 Position(Point node) => origin + new Vector2(node.X * 16, node.Y * 16);
    private float Distance(Point node) => Vector2.DistanceSquared(Position(node) + half, goal);
    private bool Check(Vector2 p, int w, int h, bool top)
    {
        checks++;
        return solid(p, w, h, top);
    }
}
