using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>Read-only statistics for the exact authenticated player in the hosted world.</summary>
public interface IPluginStatistics
{
    /// <summary>Reports whether the host supplies player playtime statistics.</summary>
    bool IsAvailable { get; }
    /// <summary>Reads the playtime record for the observed player session when available.</summary>
    ValueTask<PlayerPlaytimeView?> ReadPlaytimeAsync(PlayerSnapshot player, CancellationToken cancellationToken = default);
}
