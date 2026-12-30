using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using Vega.Contracts.Operations;

namespace Vega.Core.Modules;

public sealed record ServerPluginHotReloadOptions(
    bool Enabled,
    int DebounceMilliseconds,
    int UnloadTimeoutMilliseconds)
{
    public int StartupTimeoutMilliseconds { get; init; } = 5000;
    public int FaultThreshold { get; init; } = 5;
    public int FaultWindowSeconds { get; init; } = 60;
    /// <summary>Plugin name to explicit group names it may assign or replace. Empty means read-only identity.</summary>
    public Dictionary<string, string[]> IdentityGroupAssignments { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Permitted base and benefit groups for in-memory session grants. Does not allow account changes.</summary>
    public Dictionary<string, string[]> SessionBenefitGroups { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Trusted, primary-world account recovery providers. Never enable this for untrusted plugins.</summary>
    public string[] AccountRecoveryPlugins { get; init; } = [];
    /// <summary>Exact plugin names permitted to inspect and edit offline primary inventories.</summary>
    public string[] OfflineInventoryPlugins { get; init; } = [];
    /// <summary>Trusted account bridges and canonical commands each can invoke. A single "*" permits all commands within account permissions.</summary>
    public Dictionary<string, string[]> AccountCommands { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static ServerPluginHotReloadOptions Default { get; } = new(false, 750, 5000);

    public static ServerPluginHotReloadOptions Normalize(ServerPluginHotReloadOptions? candidate) => new(
        candidate?.Enabled ?? Default.Enabled,
        Math.Clamp(candidate?.DebounceMilliseconds ?? Default.DebounceMilliseconds, 100, 10000),
        Math.Clamp(candidate?.UnloadTimeoutMilliseconds ?? Default.UnloadTimeoutMilliseconds, 500, 30000))
    {
        StartupTimeoutMilliseconds = Math.Clamp(candidate?.StartupTimeoutMilliseconds ?? Default.StartupTimeoutMilliseconds, 500, 120000),
        FaultThreshold = Math.Clamp(candidate?.FaultThreshold ?? Default.FaultThreshold, 1, 100),
        FaultWindowSeconds = Math.Clamp(candidate?.FaultWindowSeconds ?? Default.FaultWindowSeconds, 1, 3600),
        AccountCommands = (candidate?.AccountCommands ?? new())
            .Where(entry => entry.Key.Length is > 0 and <= 255 && entry.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && entry.Value is not null)
            .GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Value is ["*"] ? ["*"] : group.Single().Value
                .Where(name => name is { Length: > 0 and <= 96 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase),
        AccountRecoveryPlugins = (candidate?.AccountRecoveryPlugins ?? []).Where(name => !string.IsNullOrWhiteSpace(name)
            && name.Length <= 255 && !name.Any(char.IsControl)).Select(name => name.Trim()).Where(name => name != "*")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        OfflineInventoryPlugins = (candidate?.OfflineInventoryPlugins ?? []).Where(name => !string.IsNullOrWhiteSpace(name)
            && name.Length <= 255 && !name.Any(char.IsControl)).Select(name => name.Trim()).Where(name => name != "*")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        IdentityGroupAssignments = NormalizeGroups(candidate?.IdentityGroupAssignments),
        SessionBenefitGroups = NormalizeGroups(candidate?.SessionBenefitGroups)
    };

    private static Dictionary<string, string[]> NormalizeGroups(Dictionary<string, string[]>? groups) =>
        (groups ?? new()).Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Value is not null)
            .GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key,
                group => group.SelectMany(entry => entry.Value).Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && !name.Any(char.IsControl) && name != "*")
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
}

public static class ServerPluginHotReloadOptionsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static ServerPluginHotReloadOptions Load(string path, IOperationsLogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            return File.Exists(path)
                ? ServerPluginHotReloadOptions.Normalize(
                    JsonSerializer.Deserialize<ServerPluginHotReloadOptions>(File.ReadAllText(path), SerializerOptions))
                : ServerPluginHotReloadOptions.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "plugin-loader",
                ServerText($"Plugin hot-reload configuration '{Path.GetFullPath(path)}' is invalid; hot reload remains disabled."),
                ex);
            return ServerPluginHotReloadOptions.Default;
        }
    }
}
