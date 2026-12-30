using Vega.Contracts.Scenes;

namespace Vega.Contracts.Regions;

/// <summary>A weighted candidate for a natural enemy spawn. Scripted summons are never rewritten.</summary>
public readonly record struct RegionSpawn(int Type, double Weight);

/// <summary>Native effects in a tile rectangle. A zero spawn factor disables natural enemy spawns.
/// A positive factor multiplies the number of nearby NPCs counted by the game.</summary>
public sealed record RegionEnvironment(SceneBounds Bounds, bool BanHostile = false, bool ClearItems = false,
    bool BlockTileFrame = false, float? SpawnFactor = null, IReadOnlyList<RegionSpawn>? Spawns = null);

/// <summary>Game-thread-only regional effects. Owned by the plugin and removed automatically on unload.</summary>
public interface IRegionEnvironment : IDisposable
{
    /// <summary>Atomically replaces this plugin's areas, highest priority first. An empty list removes all effects.</summary>
    void Replace(ReadOnlySpan<RegionEnvironment> areas);
}
