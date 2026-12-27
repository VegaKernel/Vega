namespace Vega.Contracts.Worlds;

/// <summary>Native tile IDs chosen for each ore tier in this world. A negative ID means the tier is not selected yet.</summary>
public readonly record struct WorldOreTiers(int Copper, int Iron, int Silver, int Gold, int Cobalt, int Mythril, int Adamantite);

public sealed record WorldEnvironmentSnapshot(
    WorldId WorldId,
    int WidthTiles,
    int HeightTiles,
    int SpawnTileX,
    int SpawnTileY,
    bool IsDaytime,
    double TimeTicks,
    int MoonPhase,
    bool BloodMoon,
    bool Eclipse,
    bool Raining,
    float RainIntensity,
    float WindSpeed,
    bool Hardmode,
    DateTimeOffset CapturedAt)
{
    /// <summary>Persistent identity embedded in the loaded world file; distinct from the runtime context.</summary>
    public Guid? FileIdentity { get; init; }
    /// <summary>Creation timestamp stored by Terraria in this world file.</summary>
    public DateTime? FileCreationTime { get; init; }
    /// <summary>The numeric worldID stored in the .wld and used by legacy TShock history tables.</summary>
    public int? NativeWorldId { get; init; }
    /// <summary>Ore variants captured on the game thread, when available from this world.</summary>
    public WorldOreTiers? OreTiers { get; init; }
    public string? Name { get; init; }
    public int? Seed { get; init; }
    public int? GameMode { get; init; }
    public WorldTilePosition? Dungeon { get; init; }
    public int? DefaultSpawnRate { get; init; }
    public int? DefaultMaxSpawns { get; init; }
    public bool ForceHalloween { get; init; }
    public bool ForceChristmas { get; init; }
    /// <summary>Whether Terraria's shared time-freeze power is currently enabled.</summary>
    public bool IsTimeFrozen { get; init; }
    public IReadOnlyList<NativeWorldEvent> NativeEvents { get; init; } = [];
}

public sealed record WorldEnvironmentPatch(
    bool? IsDaytime = null,
    double? TimeTicks = null,
    int? MoonPhase = null,
    bool? BloodMoon = null,
    bool? Eclipse = null,
    bool? Raining = null,
    float? RainIntensity = null,
    float? WindSpeed = null,
    WorldTilePosition? Spawn = null,
    WorldTilePosition? Dungeon = null,
    int? DefaultSpawnRate = null,
    int? DefaultMaxSpawns = null,
    int? GameMode = null,
    bool? ForceHalloween = null,
    bool? ForceChristmas = null,
    bool ClearAnglerCompletion = false,
    NativeWorldEventChange? NativeEvent = null,
    bool StartHardmode = false,
    string? ClearAnglerPlayer = null,
    bool ToggleHardmode = false)
{
    /// <summary>Atomically switch the native time-freeze power. Submit as a standalone patch.</summary>
    public bool ToggleTimeFreeze { get; init; }
}

public enum NativeWorldEvent { SlimeRain, Sandstorm, PumpkinMoon, FrostMoon, GoblinArmy, SnowLegion, PirateInvasion, MartianMadness, Meteor, LanternNight, MeteorShower, CoinRain, FullMoon, BloodMoon, Eclipse, Rain, CurrentInvasion }
public sealed record NativeWorldEventChange(NativeWorldEvent Event, bool Enabled, bool Toggle = false, int? Wave = null)
{
    /// <summary>The TShock invasion selector ends an ongoing invasion before considering the requested type.</summary>
    public bool EndCurrentInvasionIfActive { get; init; }
}

public sealed record WorldSpawnDefaults(int DefaultSpawnRate = 600, int DefaultMaximumSpawns = 5)
{
    public bool IsValid => DefaultSpawnRate is >= 0 and <= 60000 && DefaultMaximumSpawns is >= 0 and <= 200;
}

public sealed record WorldEnvironmentMutationRequest(
    WorldId WorldId,
    WorldEnvironmentPatch Patch,
    string Actor);

public enum WorldEnvironmentMutationStatus
{
    Applied,
    Invalid,
    DispatcherUnavailable,
    Cancelled,
    Failed
}

public sealed record WorldEnvironmentMutationResult(
    WorldEnvironmentMutationStatus Status,
    WorldEnvironmentSnapshot? Snapshot = null,
    string? ErrorCode = null)
{
    public bool IsSuccess => Status == WorldEnvironmentMutationStatus.Applied;
    public bool EndedCurrentInvasion { get; init; }
}

public interface IWorldEnvironmentService
{
    ValueTask<int?> GetBestiaryKillCountAsync(WorldId world, int npcNetId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<int?>(null);
    ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default);

    ValueTask<WorldEnvironmentMutationResult> PatchAsync(
        WorldEnvironmentMutationRequest request,
        CancellationToken cancellationToken = default);
}
