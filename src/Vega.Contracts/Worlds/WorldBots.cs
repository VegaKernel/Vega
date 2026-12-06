using Vega.Contracts.Players;

namespace Vega.Contracts.Worlds;

/// <summary>Detached server-owned player state. A bot is not a connected account or session.</summary>
public sealed record WorldBotSnapshot(Guid Id, WorldId World, int Slot, string Name, PlayerPosition Position, bool Dead)
{
    public WorldBotBehavior Behavior { get; init; }
    public int Life { get; init; }
    public int MaxLife { get; init; }
    public int Mana { get; init; }
    public int MaxMana { get; init; }
    public bool GodMode { get; init; }
    public Guid? DuelOpponent { get; init; }
    public PlayerSessionId? DuelPlayerSession { get; init; }
}

public enum WorldBotBehavior { Idle, Moving, Following, Blocked, Guarding, Collecting, Mining, Returning, Healing, Dueling }

public enum WorldBotMode { Idle, Guard, Collect, Mine, Return, Duel }
public enum BotWeaponPolicy { Automatic, Melee, Bow, Gun, Magic, Summon }
/// <summary>Bounded tile region. OreType limits extraction to a native ore tile ID; null accepts any ore.</summary>
public readonly record struct BotMiningArea(int X, int Y, int Width, int Height, int? OreType = null);
/// <summary>Inventory slots 0–57 and active equipment slots 59–66; wings enable native assisted flight.</summary>
public readonly record struct BotInventoryItem(int Slot, int Type, int Stack);

/// <summary>A generation-bound server actor. Disposing retires it on the game thread.</summary>
public interface IWorldBot : IDisposable
{
    Guid Id { get; }
    bool IsRetired { get; }
    ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default);
    ValueTask<bool> MoveAsync(PlayerPosition destination, CancellationToken cancellationToken = default);
    ValueTask<bool> FollowAsync(PlayerSnapshot player, CancellationToken cancellationToken = default);
    ValueTask<bool> ConfigureAsync(WorldBotMode mode, PlayerSnapshot? target = null, BotMiningArea? area = null, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default);
    ValueTask<bool> DuelAsync(Guid opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default);
    ValueTask<bool> DuelPlayerAsync(PlayerSnapshot opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default);
    ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default);
    ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default);
    ValueTask<bool> StopAsync(CancellationToken cancellationToken = default);
}

public interface IWorldBotService
{
    WorldId World { get; }
    ValueTask<IWorldBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<WorldBotSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default);
    ValueTask<IWorldBot?> FindAsync(Guid id, CancellationToken cancellationToken = default);
}
