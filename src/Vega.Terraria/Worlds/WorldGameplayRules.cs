using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public enum WorldPvpMode { Normal, Always, PvpWithNoTeam, Disabled }

public sealed record WorldGameplayRules(WorldPvpMode PvpMode = WorldPvpMode.Normal,
    int RespawnSeconds = 0, int RespawnBossSeconds = 0, int ReservedSlots = 0)
{
    public BuildProtectionState? BuildProtection { get; init; }
    public Dictionary<string, string>? CommandAliases { get; init; }
    public bool FixRussianCommandLayout { get; init; }
    public bool DisableSpectate { get; init; }
    public bool DisableTombstones { get; init; }
    public bool SealDressers { get; init; }
    public bool TeleportByPing { get; init; }
    public PersonalNpcLoot? PersonalNpcLoot { get; init; }
    public TownNpcSettings? TownNpcs { get; init; }
    public bool ForceSoftcore { get; init; }
    /// <summary>Match the incoming character's Journey bit to this world for the current session.</summary>
    public bool SupportJourneyClients { get; init; }
    public WorldPvpRestrictions? PvpRestrictions { get; init; }
    /// <summary>Measured native wiring work allowed per second of wall time. Zero disables the guard.</summary>
    public int WiringWorkBudgetMillisecondsPerSecond { get; init; } = 250;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<WorldPvpMode>(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static WorldGameplayRules Load(string path, WorldId world)
    {
        if (!File.Exists(path)) return new();
        using var input = File.OpenRead(path);
        var rules = JsonSerializer.Deserialize<Dictionary<string, WorldGameplayRules>>(input, Json)
            ?? throw new InvalidDataException(ServerText("Empty world-rules.json."));
        foreach (var (id, rule) in rules)
        {
            rule?.BuildProtection?.Validate();
            rule?.PvpRestrictions?.Validate();
            rule?.PersonalNpcLoot?.Validate();
            if (rule?.CommandAliases is { } aliases) PlayerCommandNames.ParseAliases(aliases);
            if (rule is null || rule.PvpRestrictions is not null && rule.PvpMode != WorldPvpMode.Normal ||
                rule.WiringWorkBudgetMillisecondsPerSecond is < 0 or > 1000 ||
                rule.RespawnSeconds is < 0 or > 86400 ||
                rule.RespawnBossSeconds is < 0 or > 86400 || rule.ReservedSlots is < 0 or > 254)
                throw new InvalidDataException(ServerText($"Invalid gameplay settings for world '{id}' in world-rules.json."));
        }
        return rules.GetValueOrDefault(world.Value) ?? rules.GetValueOrDefault("*") ?? new();
    }
    public static void SavePrimaryBuildProtection(string path, BuildProtectionState settings)
    {
        settings.Validate();
        SaveSetting(path, WorldId.Primary, "buildProtection", JsonSerializer.SerializeToNode(settings, Json)!);
    }

    internal static void SaveTownNpcs(string path, WorldId world, TownNpcSettings settings) =>
        SaveSetting(path, world, "townNpcs", JsonSerializer.SerializeToNode(settings, Json)!);

    // Both management commands edit the same file. Serialize the read/replace pair.
    private static readonly Lock SettingsWrite = new();

    private static void SaveSetting(string path, WorldId world, string key, JsonNode value)
    {
        using var guard = SettingsWrite.EnterScope();
        var nodes = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), nodes) as JsonObject
            ?? throw new InvalidDataException(ServerText("Empty world-rules.json.")) : new JsonObject(nodes);
        var section = root[world.Value] ??= root["*"]?.DeepClone() ?? new JsonObject(nodes);
        section[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
            {
                using (var writer = new Utf8JsonWriter(stream, new() { Indented = true })) root.WriteTo(writer);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

}
