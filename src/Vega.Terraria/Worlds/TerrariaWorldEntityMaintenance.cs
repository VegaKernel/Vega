using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

/// <summary>
/// Terraria-backed bounded entity snapshot/removal capability. All access is game-thread-only.
/// </summary>
public sealed class TerrariaWorldEntityMaintenance(IGameThreadDispatcher dispatcher, WorldId currentWorld, TerrariaPlayerBoundary players) : IWorldEntityMaintenance
{
    public PlayerPosition? GetOrigin(WorldId worldId, (PlayerId Id, PlayerSessionId Session)? player)
    {
        RequireOwnedWorld(worldId);
        dispatcher.AssertGameThread();
        if (player is not { } target)
            return new(global::Terraria.Main.spawnTileX * 16f, global::Terraria.Main.spawnTileY * 16f);
        if (players.TryGet(target.Id, out var current) && current?.SessionId == target.Session &&
            players.TryGetSessionPlayer(current, out var live))
            return new(live.position.X, live.position.Y);
        return null;
    }

    public int CopyProjectiles(WorldId worldId, Span<WorldProjectileSnapshot> destination)
    {
        RequireOwnedWorld(worldId);
        dispatcher.AssertGameThread();
        var shots = global::Terraria.Main.projectile;
        int count = 0;
        for (int i = 0; i < Math.Min(global::Terraria.Main.maxProjectiles, shots.Length); i++)
        {
            if (shots[i] is not { active: true } shot) continue;
            if (count < destination.Length)
                destination[count] = new(shot.key, shot.type, shot.owner, new(shot.position.X, shot.position.Y),
                    shot.velocity.X, shot.velocity.Y, shot.damage, shot.knockBack, shot.ai[0], shot.ai[1], shot.ai[2], Traits(shot)) { Slot = i };
            count++;
        }
        return count;
    }

    internal static ProjectileTraits ProjectileDefaults(int type) =>
        global::Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(type, out var shot) ? Traits(shot) : default;

    private static ProjectileTraits Traits(global::Terraria.Projectile shot) =>
        new(shot.type == global::Terraria.ID.ProjectileID.WireKite, shot.minion ? shot.minionSlots : 0, shot.sentry);

    public WorldEntityCleanupSnapshot Snapshot(WorldId worldId)
    {
        RequireOwnedWorld(worldId);
        dispatcher.AssertGameThread();

        var items = new List<WorldItemCleanupSnapshot>();
        int itemLimit = Math.Min(global::Terraria.Main.maxItems, global::Terraria.Main.item.Length);
        for (int slot = 0; slot < itemLimit; slot++)
        {
            global::Terraria.WorldItem? item = global::Terraria.Main.item[slot];
            if (item is { active: true })
            {
                items.Add(new WorldItemCleanupSnapshot(
                    new WorldItemCleanupHandle(slot, item.timeSinceItemSpawned), new(item.position.X, item.position.Y)));
            }
        }

        var projectiles = new List<WorldProjectileCleanupSnapshot>();
        int projectileLimit = Math.Min(
            global::Terraria.Main.maxProjectiles,
            global::Terraria.Main.projectile.Length);
        for (int slot = 0; slot < projectileLimit; slot++)
        {
            global::Terraria.Projectile? projectile = global::Terraria.Main.projectile[slot];
            if (projectile is { active: true })
            {
                projectiles.Add(new WorldProjectileCleanupSnapshot(
                    new WorldProjectileCleanupHandle(slot, projectile.key),
                    projectile.minion,
                    projectile.sentry, new(projectile.position.X, projectile.position.Y)));
            }
        }

        return new WorldEntityCleanupSnapshot(
            worldId,
            Array.AsReadOnly(items.ToArray()),
            Array.AsReadOnly(projectiles.ToArray()),
            DateTimeOffset.UtcNow);
    }

    public WorldEntityRemovalResult Remove(WorldEntityRemovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireOwnedWorld(request.WorldId);
        dispatcher.AssertGameThread();

        int removedItems = 0;
        int skippedItems = 0;
        foreach (WorldItemCleanupHandle handle in request.Items)
        {
            if (!TryGetItem(handle, out global::Terraria.WorldItem? item))
            {
                skippedItems++;
                continue;
            }

            item!.TurnToAir();
            global::Terraria.NetMessage.SendData(21, number: handle.Slot);
            removedItems++;
        }

        int removedProjectiles = 0;
        int skippedProjectiles = 0;
        foreach (WorldProjectileCleanupHandle handle in request.Projectiles)
        {
            if (!TryGetProjectile(handle, out global::Terraria.Projectile? projectile))
            {
                skippedProjectiles++;
                continue;
            }

            int key = projectile!.key;
            float positionX = projectile.position.X;
            float positionY = projectile.position.Y;
            projectile.active = false;
            projectile.timeLeft = 0;
            projectile.type = 0;
            global::Terraria.NetMessage.SendData(
                29,
                number: key,
                number2: positionX,
                number3: positionY);
            removedProjectiles++;
        }

        return new WorldEntityRemovalResult(
            removedItems,
            removedProjectiles,
            skippedItems,
            skippedProjectiles);
    }

    private static bool TryGetItem(
        WorldItemCleanupHandle handle,
        out global::Terraria.WorldItem? item)
    {
        item = null;
        if ((uint)handle.Slot >= (uint)global::Terraria.Main.item.Length ||
            handle.Slot >= global::Terraria.Main.maxItems)
        {
            return false;
        }

        item = global::Terraria.Main.item[handle.Slot];
        return item is { active: true } &&
            item.timeSinceItemSpawned >= handle.SpawnAgeTicks;
    }

    private static bool TryGetProjectile(
        WorldProjectileCleanupHandle handle,
        out global::Terraria.Projectile? projectile)
    {
        projectile = null;
        if ((uint)handle.Slot >= (uint)global::Terraria.Main.projectile.Length ||
            handle.Slot >= global::Terraria.Main.maxProjectiles)
        {
            return false;
        }

        projectile = global::Terraria.Main.projectile[handle.Slot];
        return projectile is { active: true } && projectile.key == handle.Key;
    }

    private void RequireOwnedWorld(WorldId worldId)
    {
        if (worldId != currentWorld)
        {
            throw new NotSupportedException(
                GetText($"TerrariaWorldEntityMaintenance currently owns only '{currentWorld}'."));
        }
    }
}
