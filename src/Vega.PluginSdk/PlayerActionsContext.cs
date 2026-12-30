using Vega.Contracts.Players;
using Vega.Contracts.Items;

namespace Vega.PluginSdk;

/// <summary>Typed, native-authoritative actions on an exact player session; no raw packet access.</summary>
internal interface IPluginPlayerActions
{
    /// <summary>Reports whether the host can change player health and apply buffs.</summary>
    bool VitalsAvailable { get; }
    ValueTask<PlayerOperationResult> TogglePvpAsync(PlayerSnapshot player, CancellationToken cancellationToken);
    ValueTask<PlayerOperationResult> SetPvpAsync(PlayerSnapshot player, bool enabled, CancellationToken cancellationToken);
    /// <summary>Reports whether the host can deliver native items to players.</summary>
    bool ItemDeliveryAvailable { get; }
    /// <summary>Reports whether the host can refresh world tiles for a player session.</summary>
    bool TileRefreshAvailable { get; }
    /// <summary>Activation-local named native item recipes and optional transient world-item stats.</summary>
    IPluginCustomItems CustomItems { get; }

    /// <summary>Requests healing by the specified amount for the observed player session.</summary>
    ValueTask<PlayerOperationResult> HealAsync(PlayerSnapshot player, int amount, CancellationToken cancellationToken = default);
    /// <summary>Applies the named buff for the specified duration in seconds.</summary>
    ValueTask<PlayerOperationResult> BuffAsync(PlayerSnapshot player, string buff, int seconds, CancellationToken cancellationToken = default);
    /// <summary>Requests native death; Applied does not acknowledge the client's state transition.</summary>
    ValueTask<PlayerOperationResult> KillAsync(PlayerSnapshot player, CancellationToken cancellationToken = default);
    /// <summary>Requests the specified damage against the observed player session.</summary>
    ValueTask<PlayerOperationResult> SlapAsync(PlayerSnapshot player, int damage, CancellationToken cancellationToken = default);
    /// <summary>Requests native respawn; Applied does not acknowledge the client's state transition.</summary>
    ValueTask<PlayerOperationResult> RespawnAsync(PlayerSnapshot player, CancellationToken cancellationToken = default);
    /// <summary>Sends the current tile at the given world coordinates to this exact player session.</summary>
    ValueTask<PlayerOperationResult> RefreshTileAsync(PlayerSnapshot player, int x, int y, CancellationToken cancellationToken = default);
    /// <summary>Delivers an ordinary native item, subject to native limits and content restrictions.</summary>
    ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot player, string item, int stack = 1, int prefix = 0,
        CancellationToken cancellationToken = default);
}

/// <summary>Plugin-owned catalog of named native item recipes; lifetime and delivery are owned by the host.</summary>
public interface IPluginCustomItems
{
    /// <summary>Reports whether the host provides a catalog for this plugin's item recipes.</summary>
    bool IsAvailable { get; }
    /// <summary>Reports whether spawned world items can receive transient stat overrides.</summary>
    bool SupportsWorldItemStats { get; }
    /// <summary>Persistent server-owned virtual identities, independent of physical inventory and world-item tweaks.</summary>
    IPluginCustomItemInstances Instances { get; }
    /// <summary>Registers a definition for the current activation; duplicate names are rejected.</summary>
    void Register(CustomItemRecipe recipe);
    /// <summary>Lists the custom item recipes registered by this activation.</summary>
    IReadOnlyList<CustomItemRecipe> Snapshot();
    /// <summary>Delivers the recipe under the exact-session native constraints. WorldStats are transient world-item stats only.</summary>
    internal ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot player, string name, CancellationToken cancellationToken = default);
}
