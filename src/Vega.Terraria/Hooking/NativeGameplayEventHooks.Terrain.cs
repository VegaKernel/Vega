using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Native = global::Terraria;
using Projectile = global::Terraria.Projectile;
using TileData = global::Terraria.TileData;

namespace Vega.Terraria.Hooking;

internal sealed partial class NativeGameplayEventHooks
{
    // Resolve the optional source hooks once while the package on NuGet is still RC9.
    // Dispatch on the game thread uses ordinary typed delegates, never reflection.
    private static readonly System.Reflection.EventInfo? TerrainChanging = typeof(Hooks).GetEvent("ProjectileTerrainChanging");
    private static readonly System.Reflection.EventInfo? TerrainChanged = typeof(Hooks).GetEvent("ProjectileTerrainChanged");
    private long nextDenial;
    private int suppressedTerrain;

    private void AttachTerrainPolicy()
    {
        if (canChangeTerrain is null) return;
        if (TerrainChanging is null || TerrainChanged is null)
        {
            logger.Log(OperationsLogLevel.Warning, "regions", "Native projectile terrain hooks unavailable. Install the matching TerrariaRuntime build.");
            return;
        }
        TerrainChanging.AddEventHandler(null, (Func<Projectile, int, int, int, bool>)CanChangeTerrain);
        TerrainChanged.AddEventHandler(null, (Action<Projectile, int, int, TileData, TileData>)TerrainCommitted);
    }

    private void DetachTerrainPolicy()
    {
        if (canChangeTerrain is null || TerrainChanging is null || TerrainChanged is null) return;
        TerrainChanging.RemoveEventHandler(null, (Func<Projectile, int, int, int, bool>)CanChangeTerrain);
        TerrainChanged.RemoveEventHandler(null, (Action<Projectile, int, int, TileData, TileData>)TerrainCommitted);
    }

    private PlayerSnapshot? TerrainOwner(Projectile shot)
    {
        if (players is null) return null;
        if (CurrentProjectileOwner(shot) is { } session && players.TryGet(new(shot.owner), out var actor) &&
            actor?.SessionId == session) return actor;
        if (shot.aiStyle == 10 && (uint)shot.whoAmI < Native.Main.maxProjectiles &&
            fallingOrigins?[shot.whoAmI] is { } origin && origin.Key == (int)shot.key &&
            origin.File == Native.Main.ActiveWorldFileData?.UniqueId && fallingGrid?.TryGetTarget(out var grid) == true &&
            ReferenceEquals(grid, Native.Main.tile) && ReferenceEquals(Native.Main.projectile[shot.whoAmI], shot) &&
            IsExactTileSession(origin.Source) && players.TryGet(origin.Source.PlayerId, out var source)) return source;
        return null;
    }

    internal bool CanChangeTerrain(Projectile shot, int x, int y, int radius)
    {
        if (!dispatcher.IsGameThread || radius is < 0 or > 32 || x < radius || y < radius ||
            x >= Native.Main.maxTilesX - radius || y >= Native.Main.maxTilesY - radius) return false;
        var actor = TerrainOwner(shot);
        var area = new SceneBounds(x - radius, y - radius, radius * 2 + 1, radius * 2 + 1);
        if (canChangeTerrain?.Invoke(actor, area) == true) return true;
        var now = Environment.TickCount64;
        if (now >= nextDenial)
        {
            nextDenial = now + 1000;
            logger.Log(OperationsLogLevel.Warning, "regions",
                $"Blocked terrain edit | world={world} tile=({x},{y}) projectile={shot.type} owner={actor?.Name ?? "?"} suppressed={suppressedTerrain}");
            suppressedTerrain = 0;
        }
        else suppressedTerrain++;
        return false;
    }

    internal void TerrainCommitted(Projectile shot, int x, int y, TileData before, TileData after)
    {
        if (before == after || !Observed<ProjectileTerrainChangedEvent>() ||
            Native.Main.ActiveWorldFileData?.UniqueId is not { } file || file == Guid.Empty) return;
        var previous = TerrariaWorldTileService.Snapshot(before);
        var current = TerrariaWorldTileService.Snapshot(after);
        if (previous == current) return;
        Publish(new ProjectileTerrainChangedEvent(Snapshot(shot, TerrainOwner(shot)?.SessionId), file,
            new(new(x, y), previous, current)));
    }
}
