using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using Vega.Contracts.Operations;

namespace Vega.Core.Networking;

public sealed record GameplayEnforcementOptions(
    bool Enabled,
    bool RejectLivingGhost,
    bool RestrictSpectateToDeadPlayers,
    int MinimumDeathIntervalMilliseconds,
    int MaximumInteractionDistanceTiles,
    string BypassPermission,
    IReadOnlyList<string> DimensionsTrustedProxies,
    GameplayActionLimits? ActionLimits = null, int MaxDamage = 20000, int MaxProjDamage = 20000,
    bool PreventDeadModification = true)
{
    public static GameplayEnforcementOptions Default { get; } = new(
        false,
        true,
        true,
        500,
        20,
        "vega.security.gameplay.bypass",
        []);

    public static GameplayEnforcementOptions Normalize(GameplayEnforcementOptions? candidate) =>
        new(
            candidate?.Enabled ?? Default.Enabled,
            candidate?.RejectLivingGhost ?? Default.RejectLivingGhost,
            candidate?.RestrictSpectateToDeadPlayers ?? Default.RestrictSpectateToDeadPlayers,
            Math.Clamp(
                candidate?.MinimumDeathIntervalMilliseconds ?? Default.MinimumDeathIntervalMilliseconds,
                0,
                60_000),
            Math.Clamp(
                candidate?.MaximumInteractionDistanceTiles ?? Default.MaximumInteractionDistanceTiles,
                0,
                200),
            string.IsNullOrWhiteSpace(candidate?.BypassPermission)
                ? Default.BypassPermission
                : candidate.BypassPermission.Trim(),
            Array.AsReadOnly((candidate?.DimensionsTrustedProxies ?? Default.DimensionsTrustedProxies)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()), candidate?.ActionLimits?.Validate(),
            ValidateDamageCap(candidate?.MaxDamage ?? Default.MaxDamage), ValidateDamageCap(candidate?.MaxProjDamage ?? Default.MaxProjDamage),
            candidate?.PreventDeadModification ?? Default.PreventDeadModification);

    private static int ValidateDamageCap(int value) => value >= 0 ? value :
        throw new InvalidDataException(GetText("Damage limits must be zero or greater."));
}

public static class GameplayEnforcementOptionsStore
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    public static GameplayEnforcementOptions Load(string path, IOperationsLogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            return File.Exists(path)
                ? GameplayEnforcementOptions.Normalize(
                    JsonSerializer.Deserialize<GameplayEnforcementOptions>(
                        File.ReadAllText(path),
                        SerializerOptions))
                : GameplayEnforcementOptions.Default;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "gameplay-enforcement",
                ServerText($"Gameplay enforcement configuration '{Path.GetFullPath(path)}' is invalid; optional rules remain disabled."),
                ex);
            return GameplayEnforcementOptions.Default;
        }
    }
}
