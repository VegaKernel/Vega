namespace Vega.Contracts.Players;

public enum FireworkStyle { Red, Green, Blue, Yellow, Star, Spiral, Rings, Flower }

public interface IPlayerVisualOperations
{
    /// <summary>Shows single-line floating text to the exact recipient if the original subject remains visible at delivery.</summary>
    ValueTask<PlayerOperationResult> ShowCombatTextAsync(PlayerSnapshot recipient, string text, PlayerSnapshot subject,
        Messaging.ChatColor color, Scenes.ISceneVisibilityRuntime visibility, CancellationToken cancellationToken = default);
    ValueTask<PlayerOperationResult> AnnoyAsync(PlayerSnapshot player, int seconds, CancellationToken cancellationToken = default);
    ValueTask<PlayerOperationResult> FireworkAsync(PlayerSnapshot player, FireworkStyle style, CancellationToken cancellationToken = default);
}

public interface IPlayerGodModeOperations
{
    /// <summary>Toggle on null; otherwise set an explicit native power state.</summary>
    ValueTask<(PlayerOperationResult Result, bool Enabled)> SetGodModeAsync(PlayerSnapshot player, bool? enabled,
        CancellationToken cancellationToken = default);
}

/// <summary>Active presentation or gameplay mode of a living player.</summary>
public enum PlayerGhostMode { Off, Appearance, Native }

/// <summary>A ghost effect owned by one plugin activation and one exact session.</summary>
public interface IPlayerGhostAppearance
{
    ValueTask<(PlayerOperationResult Result, PlayerGhostMode Mode)> SetGhostModeAsync(PlayerSnapshot player,
        bool? enabled, bool allowNative, CancellationToken ownerLifetime, CancellationToken cancellationToken);
    bool HasNativeGhostMode(PlayerSnapshot player);
}
