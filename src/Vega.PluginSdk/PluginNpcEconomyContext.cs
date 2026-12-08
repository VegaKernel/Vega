using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Independent privileges for a named NPC economy provider.</summary>
public enum NpcEconomyCapability
{
    /// <summary>Read a player's balance.</summary>
    Read,
    /// <summary>Issue currency to a player.</summary>
    Credit,
    /// <summary>Reserve and finalize a debit for a native purchase.</summary>
    Debit
}

/// <summary>Registers an account wallet provider for explicit use by custom NPC actors. Vega owns activation lifetime.</summary>
public interface IPluginNpcEconomy
{
    /// <summary>Lists the NPC currency provider registrations visible to this plugin.</summary>
    IReadOnlyList<NpcEconomyProviderAddress> Snapshot();

    /// <summary>Provider must retain idempotent durable operation IDs across restarts/reloads and honor cancellation.</summary>
    void Register(string name, int version, INpcEconomyProvider provider);

    /// <summary>Registers a named provider with explicit actor-owner grants per capability. Missing grants deny access;
    /// the host checks the actual actor owner before invoking the provider. Legacy Register remains unrestricted.</summary>
    void RegisterAuthorized(string name, int version, INpcEconomyProvider provider,
        IReadOnlyDictionary<NpcEconomyCapability, IReadOnlyCollection<string>> grants);
}
