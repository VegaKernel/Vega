using System.Diagnostics.CodeAnalysis;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>
/// Curated capabilities available to a Vega plugin. This is a fixed facade,
/// not a service locator and not a runtime implementation surface.
/// </summary>
public interface IVegaPluginContext
{
    /// <summary>Registers server commands for this activation and exposes the command catalog.</summary>
    IPluginCommands Commands { get; }
    /// <summary>Builds messages using this plugin's translation catalogs and the recipient's language.</summary>
    IPluginLocalization Localization => throw new NotSupportedException("Plugin localization is unavailable.");

    /// <summary>Reads online player snapshots and performs session-bound player operations.</summary>
    IPluginPlayers Players { get; }

    /// <summary>Observes per-player packet activity and registers inbound packet policies.</summary>
    IPluginPackets Packets => throw new NotSupportedException("Inbound packet accounting is unavailable in this host.");

    /// <summary>Curated immutable-snapshot access to the world hosted by this process.</summary>
    IPluginWorld World => throw new NotSupportedException("World access is unavailable in this host.");

    /// <summary>Game-thread notifications. Subscriptions detach automatically on unload.</summary>
    IPluginWorldEvents WorldEvents => throw new NotSupportedException("World gameplay events are unavailable in this host.");

    /// <summary>Observes authenticated sessions, public chat and completed player commands.</summary>
    IPluginActivity Activity => throw new NotSupportedException("Player activity observations are unavailable in this host.");

    /// <summary>Queries accounts and permissions and performs delegated group changes.</summary>
    IPluginIdentity Identity => throw new NotSupportedException("Identity queries are unavailable in this host.");
    /// <summary>Reads player session and playtime statistics.</summary>
    IPluginStatistics Statistics => throw new NotSupportedException("Player statistics are unavailable in this host.");
    /// <summary>Reads the public warp directory for the hosted world.</summary>
    IPluginWarps Warps => throw new NotSupportedException("Warp queries are unavailable in this host.");

    /// <summary>Publishes and calls versioned services shared between plugins.</summary>
    IPluginServices Services => throw new NotSupportedException("Inter-plugin services are unavailable in this host.");
    /// <summary>Reads and conditionally writes database documents owned by this plugin.</summary>
    IPluginData Data => throw new NotSupportedException("Plugin database storage is unavailable in this host.");
    /// <summary>Registers or discovers currency providers used by NPC shops.</summary>
    IPluginNpcEconomy NpcEconomy => throw new NotSupportedException("Named NPC economy providers are unavailable in this host.");
    /// <summary>Registers operations on the server's administrative REST interface.</summary>
    IPluginRest Rest => throw new NotSupportedException("Plugin REST operations are unavailable in this host.");
    /// <summary>Adds plugin-owned pages to the operator's terminal interface.</summary>
    IPluginWindows Windows => throw new NotSupportedException("Operator windows are unavailable in this host.");
    /// <summary>Exchanges versioned notifications with other servers.</summary>
    IPluginCluster Cluster => throw new NotSupportedException("Plugin cluster notifications are unavailable in this host.");

    /// <summary>Schedules work through the host for the lifetime of this activation.</summary>
    IPluginTasks Tasks { get; }
    /// <summary>Plugin-owned disposable resources, retired with this activation.</summary>
    IPluginResources Resources => throw new NotSupportedException("Resource ownership is unavailable in this host.");

    /// <summary>Managed plugin configuration with typed load, validation, reload and atomic save.</summary>
    IPluginConfiguration Configuration { get; }

    /// <summary>Arbitrary plugin-owned data files. Use <see cref="Configuration"/> for settings.</summary>
    IPluginStorage Storage { get; }

    /// <summary>Writes entries to the operations log on behalf of this plugin.</summary>
    IPluginLog Log { get; }

    /// <summary>Sandbox discovery and lifecycle control supplied by the host.</summary>
    IPluginSandboxes Sandboxes { get; }

    /// <summary>
    /// Process-internal diagnostics. The host always supplies a context; its capabilities may be None
    /// unless DEBUG API access is enabled for this plugin.
    /// </summary>
    IVegaDebugContext Debug { get; }
}

/// <summary>Registers commands and reads command metadata from the host.</summary>
public interface IPluginCommands
{
    /// <summary>Registers a command until the plugin is unloaded.</summary>
    void Register(ICommandHandler handler);

    /// <summary>Reports whether the host exposes its command catalog.</summary>
    bool CatalogAvailable => false;

    /// <summary>Detached descriptors, including registrations from other plugins. Not an authorization grant or executable handle.</summary>
    IReadOnlyList<CommandDescriptor> Snapshot() => [];
}

/// <summary>Provides snapshots of connected players and operations on their sessions.</summary>
public interface IPluginPlayers
{
    /// <summary>Gets snapshots of the players currently online.</summary>
    IReadOnlyList<PlayerSnapshot> Online { get; }

    /// <summary>Optimistic, game-thread-dispatched access to player inventory.</summary>
    IPluginPlayerInventory Inventory => throw new NotSupportedException("Player inventory is unavailable in this host.");

    /// <summary>Gets native player actions for the observed session.</summary>
    IPluginPlayerActions Actions => throw new NotSupportedException("Player actions are unavailable in this host.");

    /// <summary>Attempts to read the current player snapshot for a slot.</summary>
    bool TryGet(PlayerId id, [NotNullWhen(true)] out PlayerSnapshot? player);

    /// <summary>Attempts to find an online player by exact name.</summary>
    bool TryFindExact(string name, [NotNullWhen(true)] out PlayerSnapshot? player);

    /// <summary>Reads redacted metadata only while the observed world and native session still match.</summary>
    bool TryGetConnectionSummary(PlayerSnapshot expected, out PlayerConnectionSummary? summary)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.SessionId is { } session && TryGet(expected.Id, out var current) && current is not null &&
            current.SessionId == session && current.WorldId == expected.WorldId)
        {
            summary = new(current.Id, session, current.WorldId, current.Platform, current.ConnectedAt, current.Connection?.LoginPhase);
            return true;
        }

        summary = null;
        return false;
    }

    /// <summary>Counts reported platforms among current sessions in the specified world, including Unknown.</summary>
    IReadOnlyList<PlayerPlatformCount> SnapshotPlatformCounts(WorldId worldId) => PlayerPlatformStatistics.Snapshot(Online, worldId);

    /// <summary>Sends a message through a host-tracked player operation.</summary>
    void Message(PlayerId id, string message);

    /// <summary>Send only to the observed session, including when work is dispatched later.</summary>
    void Message(PlayerSnapshot player, string message) => throw new NotSupportedException("Session-bound messaging is unavailable.");

    /// <summary>Sends a message to the player occupying the specified slot and returns the delivery result.</summary>
    ValueTask<PlayerOperationResult> MessageAsync(
        PlayerId id,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a message only if the observed player session is still current.</summary>
    ValueTask<PlayerOperationResult> MessageAsync(PlayerSnapshot player, string message, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());

    /// <summary>Requests disconnection of the player in the specified slot with the supplied reason.</summary>
    ValueTask<PlayerOperationResult> KickAsync(
        PlayerId id,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>Disconnect only the originally observed session.</summary>
    ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());

    /// <summary>Requests a teleport for the player in the specified slot to a world position.</summary>
    ValueTask<PlayerOperationResult> TeleportAsync(
        PlayerId id,
        PlayerPosition destination,
        CancellationToken cancellationToken = default);

    /// <summary>Move only the originally observed session in its hosted world.</summary>
    ValueTask<PlayerOperationResult> TeleportAsync(PlayerSnapshot player, PlayerPosition destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());

    /// <summary>Registers a game-thread player-join callback for this plugin lifetime.</summary>
    void OnJoined(Action<PlayerSessionOpened> handler);

    /// <summary>Registers a game-thread player-leave callback for this plugin lifetime.</summary>
    void OnLeft(Action<PlayerSessionClosed> handler);

    /// <summary>Game-thread player entry into the native world, bound to an exact session.</summary>
    void OnEnteredWorld(Action<PlayerSnapshot> handler) => throw new NotSupportedException("World-entry events are unavailable.");

    /// <summary>Game-thread notification before the native character/session is reset.</summary>
    void OnClosing(Action<PlayerSessionClosed> handler) => throw new NotSupportedException("Pre-reset events are unavailable.");
}

/// <summary>Tracks disposable resources for cleanup when this plugin activation ends.</summary>
public interface IPluginResources
{
    /// <summary>Transfers ownership of a resource to the activation. Register each resource once.</summary>
    T Own<T>(T resource) where T : class, IDisposable;

    /// <summary>Transfers ownership of an asynchronous resource to the activation.</summary>
    T OwnAsync<T>(T resource) where T : class, IAsyncDisposable;

    /// <summary>Registers cleanup executed after callback/task drain, in reverse registration order.</summary>
    void OnCleanup(Action cleanup);
}

/// <summary>Schedules host-tracked game-thread and background work for this plugin.</summary>
public interface IPluginTasks
{
    /// <summary>Runs I/O once and reports whether its result was applied on the game thread.</summary>
    Task<PluginTaskOutcome> RunIoAsync<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply)
        => Task.FromResult(PluginTaskOutcome.NotAdmitted);

    /// <summary>Runs bounded CPU work once and reports whether its result was applied on the game thread.</summary>
    Task<PluginTaskOutcome> RunCpuAsync<T>(string name, Func<CancellationToken, T> compute, Action<T> apply)
        => Task.FromResult(PluginTaskOutcome.NotAdmitted);

    /// <summary>Queues one action on the authoritative game thread.</summary>
    bool Post(string name, Action action);

    /// <summary>
    /// Runs a repeating action on the game thread. Scheduling and cancellation are owned by the host.
    /// </summary>
    void Every(string name, TimeSpan interval, Action action);

    /// <summary>
    /// Starts genuine asynchronous I/O outside the game thread and applies its result on the game thread.
    /// The host cancels and joins the operation during unload.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host could not admit the operation. Use TryRunIo to handle backpressure.</exception>
    void RunIo<T>(
        string name,
        Func<CancellationToken, ValueTask<T>> operation,
        Action<T> apply);

    /// <summary>Attempts to start I/O using the activation and server budgets. Returns false when
    /// either budget is full or the activation is retiring. Results run on the game thread.</summary>
    bool TryRunIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply);

    /// <summary>Admits bounded CPU work on a detached input; publishes the result on the game thread.
    /// Returns false under load or retirement. Do not capture mutable Terraria state. Respect cancellation.</summary>
    bool TryRunCpu<T>(string name, Func<CancellationToken, T> compute, Action<T> apply) => false;
}

/// <summary>Terminal outcome of host-tracked work. Only NotAdmitted guarantees the worker never started.</summary>
public enum PluginTaskOutcome
{
    /// <summary>The game-thread callback returned successfully.</summary>
    Applied,
    /// <summary>The host declined to start the worker.</summary>
    NotAdmitted,
    /// <summary>The worker completed but the game thread could not accept its result.</summary>
    DeliveryUnavailable,
    /// <summary>The activation retired before the result was applied.</summary>
    Retired,
    /// <summary>The worker or its game-thread callback threw an exception.</summary>
    Failed
}

/// <summary>Reads and writes JSON files in this plugin's data directory.</summary>
public interface IPluginStorage
{
    /// <summary>Gets the data directory allocated to the plugin.</summary>
    string DataDirectory { get; }

    /// <summary>Reads a JSON data file using the supplied defaults and optional validation.</summary>
    T LoadJson<T>(string fileName, Func<T> defaults, Func<T, string?>? validate = null);

    /// <summary>Writes a value to a JSON file in the plugin's data directory.</summary>
    void SaveJson<T>(string fileName, T value);
}

/// <summary>Writes plugin-scoped messages to the server operations log.</summary>
public interface IPluginLog
{
    /// <summary>Records a message at the specified level with optional exception details.</summary>
    void Write(OperationsLogLevel level, string message, Exception? exception = null);
}
