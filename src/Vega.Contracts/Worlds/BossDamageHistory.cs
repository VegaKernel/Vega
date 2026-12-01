namespace Vega.Contracts.Worlds;

/// <summary>Native historical credit, not an association with the player currently occupying a slot.</summary>
public sealed record BossDamageContribution(string Label, string? RecordedCharacterName, int Damage, int HitCount, int Percentage);

/// <summary>A recorded attempt with its native encounter name, duration in ticks and damage contributions.</summary>
public sealed record BossDamageAttempt(string Encounter, int DurationTicks, IReadOnlyList<BossDamageContribution> Contributions);

/// <summary>Detached recent boss encounter history for one hosted world.</summary>
public sealed record BossDamageHistorySnapshot(WorldId WorldId, IReadOnlyList<BossDamageAttempt> Attempts);

/// <summary>Reads the native boss damage tracker without exposing mutable Terraria state.</summary>
public interface IBossDamageHistory
{
    /// <summary>Copies recent native attempts, or returns null when the requested world is unavailable.</summary>
    ValueTask<BossDamageHistorySnapshot?> RecentAsync(WorldId worldId, CancellationToken cancellationToken = default);
}
