using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using Vega.Contracts.Sandboxes;

namespace Vega.Sandboxes;

/// <summary>Opt-in native server-side character persistence.</summary>
public sealed record PrimaryCharacterPersistenceOptions(bool Enabled = false, bool RequireLogin = false, bool RequireCharacterReady = false, bool Authoritative = false,
    SscStarterProfile? Starter = null, bool KeepPlayerAppearance = false, bool HoldGuestsAtSpawn = false)
{
    public bool EffectiveRequireCharacterReady => RequireCharacterReady || Authoritative;
    public bool GameplayGateEnabled => RequireLogin || EffectiveRequireCharacterReady;

    public static PrimaryCharacterPersistenceOptions Load(string path)
    {
        if (!File.Exists(path)) return new();
        if (new FileInfo(path).Length > 32 * 1024) throw new InvalidDataException(GetText("Primary character persistence settings file is too large."));
        var options = JsonSerializer.Deserialize<PrimaryCharacterPersistenceOptions>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException(GetText("Primary character persistence settings are empty."));
        if (options.HoldGuestsAtSpawn && !options.Enabled) throw new InvalidDataException("holdGuestsAtSpawn requires enabled=true.");
        if (options.EffectiveRequireCharacterReady && !options.Enabled)
            throw new InvalidDataException(GetText("RequireCharacterReady and Authoritative require primary character persistence to be enabled."));
        // A stock client ignores its own inventory sync when native SSC is off.
        // Enabling persistence therefore also enables native authority.
        return options with { Authoritative = options.Enabled };
    }
}
