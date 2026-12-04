namespace Vega.Contracts.Regions;

using Vega.Contracts.Worlds;

public sealed record RegionSnapshot(
    int Id,
    string Name,
    int X,
    int Y,
    int Width,
    int Height,
    string? Owner)
{
    public WorldId WorldId { get; init; } = WorldId.Primary;

    public int Priority { get; init; }

    public IReadOnlySet<string> Members { get; init; } = new HashSet<string>();

    public IReadOnlySet<string> Groups { get; init; } = new HashSet<string>();

    public IReadOnlyDictionary<string, bool> Flags { get; init; } = new Dictionary<string, bool>();

    public long Revision { get; init; }

    /// <summary>Highest priority, then smallest area, then stable identifier; no sorting or allocations.</summary>
    public static RegionSnapshot? TopAt(IReadOnlyList<RegionSnapshot> regions, int x, int y)
    {
        RegionSnapshot? top = null;
        long topArea = long.MaxValue;
        for (int i = 0; i < regions.Count; i++)
        {
            var candidate = regions[i];
            if (!candidate.Contains(x, y)) continue;
            long area = (long)candidate.Width * candidate.Height;
            if (top is null || candidate.Priority > top.Priority ||
                candidate.Priority == top.Priority && (area < topArea || area == topArea && candidate.Id < top.Id))
            {
                top = candidate;
                topArea = area;
            }
        }
        return top;
    }

    public bool Contains(int tileX, int tileY) =>
        tileX >= X && tileY >= Y && tileX < X + Width && tileY < Y + Height;
}
