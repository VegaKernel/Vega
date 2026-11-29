using Vega.Contracts.Players;
using Vega.Contracts.Scenes;

namespace Vega.Core.Scenes;

// Published once in priority order. Readers use this projection without the scene mutation lock.
internal sealed class SceneSpatialIndex
{
    private readonly record struct Cell(int X, int Y);

    private readonly SceneOverlayDefinition[] sorted;
    private readonly Dictionary<Cell, SceneOverlayDefinition[]>? chunksByCell;
    private readonly Dictionary<PlayerId, OverlayId>? airMasks;

    private SceneSpatialIndex(SceneOverlayDefinition[] sorted, Dictionary<Cell, SceneOverlayDefinition[]>? chunksByCell,
        Dictionary<PlayerId, OverlayId>? airMasks, bool hasItemFrames, bool hasDisplays)
    {
        this.sorted = sorted;
        this.chunksByCell = chunksByCell;
        this.airMasks = airMasks;
        HasItemFrames = hasItemFrames;
        HasDisplays = hasDisplays;
    }

    private const int MaximumIndexedChunkEntries = 16_384;
    private const int ChunkShift = 6;

    internal bool HasItemFrames { get; }
    internal bool HasDisplays { get; }
    internal bool HasAirMask(PlayerId observer) => airMasks?.ContainsKey(observer) == true;

    internal bool Intersects(SceneBounds region, PlayerId? observer)
    {
        if (airMasks is { Count: > 0 } masks &&
            (observer is null || masks.ContainsKey(observer.Value))) return true;

        if (chunksByCell is not { } chunks) return AnyIntersection(sorted, region, observer);
        int firstX = region.X >> ChunkShift, lastX = (region.Right - 1) >> ChunkShift;
        int firstY = region.Y >> ChunkShift, lastY = (region.Bottom - 1) >> ChunkShift;
        if (firstX == lastX && firstY == lastY)
            return chunks.TryGetValue(new(firstX, firstY), out var single) && AnyIntersection(single, region, observer);
        long buckets = (long)(lastX - firstX + 1) * (lastY - firstY + 1);
        // Tiny native tile-square probes normally occupy just one or a few buckets.
        // For broad regions the bounded flat scan avoids visiting many empty buckets.
        if (buckets <= Math.Min(16, sorted.Length))
        {
            for (int x = firstX; x <= lastX; x++)
            for (int y = firstY; y <= lastY; y++)
                if (chunks.TryGetValue(new(x, y), out var candidates) && AnyIntersection(candidates, region, observer))
                    return true;
            return false;
        }
        return AnyIntersection(sorted, region, observer);
    }

    private static bool AnyIntersection(SceneOverlayDefinition[] candidates, SceneBounds region, PlayerId? observer)
    {
        foreach (var overlay in candidates)
        {
            if (overlay.Bounds.Intersects(region) &&
                (observer is null || overlay.Observers.Contains(observer.Value))) return true;
        }
        return false;
    }

    internal SceneOverlayDefinition[] Candidates(SceneBounds region)
    {
        if (chunksByCell is null || (region.X >> ChunkShift) != ((region.Right - 1) >> ChunkShift) ||
            (region.Y >> ChunkShift) != ((region.Bottom - 1) >> ChunkShift)) return sorted;
        return chunksByCell.TryGetValue(new(region.X >> ChunkShift, region.Y >> ChunkShift), out var bucket) ? bucket : [];
    }

    internal SceneOverlayDefinition? VisibleProvider(PlayerId observer, int x, int y) =>
        FindProvider(observer, x, y, HasAirMask(observer));

    private SceneOverlayDefinition? FindProvider(PlayerId observer, int x, int y, bool masked)
    {
        var candidates = sorted;
        if (chunksByCell is not null && !chunksByCell.TryGetValue(new(x >> ChunkShift, y >> ChunkShift), out candidates!)) return null;
        foreach (var candidate in candidates)
            if ((!masked || !candidate.Observers.IsGlobal) && candidate.Bounds.Contains(x, y) && candidate.Observers.Contains(observer))
                return candidate;
        return null;
    }

    internal bool TryResolveTile(PlayerId observer, int x, int y, out SceneTile tile, out OverlayId overlayId)
    {
        OverlayId mask = default;
        bool masked = airMasks?.TryGetValue(observer, out mask) == true;
        if (FindProvider(observer, x, y, masked) is { } overlay)
        {
            tile = overlay.Tiles[x - overlay.Bounds.X, y - overlay.Bounds.Y];
            overlayId = overlay.Id;
            return true;
        }
        overlayId = mask;
        tile = masked ? SceneTile.Air : default;
        return masked;
    }

    internal static SceneSpatialIndex Create(SceneOverlayDefinition[] sorted)
    {
        bool hasItemFrames = false;
        bool hasDisplays = false;
        Dictionary<PlayerId, OverlayId>? masks = null;
        foreach (var overlay in sorted)
        {
            hasItemFrames |= overlay.VirtualItemFrames.Count != 0;
            hasDisplays |= overlay.VirtualDisplays.Count != 0;
            if (!overlay.FillOutsideWithAir) continue;
            foreach (PlayerId observer in overlay.Observers.Players)
                (masks ??= []).TryAdd(observer, overlay.Id);
        }
        if (sorted.Length < 8) return new(sorted, null, masks, hasItemFrames, hasDisplays);

        // Sparse 64x64 buckets, not a dimensions-sized tile map. Bound memory for
        // large/overlapping overlays; oversized sets retain the priority-sorted scan.
        long entries = 0;
        foreach (var overlay in sorted)
        {
            var bounds = overlay.Bounds;
            entries += (long)(((bounds.Right - 1) >> ChunkShift) - (bounds.X >> ChunkShift) + 1) *
                (((bounds.Bottom - 1) >> ChunkShift) - (bounds.Y >> ChunkShift) + 1);
            if (entries > MaximumIndexedChunkEntries) return new(sorted, null, masks, hasItemFrames, hasDisplays);
        }

        var chunks = new Dictionary<Cell, List<SceneOverlayDefinition>>();
        // Appending in priority order preserves both layer and stable sequence tie-breaks.
        foreach (var overlay in sorted)
        {
            var bounds = overlay.Bounds;
            for (int x = bounds.X >> ChunkShift; x <= (bounds.Right - 1) >> ChunkShift; x++)
            for (int y = bounds.Y >> ChunkShift; y <= (bounds.Bottom - 1) >> ChunkShift; y++)
            {
                if (!chunks.TryGetValue(new(x, y), out var bucket)) chunks.Add(new(x, y), bucket = []);
                bucket.Add(overlay);
            }
        }
        return new(sorted, chunks.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToArray()), masks, hasItemFrames, hasDisplays);
    }
}
