using Vega.Contracts.Players;

namespace Vega.Contracts.Worlds;

public readonly record struct WorldItemCleanupHandle(int Slot, int SpawnAgeTicks);

public readonly record struct WorldProjectileCleanupHandle(int Slot, int Key);

public sealed record WorldItemCleanupSnapshot(WorldItemCleanupHandle Handle, PlayerPosition Position);

public sealed record WorldProjectileCleanupSnapshot(
    WorldProjectileCleanupHandle Handle,
    bool IsMinion,
    bool IsSentry,
    PlayerPosition Position);

public sealed record WorldEntityCleanupSnapshot(
    WorldId WorldId,
    IReadOnlyList<WorldItemCleanupSnapshot> Items,
    IReadOnlyList<WorldProjectileCleanupSnapshot> Projectiles,
    DateTimeOffset SampledAt);

public sealed record WorldEntityRemovalRequest(
    WorldId WorldId,
    IReadOnlyList<WorldItemCleanupHandle> Items,
    IReadOnlyList<WorldProjectileCleanupHandle> Projectiles);

public readonly record struct WorldEntityRemovalResult(
    int RemovedItems,
    int RemovedProjectiles,
    int SkippedItems,
    int SkippedProjectiles);

/// <summary>
/// Game-thread-only access to bounded immutable world-entity snapshots and guarded removal.
/// Policy such as schedules, thresholds and exclusions belongs to modules, not this capability.
/// </summary>
public interface IWorldEntityMaintenance
{
    /// <summary>Reads the live session position, or world spawn for a console operation. Returns null for a stale session.</summary>
    PlayerPosition? GetOrigin(WorldId worldId, (PlayerId Id, PlayerSessionId Session)? player);

    WorldEntityCleanupSnapshot Snapshot(WorldId worldId);

    WorldEntityRemovalResult Remove(WorldEntityRemovalRequest request);
}

/// <summary>Native game-thread operations in the hosted world, with validated positions and entity IDs.</summary>
public interface IWorldEntityActions
{
    bool SpawnProjectile(WorldId world, int type, PlayerPosition position, WorldVelocity velocity, int damage, float knockback);
    bool DropItem(WorldId world, PlayerPosition position, int type, int stack, int prefix, Vega.Contracts.Items.CustomWorldItemStats? stats);
    bool ResetSections(WorldId world, PlayerSnapshot player, Vega.Contracts.Scenes.SceneBounds area);
}
