using Vega.Contracts.Scenes;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>A player session observed by this plugin activation. State is a detached snapshot;
/// actions are dispatched by the host and never target a replacement connection.</summary>
public sealed class PluginPlayer
{
    private readonly IPluginPlayers players;
    private readonly IPluginIdentity identity;
    internal PluginPlayer(PlayerSnapshot snapshot, IPluginPlayers players, IPluginIdentity identity)
    {
        Snapshot = snapshot;
        this.players = players;
        this.identity = identity;
    }

    /// <summary>Immutable state at the time of observation.</summary>
    public PlayerSnapshot Snapshot { get; }
    /// <summary>Native player slot, unique only within a world and session.</summary>
    public PlayerId Id => Snapshot.Id;
    /// <summary>Observed character name.</summary>
    public string Name => Snapshot.Name;
    /// <summary>Connection identity.</summary>
    public PlayerSessionId? SessionId => Snapshot.SessionId;
    /// <summary>Hosted world at the time of observation.</summary>
    public WorldId WorldId => Snapshot.WorldId;
    /// <summary>Exact observation identity for personal tile overlays and visibility layers.</summary>
    public SceneSessionObserver Observer => SceneSessionObserver.From(Snapshot);
    /// <summary>Observed position.</summary>
    public PlayerPosition Position => Snapshot.Position;
    /// <summary>Observed health.</summary>
    public int Life => Snapshot.Life;
    /// <summary>Observed maximum health.</summary>
    public int MaxLife => Snapshot.MaxLife;
    /// <summary>Whether the observed character was dead.</summary>
    public bool IsDead => Snapshot.IsDead;
    /// <summary>Whether this character had PvP enabled at the time of observation.</summary>
    public bool IsHostile => Snapshot.IsHostile;
    /// <summary>Assign this session to a native team (1–5) or leave its team (0).
    /// Server rules, character readiness and team change policies still apply.</summary>
    public ValueTask<PlayerOperationResult> SetTeamAsync(int team, CancellationToken cancellationToken = default) =>
        players.Actions.SetTeamAsync(Snapshot, team, cancellationToken);
    /// <summary>Toggle PvP on the game thread for this exact session. Forced world modes, readiness,
    /// gear restrictions and registered PvP vetoes still apply. Check the caller's permissions first.</summary>
    public ValueTask<PlayerOperationResult> TogglePvpAsync(CancellationToken cancellationToken = default) =>
        players.Actions.TogglePvpAsync(Snapshot, cancellationToken);
    /// <summary>Redacted current connection metadata, or null for a retired session.</summary>
    public PlayerConnectionSummary? ConnectionSummary => players.TryGetConnectionSummary(Snapshot, out var summary) ? summary : null;
    /// <summary>Returns the current effective IP address of this exact session, without a port.
    /// IPv4-mapped IPv6 is normalized to IPv4. Returns null if unavailable, disconnected or retired.
    /// This is sensitive connection metadata; enforce appropriate permissions before exposing it.</summary>
    public string? GetIpAddress() => players.LookupIpAddress(Snapshot);
    /// <summary>Looks up country and ASN data for the current effective address of this exact session. Returns null if unavailable, disconnected or retired.</summary>
    public IpMetadata? GetGeoIp() => players.LookupGeoIp(Snapshot);
    /// <summary>Gets the authenticated account, or null if the session is no longer authenticated.</summary>
    public PluginAccountIdentity? Account => identity.TryGetAuthenticatedAccount(Snapshot, out var account) ? account : null;
    /// <summary>Tests the current authenticated permissions of this exact session.</summary>
    public bool HasPermission(string permission) => identity.TryHasAuthenticatedPermission(Snapshot, permission, out var allowed) && allowed;
    /// <summary>Reads a fresh observation of this session, or null after disconnect.</summary>
    public PluginPlayer? Refresh() => players.TryGetSession(Id, SessionId, WorldId, out var current) ? current : null;
    /// <summary>Sends a chat message to this exact session.</summary>
    public void SendMessage(string message, ChatColor? color = null) => players.SendMessage(Snapshot, message, color);
    /// <summary>Sends a plain server message using the standard color for its severity.</summary>
    public void SendMessage(string message, MessageSeverity severity) => SendMessage(message, ChatColor.ForSeverity(severity));
    /// <summary>Sends a message in the player's selected language, using its severity color unless overridden.</summary>
    public void SendMessage(MessageDescriptor message, ChatColor? color = null) => players.SendMessage(Snapshot, message, color);
    /// <summary>Sends a message and reports whether delivery succeeded.</summary>
    public ValueTask<PlayerOperationResult> SendMessageAsync(string message, ChatColor? color = null, CancellationToken cancellationToken = default) =>
        players.SendMessageAsync(Snapshot, message, color, cancellationToken);
    /// <summary>Sends a plain message using the standard severity color and reports delivery.</summary>
    public ValueTask<PlayerOperationResult> SendMessageAsync(string message, MessageSeverity severity, CancellationToken cancellationToken = default) =>
        SendMessageAsync(message, ChatColor.ForSeverity(severity), cancellationToken);
    /// <summary>Sends a localized message and reports whether delivery succeeded. Severity determines the default color.</summary>
    public ValueTask<PlayerOperationResult> SendMessageAsync(MessageDescriptor message, ChatColor? color = null, CancellationToken cancellationToken = default) =>
        players.SendMessageAsync(Snapshot, message, color, cancellationToken);
    /// <summary>Sets the client's status text.</summary>
    public ValueTask<PlayerOperationResult> SetStatusTextAsync(string text, bool shadows = true, CancellationToken cancellationToken = default) =>
        players.SetStatusTextAsync(Snapshot, text, shadows, cancellationToken);
    /// <summary>Sets localized client status text.</summary>
    public ValueTask<PlayerOperationResult> SetStatusTextAsync(MessageDescriptor text, bool shadows = true, CancellationToken cancellationToken = default) =>
        players.SetStatusTextAsync(Snapshot, text, shadows, cancellationToken);
    /// <summary>Shows floating text over a visible player from the same activation to this viewer only.
    /// Supply a nonblank line of at most 256 UTF-16 code units without control characters.</summary>
    public void ShowCombatText(string text, PluginPlayer subject, ChatColor color) =>
        players.ShowCombatText(Snapshot, text, CombatTextSubject(subject), color);
    /// <summary>Shows floating text over a visible player from the same activation to this viewer only and reports whether the server applied it.
    /// The host rechecks both sessions and scene visibility at delivery. The text must be a nonblank line of at most
    /// 256 UTF-16 code units without control characters.</summary>
    public ValueTask<PlayerOperationResult> ShowCombatTextAsync(string text, PluginPlayer subject, ChatColor color,
        CancellationToken cancellationToken = default) => players.ShowCombatTextAsync(Snapshot, text, CombatTextSubject(subject), color, cancellationToken);

    private PlayerSnapshot CombatTextSubject(PluginPlayer subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (!ReferenceEquals(players, subject.players))
            throw new ArgumentException("The subject belongs to another plugin activation.", nameof(subject));
        return subject.Snapshot;
    }

    /// <summary>Disconnects this session.</summary>
    public ValueTask<PlayerOperationResult> KickAsync(string reason, CancellationToken cancellationToken = default) =>
        players.KickAsync(Snapshot, reason, cancellationToken);

    /// <summary>Ask this session's trusted Dimensions proxy to switch to a named server.</summary>
    /// <param name="serverName">Proxy server key of 1–64 ASCII letters, digits, underscores or hyphens.</param>
    /// <param name="cancellationToken">Cancels the request before dispatch.</param>
    /// <returns>Success when the request is sent. The proxy controls admission and completion.</returns>
    public ValueTask<PlayerOperationResult> RedirectToDimensionAsync(string serverName, CancellationToken cancellationToken = default) =>
        players.RedirectToDimensionAsync(Snapshot, serverName, cancellationToken);

    /// <summary>Show this player as a ghost to other observers. Omit enabled to toggle.
    /// The player's controls, damage, inventory and SSC state are unchanged. The effect ends on death,
    /// PvP activation, disconnect, world change or plugin unload.</summary>
    public async ValueTask<(PlayerOperationResult Result, bool Enabled)> SetGhostAppearanceAsync(bool? enabled = null,
        CancellationToken cancellationToken = default)
    {
        var change = await players.SetGhostModeAsync(Snapshot, enabled, false, cancellationToken).ConfigureAwait(false);
        return (change.Result, change.Mode != PlayerGhostMode.Off);
    }

    /// <summary>Toggle or set ghost mode for this living session. With SSC the player controls a native
    /// ghost. Otherwise only observers see a ghost. The result identifies the actual mode.
    /// Full ghost mode changes gameplay. Restrict this operation to trusted players.</summary>
    public ValueTask<(PlayerOperationResult Result, PlayerGhostMode Mode)> SetGhostModeAsync(bool? enabled = null,
        CancellationToken cancellationToken = default) => players.SetGhostModeAsync(Snapshot, enabled, true, cancellationToken);
    /// <summary>Moves this session within its world.</summary>
    public ValueTask<PlayerOperationResult> TeleportAsync(PlayerPosition destination, CancellationToken cancellationToken = default) =>
        players.TeleportAsync(Snapshot, destination, cancellationToken);

    internal ValueTask<PlayerOperationResult> EnterSceneAsync(ISandboxScene room, PlayerPosition spawn, CancellationToken token) =>
        players.EnterSceneAsync(Snapshot, room, spawn, token);
    /// <summary>Requests native healing; omitting the amount restores the live maximum health.</summary>
    public ValueTask<PlayerOperationResult> HealAsync(int amount = int.MaxValue, CancellationToken cancellationToken = default) =>
        players.Actions.HealAsync(Snapshot, amount, cancellationToken);
    /// <summary>Applies a named buff for the specified number of seconds.</summary>
    public ValueTask<PlayerOperationResult> BuffAsync(string buff, int seconds, CancellationToken cancellationToken = default) =>
        players.Actions.BuffAsync(Snapshot, buff, seconds, cancellationToken);
    /// <summary>Requests native death.</summary>
    public ValueTask<PlayerOperationResult> KillAsync(CancellationToken cancellationToken = default) =>
        players.Actions.KillAsync(Snapshot, cancellationToken);
    /// <summary>Requests damage to this session.</summary>
    public ValueTask<PlayerOperationResult> SlapAsync(int damage, CancellationToken cancellationToken = default) =>
        players.Actions.SlapAsync(Snapshot, damage, cancellationToken);
    /// <summary>Requests native respawn.</summary>
    public ValueTask<PlayerOperationResult> RespawnAsync(CancellationToken cancellationToken = default) =>
        players.Actions.RespawnAsync(Snapshot, cancellationToken);
    /// <summary>Refreshes the player's view of a world tile.</summary>
    public ValueTask<PlayerOperationResult> RefreshTileAsync(int x, int y, CancellationToken cancellationToken = default) =>
        players.Actions.RefreshTileAsync(Snapshot, x, y, cancellationToken);
    /// <summary>Delivers native items under the server's item restrictions.</summary>
    public ValueTask<PlayerOperationResult> GiveAsync(string item, int stack = 1, int prefix = 0, CancellationToken cancellationToken = default) =>
        players.Actions.GiveAsync(Snapshot, item, stack, prefix, cancellationToken);
    /// <summary>Delivers a custom item recipe owned by this activation.</summary>
    public ValueTask<PlayerOperationResult> GiveCustomAsync(string name, CancellationToken cancellationToken = default) =>
        players.CustomItems.GiveAsync(Snapshot, name, cancellationToken);
    /// <summary>Captures the 59 main slots of this session by default. For private banks, equipment and loadouts
    /// request <see cref="InventoryScope.Character"/> and index the result with <see cref="CharacterInventorySlots"/>.</summary>
    public ValueTask<PlayerInventorySnapshot?> CaptureInventoryAsync(CancellationToken cancellationToken = default,
        InventoryScope scope = InventoryScope.Main) => players.Inventory.CaptureAsync(Snapshot, cancellationToken, scope);

    /// <summary>Fills the selected stack to its native limit. Set <paramref name="all"/> to fill all eligible
    /// non-coin stacks in the main inventory. A changed selection, session or revision invalidates the request.
    /// Respects server item restrictions and pickup protection. Without SSC, successful delivery reserves
    /// the missing items for pickup. The snapshot reflects the inventory before client pickup.</summary>
    public ValueTask<InventoryMutationResult> RefillInventoryAsync(PlayerInventorySnapshot expected, bool all = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.SessionId != SessionId || expected.WorldId != WorldId || expected.PlayerId != Id ||
            expected.Scope != InventoryScope.Main)
            throw new ArgumentException("Use the main inventory of this player session.", nameof(expected));
        return players.Inventory.RefillAsync(expected, all, cancellationToken);
    }

    /// <summary>Show a private SSC character inventory, including equipment, loadouts and banks.
    /// Pass the ordered items and current loadout from a Character snapshot. The cursor starts empty.
    /// With editable enabled, mouse changes stay private until explicitly applied. Dispose to restore
    /// this player's own items. Returns null if unavailable. Gameplay pauses while viewing.</summary>
    public ValueTask<IInventoryPreview?> PreviewInventoryAsync(IReadOnlyList<InventoryItemSnapshot> items,
        int currentLoadout, bool editable = false, CancellationToken cancellationToken = default) =>
        players.Inventory.PreviewInventoryAsync(Snapshot, items, currentLoadout, editable, cancellationToken);

    /// <summary>Conditionally changes an inventory slot using a snapshot of this session.</summary>
    public ValueTask<InventoryMutationResult> ReplaceInventorySlotAsync(PlayerInventorySnapshot expected,
        InventorySlotReplacement replacement, CancellationToken cancellationToken = default) =>
        ReplaceInventorySlotsAsync(expected, [replacement], cancellationToken);

    /// <summary>Replaces distinct slots together, advancing the live inventory revision once.
    /// Supply a nonempty list and a snapshot from <see cref="CaptureInventoryAsync"/>. A stale revision,
    /// duplicate slot or invalid item leaves every slot unchanged. Check <see cref="PlayerInventorySnapshot.IsServerAuthoritative"/>
    /// before an exchange that requires SSC. An applied edit is already committed even if client sync reports an error.</summary>
    public ValueTask<InventoryMutationResult> ReplaceInventorySlotsAsync(PlayerInventorySnapshot expected,
        IReadOnlyList<InventorySlotReplacement> replacements, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.SessionId != SessionId || expected.WorldId != WorldId || expected.PlayerId != Id)
            throw new ArgumentException("Inventory snapshot belongs to a different player session.", nameof(expected));
        return players.Inventory.ReplaceSlotsAsync(expected, replacements, cancellationToken);
    }
}
