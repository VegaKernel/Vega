namespace Vega.Core.Modules;

internal sealed record PluginActivation(string Name, string DataDirectory)
{
    public Guid? Id { get; init; }
    public string? ConfigurationRoot { get; init; }
    public int FaultThreshold { get; init; } = ServerPluginHotReloadOptions.Default.FaultThreshold;
    public TimeSpan? FaultWindow { get; init; }
    public Action? OnQuarantine { get; init; }
    public IReadOnlyList<string>? AssignableGroups { get; init; }
    public IReadOnlyList<string>? SessionBenefitGroups { get; init; }
    public bool AllowAccountRecovery { get; init; }
    public bool AllowOfflineInventory { get; init; }

    public string ConfigurationDirectory =>
        Path.Combine(ConfigurationRoot ?? Path.Combine(AppContext.BaseDirectory, "config", "plugins"), SafeDirectoryName(Name));

    internal static string SafeDirectoryName(string pluginName)
    {
        char[] name = pluginName
            .Select(character => char.IsLetterOrDigit(character) || character is '.' or '-' or '_'
                ? character
                : '_')
            .ToArray();
        return name.Length == 0 ? "plugin" : new string(name);
    }
}
