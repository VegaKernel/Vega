
namespace Vega.PluginSdk;

/// <summary>
/// Managed JSON configuration owned by a plugin. Configuration files live under the plugin's
/// dedicated configuration directory and are loaded, validated and replaced atomically by Vega.
/// </summary>
public interface IPluginConfiguration
{
    /// <summary>Gets the directory containing this plugin's managed settings files.</summary>
    string Directory { get; }

    /// <summary>Loads or creates config.json using the type's default values, with optional validation.</summary>
    IPluginConfig<T> Use<T>(string fileName = "config.json", Func<T, string?>? validate = null) where T : new() =>
        Use(fileName, static () => new T(), validate);

    /// <summary>Opens a typed JSON configuration using the supplied defaults and optional validation callback.</summary>
    /// <param name="fileName">JSON file name within this plugin's configuration directory.</param>
    /// <param name="defaults">Creates the initial configuration when the file is missing.</param>
    /// <param name="validate">Returns an error message for an invalid value, or null to accept it.</param>
    IPluginConfig<T> Use<T>(
        string fileName,
        Func<T> defaults,
        Func<T, string?>? validate = null);
}

/// <summary>A strongly typed configuration file managed for the lifetime of a plugin.</summary>
public interface IPluginConfig<T>
{
    /// <summary>Gets the name of the managed JSON file.</summary>
    string FileName { get; }

    /// <summary>Gets the value from the last successful load or save.</summary>
    T Current { get; }

    /// <summary>Re-reads the file from disk, validates it and updates <see cref="Current"/>.</summary>
    T Reload();

    /// <summary>Atomically writes the supplied value and makes it current.</summary>
    void Save(T value);

    /// <summary>Atomically persists the current value.</summary>
    void Save();

    /// <summary>Reloads and validates the file on a bounded background worker.</summary>
    ValueTask<T> ReloadAsync(CancellationToken cancellationToken = default);

    /// <summary>Atomically persists the supplied value on a background worker.</summary>
    ValueTask SaveAsync(T value, CancellationToken cancellationToken = default);

    /// <summary>Persists the current value on a background worker.</summary>
    ValueTask SaveAsync(CancellationToken cancellationToken = default);
}
