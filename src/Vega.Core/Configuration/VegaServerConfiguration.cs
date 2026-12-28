using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;

namespace Vega.Core.Configuration;

public sealed record VegaServerConfiguration(
    string? WorldPath,
    int? Port,
    int? MaximumPlayers,
    string? Password,
    string? DefaultCulture,
    string? UiMode,
    bool? WorldCacheEnabled,
    int? DefaultSpawnRate = null,
    int? DefaultMaximumSpawns = null,
    bool MentionsEnabled = true,
    bool UuidLoginEnabled = true,
    bool DisableHardmode = false,
    string? ChatFormat = null)
{
    public string? ConsoleLogLevel { get; init; }
}

public sealed record EffectiveConfigurationValue(string DisplayValue, string Source);

public sealed record EffectiveVegaServerConfiguration(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, EffectiveConfigurationValue> Values,
    WorldSpawnDefaults SpawnDefaults,
    bool MentionsEnabled = true,
    bool UuidLoginEnabled = true,
    bool DisableHardmode = false,
    CompositeFormat? ChatFormat = null)
{
    public OperationsLogLevel ConsoleLogLevel { get; init; } = OperationsLogLevel.Information;
}

public sealed class VegaServerConfigurationState
{
    private readonly string path;
    private readonly string[] commandLine;
    private readonly Func<string, string?> environment;

    public VegaServerConfigurationState(
        string path,
        IEnumerable<string> commandLine,
        Func<string, string?>? environment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(commandLine);
        this.path = path;
        this.commandLine = commandLine.ToArray();
        this.environment = environment ?? Environment.GetEnvironmentVariable;
        Current = VegaServerConfigurationStore.Compose(path, this.commandLine, this.environment);
    }

    public string Path => path;

    public EffectiveVegaServerConfiguration Current { get; }

    public string SaveListenerDefaults(int port, int maximumPlayers)
    {
        if (port is < 1 or > 65535 || maximumPlayers is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(port), GetText("Port must be 1–65535 and maximum players 1–255."));

        bool exists = File.Exists(path);
        var nodeOptions = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        var document = exists
            ? JsonNode.Parse(File.ReadAllText(path), nodeOptions) as JsonObject ?? throw new InvalidDataException(GetText("Invalid server configuration."))
            : new JsonObject(nodeOptions);
        document["port"] = port;
        document["maximumPlayers"] = maximumPlayers;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
                JsonSerializer.Serialize(file, document, new JsonSerializerOptions { WriteIndented = true });
            var effective = VegaServerConfigurationStore.Compose(temporary, commandLine, environment);
            if (exists) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            return GetText($"Saved for restart. Effective port {effective.Values["port"].DisplayValue}, maximum players {effective.Values["maxPlayers"].DisplayValue}.");
        }
        finally { File.Delete(temporary); }
    }

    public EffectiveVegaServerConfiguration Validate() =>
        VegaServerConfigurationStore.Compose(path, commandLine, environment);
}

public static class VegaServerConfigurationStore
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    public static EffectiveVegaServerConfiguration Compose(
        string path,
        IReadOnlyList<string> commandLine,
        Func<string, string?> environment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(environment);

        VegaServerConfiguration file = LoadFile(path);
        var level = OperationsLogLevel.Information;
        if (file.ConsoleLogLevel is { } name && (!Enum.TryParse(name, true, out level) ||
            !level.ToString().Equals(name, StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(level)))
            throw new InvalidDataException("consoleLogLevel must be Trace, Debug, Information, Warning, Error or Critical.");
        var arguments = commandLine.ToList();
        var values = new Dictionary<string, EffectiveConfigurationValue>(StringComparer.OrdinalIgnoreCase);
        values["consoleLogLevel"] = new(level.ToString(), file.ConsoleLogLevel is null ? "Vega/default" : "config/server.json");
        var defaults = new WorldSpawnDefaults();
        var spawn = new WorldSpawnDefaults(file.DefaultSpawnRate ?? defaults.DefaultSpawnRate, file.DefaultMaximumSpawns ?? defaults.DefaultMaximumSpawns);
        if (!spawn.IsValid) throw new InvalidDataException(GetText("defaultSpawnRate must be 0..60000 and defaultMaximumSpawns must be 0..200."));
        values["defaultSpawnRate"] = new(spawn.DefaultSpawnRate.ToString(CultureInfo.InvariantCulture), file.DefaultSpawnRate.HasValue ? "config/server.json" : "Vega/default");
        values["defaultMaximumSpawns"] = new(spawn.DefaultMaximumSpawns.ToString(CultureInfo.InvariantCulture), file.DefaultMaximumSpawns.HasValue ? "config/server.json" : "Vega/default");

        ApplyString(arguments, values, "world", "-world", "VEGA_WORLD", file.WorldPath, environment);
        ApplyInt(arguments, values, "port", "-port", "VEGA_PORT", file.Port, environment, 1, 65535);
        ApplyInt(arguments, values, "maxPlayers", "-maxplayers", "VEGA_MAX_PLAYERS", file.MaximumPlayers, environment, 1, 255);
        ApplyString(arguments, values, "password", "-password", "VEGA_PASSWORD", file.Password, environment, secret: true);
        ApplyCulture(arguments, values, file.DefaultCulture, environment);
        ApplyString(arguments, values, "ui", "--vega-ui", "VEGA_UI", file.UiMode, environment, equalsSyntax: true);
        ApplyBoolean(arguments, values, "worldCache", "--vega-world-image", "VEGA_WORLD_IMAGE", file.WorldCacheEnabled, environment);

        return new EffectiveVegaServerConfiguration(
            Array.AsReadOnly(arguments.ToArray()),
            new Dictionary<string, EffectiveConfigurationValue>(values, StringComparer.OrdinalIgnoreCase), spawn, file.MentionsEnabled, file.UuidLoginEnabled, file.DisableHardmode, ParseChatFormat(file.ChatFormat))
            { ConsoleLogLevel = level };
    }

    private static CompositeFormat? ParseChatFormat(string? format)
    {
        if (format is null) return null;
        if (string.IsNullOrWhiteSpace(format) || format.Length > 256 ||
            !Regex.IsMatch(format, @"\A(?:[^{}\p{Cc}]|\{[0-4]\}|\{\{|\}\})+\z", RegexOptions.CultureInvariant))
            throw new InvalidDataException(GetText("chatFormat must be a single line of up to 256 characters using placeholders numbered 0 to 4 or doubled braces."));
        return CompositeFormat.Parse(format);
    }

    /// <summary>Choose the language for startup diagnostics and offline commands before validating other settings.</summary>
    public static string ReadMessageCulture(string path)
    {
        try
        {
            string? language = Environment.GetEnvironmentVariable("VEGA_DEFAULT_CULTURE");
            if (string.IsNullOrWhiteSpace(language)) language = LoadFile(path).DefaultCulture;
            return string.IsNullOrWhiteSpace(language) ? "ru-RU" : CultureInfo.GetCultureInfo(language.Trim()).Name;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or CultureNotFoundException)
        {
            // Validation will report the original configuration error after the catalogs are available.
            return "en-US";
        }
    }

    private static VegaServerConfiguration LoadFile(string path)
    {
        if (!File.Exists(path))
        {
            return new VegaServerConfiguration(null, null, null, null, null, null, null);
        }

        try
        {
            return JsonSerializer.Deserialize<VegaServerConfiguration>(
                File.ReadAllText(path),
                SerializerOptions) ?? throw new InvalidDataException(
                GetText($"Server configuration '{System.IO.Path.GetFullPath(path)}' contains JSON null."));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                GetText($"Server configuration '{System.IO.Path.GetFullPath(path)}' is invalid JSON: {ex.Message}"),
                ex);
        }
    }

    private static void ApplyString(
        List<string> arguments,
        Dictionary<string, EffectiveConfigurationValue> values,
        string name,
        string option,
        string environmentName,
        string? fileValue,
        Func<string, string?> environment,
        bool secret = false,
        bool equalsSyntax = false)
    {
        if (TryReadCommandLine(arguments, option, out string? commandLineValue))
        {
            values[name] = new EffectiveConfigurationValue(secret ? "<set>" : commandLineValue!, "command-line");
            return;
        }

        string? environmentValue = environment(environmentName);
        string? value = !string.IsNullOrWhiteSpace(environmentValue) ? environmentValue : fileValue;
        if (string.IsNullOrWhiteSpace(value))
        {
            values[name] = new EffectiveConfigurationValue("<default>", "Terraria/default");
            return;
        }

        string source = !string.IsNullOrWhiteSpace(environmentValue) ? $"environment:{environmentName}" : "config/server.json";
        if (equalsSyntax)
        {
            arguments.Add($"{option}={value.Trim()}");
        }
        else
        {
            arguments.Add(option);
            arguments.Add(value.Trim());
        }

        values[name] = new EffectiveConfigurationValue(secret ? "<set>" : value.Trim(), source);
    }

    private static void ApplyInt(
        List<string> arguments,
        Dictionary<string, EffectiveConfigurationValue> values,
        string name,
        string option,
        string environmentName,
        int? fileValue,
        Func<string, string?> environment,
        int minimum,
        int maximum)
    {
        if (TryReadCommandLine(arguments, option, out string? commandLineValue))
        {
            int parsed = ParseInt(name, commandLineValue, minimum, maximum);
            values[name] = new EffectiveConfigurationValue(parsed.ToString(CultureInfo.InvariantCulture), "command-line");
            return;
        }

        string? rawEnvironment = environment(environmentName);
        int? value = !string.IsNullOrWhiteSpace(rawEnvironment)
            ? ParseInt(name, rawEnvironment, minimum, maximum)
            : fileValue;
        if (value is null)
        {
            values[name] = new EffectiveConfigurationValue("<default>", "Terraria/default");
            return;
        }

        if (value < minimum || value > maximum)
        {
            throw new InvalidDataException(
                GetText($"Configuration property '{name}' must be between {minimum} and {maximum}; got {value}."));
        }

        arguments.Add(option);
        arguments.Add(value.Value.ToString(CultureInfo.InvariantCulture));
        values[name] = new EffectiveConfigurationValue(
            value.Value.ToString(CultureInfo.InvariantCulture),
            !string.IsNullOrWhiteSpace(rawEnvironment) ? $"environment:{environmentName}" : "config/server.json");
    }

    private static void ApplyCulture(
        List<string> arguments,
        Dictionary<string, EffectiveConfigurationValue> values,
        string? fileValue,
        Func<string, string?> environment)
    {
        string? rawEnvironment = environment("VEGA_DEFAULT_CULTURE");
        string? value = !string.IsNullOrWhiteSpace(rawEnvironment) ? rawEnvironment : fileValue;
        if (string.IsNullOrWhiteSpace(value))
        {
            values["defaultCulture"] = new EffectiveConfigurationValue("ru-RU", "Vega/default");
            return;
        }

        ValidateCulture(value);
        values["defaultCulture"] = new EffectiveConfigurationValue(
            value,
            !string.IsNullOrWhiteSpace(rawEnvironment) ? "environment:VEGA_DEFAULT_CULTURE" : "config/server.json");
    }

    private static void ApplyBoolean(
        List<string> arguments,
        Dictionary<string, EffectiveConfigurationValue> values,
        string name,
        string option,
        string environmentName,
        bool? fileValue,
        Func<string, string?> environment)
    {
        if (TryReadCommandLine(arguments, option, out string? commandLineValue))
        {
            bool parsed = ParseBoolean(name, commandLineValue);
            values[name] = new EffectiveConfigurationValue(parsed ? "on" : "off", "command-line");
            return;
        }

        string? rawEnvironment = environment(environmentName);
        bool? value = !string.IsNullOrWhiteSpace(rawEnvironment)
            ? ParseBoolean(name, rawEnvironment)
            : fileValue;
        if (value is null)
        {
            values[name] = new EffectiveConfigurationValue("on", "Vega/default");
            return;
        }

        arguments.Add($"{option}={(value.Value ? "on" : "off")}");
        values[name] = new EffectiveConfigurationValue(
            value.Value ? "on" : "off",
            !string.IsNullOrWhiteSpace(rawEnvironment) ? $"environment:{environmentName}" : "config/server.json");
    }

    private static bool TryReadCommandLine(
        IReadOnlyList<string> arguments,
        string option,
        out string? value)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = argument[(option.Length + 1)..];
                return true;
            }

            if (string.Equals(argument, option, StringComparison.OrdinalIgnoreCase) && index + 1 < arguments.Count)
            {
                value = arguments[index + 1];
                return true;
            }
        }

        value = null;
        return false;
    }

    private static int ParseInt(string name, string? value, int minimum, int maximum)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
            parsed < minimum || parsed > maximum)
        {
            throw new InvalidDataException(
                GetText($"Configuration property '{name}' must be an integer between {minimum} and {maximum}; got '{value}'."));
        }

        return parsed;
    }

    private static bool ParseBoolean(string name, string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "on" or "yes" => true,
        "0" or "false" or "off" or "no" => false,
        _ => throw new InvalidDataException(
            GetText($"Configuration property '{name}' must be on/off or true/false; got '{value}'."))
    };

    private static void ValidateCulture(string value)
    {
        try
        {
            _ = CultureInfo.GetCultureInfo(value);
        }
        catch (CultureNotFoundException ex)
        {
            throw new InvalidDataException(
                GetText($"Configuration property 'defaultCulture' contains unknown culture '{value}'."),
                ex);
        }
    }
}
