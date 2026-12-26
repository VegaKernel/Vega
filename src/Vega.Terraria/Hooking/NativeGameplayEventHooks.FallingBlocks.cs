using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Vega.Contracts.Operations;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using Main = global::Terraria.Main;
using Projectile = global::Terraria.Projectile;
using ProjectileHooks = On.Terraria.Projectile;

namespace Vega.Terraria.Hooking;

internal sealed partial class NativeGameplayEventHooks
{
    private sealed record FallingOrigin(int Key, Guid? File, PlayerTileInteractionEvent Source);
    private readonly record struct FallingColumn(ProjectileEventSnapshot Shot, object Grid, Guid? File, int X, int Y,
        SceneTile Above, SceneTile Center, SceneTile Below, PlayerTileInteractionEvent? Source);
    private FallingOrigin?[]? fallingOrigins;
    private WeakReference<object>? fallingGrid;
    private bool fallingBirthAttached, fallingLandingAttached;
    internal bool FallingBlockObservationAvailable => fallingBirthAttached && fallingLandingAttached;

    private void AttachFallingBlockHooks()
    {
        try
        {
            ProjectileHooks.NewProjectileSetup += ObserveProjectileAllocation;
            fallingBirthAttached = true;
            ProjectileHooks.Kill_ExplodeTiles += ObserveFallingBlockLanding;
            fallingLandingAttached = true;
        }
        catch (Exception ex)
        {
            DetachFallingBlockHooks();
            logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native falling block observation unavailable."), ex);
        }
    }

    private void DetachFallingBlockHooks()
    {
        if (fallingLandingAttached) RemoveNativeHook(() => ProjectileHooks.Kill_ExplodeTiles -= ObserveFallingBlockLanding, ref fallingLandingAttached);
        if (fallingBirthAttached) RemoveNativeHook(() => ProjectileHooks.NewProjectileSetup -= ObserveProjectileAllocation, ref fallingBirthAttached);
        fallingOrigins = null;
        fallingGrid = null;
        projectileOwners = null;
        projectileGrid = null;
    }

    internal Projectile ObserveProjectileAllocation(ProjectileHooks.orig_NewProjectileSetup orig, ProjectileKey key)
    {
        var projectile = orig(key);
        if (!Volatile.Read(ref attached) || !dispatcher.IsGameThread || (uint)projectile.whoAmI >= Main.maxProjectiles) return projectile;
        int slot = projectile.whoAmI;
        if (fallingOrigins is not null) fallingOrigins[slot] = null;
        if (projectileOwners is not null) projectileOwners[slot] = default;
        if ((int)key != 0)
        {
            ObserveNetworkAllocation(projectile, key);
            return projectile;
        }
        if (tileObservation.Intent is not { } source || !events.HasSubscribers<FallingBlockLandedEvent>()) return projectile;
        try
        {
            if (Main.tile is not { } grid || !ReferenceEquals(tileObservation.Grid, grid) ||
                tileObservation.WorldFile != Main.ActiveWorldFileData?.UniqueId || !ReferenceEquals(Main.projectile[slot], projectile) ||
                !IsExactTileSession(source))
                return projectile;

            fallingOrigins ??= new FallingOrigin?[Main.maxProjectiles];
            if (fallingGrid is null || !fallingGrid.TryGetTarget(out var trackedGrid) || !ReferenceEquals(trackedGrid, grid))
            {
                Array.Clear(fallingOrigins);
                fallingGrid = new(grid);
            }
            fallingOrigins[slot] = new((int)projectile.key, Main.ActiveWorldFileData?.UniqueId, source);
        }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Falling block source observation failed."), ex); }
        return projectile;
    }

    internal void ObserveFallingBlockLanding(ProjectileHooks.orig_Kill_ExplodeTiles orig, Projectile projectile)
    {
        // Dedicated 1.4.6.1 Kill_ExplodeTiles handles falling blocks in the aiStyle 10 branch.
        if (!Volatile.Read(ref attached) || projectile.aiStyle != 10 || projectile.noDropItem ||
            projectile.owner != Main.myPlayer || !Observed<FallingBlockLandedEvent>())
        {
            orig(projectile);
            return;
        }
        FallingColumn? before = null;
        try { before = CaptureFallingColumn(projectile); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Unable to capture falling block landing."), ex); }
        orig(projectile);
        if (before is not { } column) return;
        try { PublishFallingColumn(projectile, column); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Falling block landing observation failed."), ex); }
    }

    private FallingColumn? CaptureFallingColumn(Projectile projectile)
    {
        if (!projectile.active || (uint)projectile.whoAmI >= Main.maxProjectiles ||
            !ReferenceEquals(Main.projectile[projectile.whoAmI], projectile) || Main.tile is not { } grid) return null;
        // Vanilla places at the center tile or one above on half bricks, and can flatten the support below.
        int x = (int)(projectile.position.X + projectile.width / 2) / 16;
        int y = (int)(projectile.position.Y + projectile.height / 2) / 16;
        if ((uint)x >= (uint)Main.maxTilesX || y < 1 || y >= Main.maxTilesY - 1) return null;
        Guid? file = Main.ActiveWorldFileData?.UniqueId;
        PlayerTileInteractionEvent? source = null;
        if (fallingOrigins?[projectile.whoAmI] is { } origin && origin.Key == (int)projectile.key && origin.File == file &&
            fallingGrid is not null && fallingGrid.TryGetTarget(out var tracked) && ReferenceEquals(tracked, grid) &&
            IsExactTileSession(origin.Source))
            source = origin.Source;
        return new(Snapshot(projectile), grid, file, x, y, TerrariaWorldTileService.Snapshot(grid[x, y - 1]),
            TerrariaWorldTileService.Snapshot(grid[x, y]), TerrariaWorldTileService.Snapshot(grid[x, y + 1]), source);
    }

    private void PublishFallingColumn(Projectile projectile, FallingColumn column)
    {
        if (!Volatile.Read(ref attached) || !Observed<FallingBlockLandedEvent>() || Main.tile is not { } grid ||
            !ReferenceEquals(column.Grid, grid) || column.File != Main.ActiveWorldFileData?.UniqueId ||
            !ReferenceEquals(Main.projectile[column.Shot.Slot], projectile) || column.Shot.Key != (int)projectile.key) return;
        int y = column.Y;
        var center = TerrariaWorldTileService.Snapshot(grid[column.X, y]);
        SceneTile oldLanding = column.Center, landing = center, oldSupport = column.Below;
        if (!NewBlock(oldLanding, landing))
        {
            y--;
            oldLanding = column.Above;
            landing = TerrariaWorldTileService.Snapshot(grid[column.X, y]);
            if (!NewBlock(oldLanding, landing)) return;
            oldSupport = column.Center;
        }
        var support = TerrariaWorldTileService.Snapshot(grid[column.X, y + 1]);
        var source = column.Source;
        if (source is { } actor && !IsExactTileSession(actor)) source = null;
        Publish(new FallingBlockLandedEvent(column.Shot, column.File, new(new(column.X, y), oldLanding, landing),
            support != oldSupport ? new(new(column.X, y + 1), oldSupport, support) : null, source));
    }

    private static bool NewBlock(SceneTile before, SceneTile after) =>
        (before.Flags & SceneTileFlags.Active) == 0 && (after.Flags & SceneTileFlags.Active) != 0;
}
