using System.Diagnostics.CodeAnalysis;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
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
    IPluginLocalization Localization { get; }

    /// <summary>Plugin-owned custom item recipes and virtual ownership ledger.</summary>
    IPluginCustomItems CustomItems => Players.CustomItems;

    /// <summary>Reads online player snapshots and performs session-bound player operations.</summary>
    IPluginPlayers Players { get; }
    /// <summary>Reads country and ASN data from the configured local GeoIP databases.</summary>
    IPluginGeoIp GeoIp { get; }

    /// <summary>Observes per-player packet activity and registers inbound packet policies.</summary>
    IPluginPackets Packets { get; }

    /// <summary>Curated immutable-snapshot access to the world hosted by this process.</summary>
    IPluginWorld World { get; }

    /// <summary>Game-thread notifications. Subscriptions detach automatically on unload.</summary>
    internal IPluginWorldEventRegistry WorldEvents { get; }

    /// <summary>Observes authenticated sessions, public chat and completed player commands.</summary>
    internal IPluginActivity Activity { get; }
    /// <summary>Chat policies, presentation and accepted messages.</summary>
    IPluginChat Chat => Activity;
    /// <summary>Authentication lifecycle and admission policies.</summary>
    IPluginAuthentication Authentication => Activity;

    /// <summary>Queries accounts and permissions and performs delegated group changes.</summary>
    IPluginIdentity Identity { get; }
    /// <summary>Reads player session and playtime statistics.</summary>
    IPluginStatistics Statistics { get; }
    /// <summary>Reads the public warp directory for the hosted world.</summary>
    IPluginWarps Warps { get; }

    /// <summary>Publishes and calls versioned services shared between plugins.</summary>
    IPluginServices Services { get; }
    /// <summary>Provider-neutral, explicitly addressed virtual economy services.</summary>
    IPluginEconomy Economy => new PluginEconomy(Services);
    /// <summary>Reads and conditionally writes database documents owned by this plugin.</summary>
    IPluginData Data { get; }
    /// <summary>Registers or discovers currency providers used by NPC shops.</summary>
    IPluginNpcEconomy NpcEconomy { get; }
    /// <summary>Registers operations on the server's administrative REST interface.</summary>
    IPluginRest Rest { get; }
    /// <summary>Adds plugin-owned pages to the operator's terminal interface.</summary>
    IPluginWindows Windows { get; }
    /// <summary>Exchanges versioned notifications with other servers.</summary>
    IPluginCluster Cluster { get; }

    /// <summary>Schedules work through the host for the lifetime of this activation.</summary>
    IPluginTasks Tasks { get; }
    /// <summary>Plugin-owned disposable resources, retired with this activation.</summary>
    IPluginResources Resources { get; }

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
    IPluginDebug Debug { get; }
}

/// <summary>Registers commands and reads command metadata from the host.</summary>
public interface IPluginCommands
{
    internal DeferredPlayerCommand? PrepareDeferredCommand(PluginCommandContext source, int argumentIndex);

    /// <summary>Command policies and completion observations.</summary>
    IPluginCommandEvents Events { get; }

    /// <summary>Registers a command until the plugin is unloaded.</summary>
    void Register(ICommandHandler handler);

    /// <summary>Registers a session-aware command delegate.</summary>
    void Register(CommandDescriptor descriptor, Func<PluginCommandContext, CancellationToken, ValueTask<CommandExecutionResult>> handler);

    /// <summary>Reports whether the host exposes its command catalog.</summary>
    bool CatalogAvailable { get; }

    /// <summary>Detached descriptors, including registrations from other plugins. Not an authorization grant or executable handle.</summary>
    IReadOnlyList<CommandDescriptor> Snapshot();
}

/// <summary>Provides snapshots of connected players and operations on their sessions.</summary>
public interface IPluginPlayers
{
    /// <summary>Gameplay notifications for player sessions.</summary>
    IPluginPlayerEvents Events { get; }
    /// <summary>Gets snapshots of the players currently online.</summary>
    IReadOnlyList<PlayerSnapshot> Snapshots { get; }
    /// <summary>Gets session-bound players currently online.</summary>
    IReadOnlyList<PluginPlayer> Online { get; }

    /// <summary>Optimistic, game-thread-dispatched access to player inventory.</summary>
    internal IPluginPlayerInventory Inventory { get; }

    /// <summary>Gets native player actions for the observed session.</summary>
    internal IPluginPlayerActions Actions { get; }
    /// <summary>Plugin-owned custom item definitions.</summary>
    internal IPluginCustomItems CustomItems => Actions.CustomItems;

    /// <summary>Attempts to read the current player snapshot for a slot.</summary>
    internal bool TryGetSnapshot(PlayerId id, [NotNullWhen(true)] out PlayerSnapshot? player);

    /// <summary>Looks up the current effective address of the exact observed player session.</summary>
    internal IpMetadata? LookupGeoIp(PlayerSnapshot player);
    /// <summary>Reads the current effective IP (without port) for the exact observed session.</summary>
    internal string? LookupIpAddress(PlayerSnapshot player);
    /// <summary>Finds the session currently occupying a player slot.</summary>
    bool TryGet(PlayerId id, [NotNullWhen(true)] out PluginPlayer? player);

    /// <summary>Attempts to find an online player by exact name.</summary>
    bool TryFindExact(string name, [NotNullWhen(true)] out PluginPlayer? player);

    /// <summary>Finds online sessions in this world by case-insensitive name prefix or numeric slot.
    /// Use <c>tsn:Alice</c> for an exact name or <c>tsi:7</c> for a slot. A plain number can match
    /// both a slot and other players' names. Check for a single match before acting on a target.</summary>
    IReadOnlyList<PluginPlayer> FindByNameOrSlot(string search);

    /// <summary>Reads redacted metadata only while the observed world and native session still match.</summary>
    bool TryGetConnectionSummary(PlayerSnapshot expected, out PlayerConnectionSummary? summary)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.SessionId is { } session && TryGetSnapshot(expected.Id, out var current) && current is not null &&
            current.SessionId == session && current.WorldId == expected.WorldId)
        {
            summary = new(current.Id, session, current.WorldId, current.Platform, current.ConnectedAt, current.Connection?.LoginPhase);
            return true;
        }

        summary = null;
        return false;
    }

    /// <summary>Counts reported platforms among current sessions in the specified world, including Unknown.</summary>
    IReadOnlyList<PlayerPlatformCount> SnapshotPlatformCounts(WorldId worldId) => PlayerPlatformStatistics.Snapshot(Snapshots, worldId);

    /// <summary>Sends text to the observed session, with optional RGB color. The host tracks delivery until unload.</summary>
    internal void SendMessage(PlayerSnapshot player, string message, ChatColor? color = null);

    /// <summary>Translates a plugin message for the observed recipient and sends it with optional RGB color.</summary>
    internal void SendMessage(PlayerSnapshot player, MessageDescriptor message, ChatColor? color = null);

    /// <summary>Sends text only if the observed player session is still current and reports the delivery result.</summary>
    internal ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, string message, ChatColor? color = null,
        CancellationToken cancellationToken = default);

    /// <summary>Formats a localized message for the recipient, revalidates the session and reports the delivery result.</summary>
    internal ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, MessageDescriptor message, ChatColor? color = null,
        CancellationToken cancellationToken = default);

    /// <summary>Sets the native status text for the exact fully connected recipient without modifying transfer progress. Empty text clears it.</summary>
    internal ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, string text, bool shadows = true,
        CancellationToken cancellationToken = default);

    /// <summary>Translates and sends status text for the recipient. The status field is shared by the client; the most recent update wins.</summary>
    internal ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, MessageDescriptor text, bool shadows = true,
        CancellationToken cancellationToken = default);

    /// <summary>Tracks delivery of floating text for this activation.</summary>
    internal void ShowCombatText(PlayerSnapshot recipient, string text, PlayerSnapshot subject, ChatColor color);

    /// <summary>Shows floating text only to the original fully connected session.</summary>
    internal ValueTask<PlayerOperationResult> ShowCombatTextAsync(PlayerSnapshot recipient, string text, PlayerSnapshot subject,
        ChatColor color, CancellationToken cancellationToken = default);

    /// <summary>Disconnect only the originally observed session.</summary>
    internal ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason, CancellationToken cancellationToken = default);

    /// <summary>Move only the originally observed session in its hosted world.</summary>
    internal ValueTask<PlayerOperationResult> TeleportAsync(PlayerSnapshot player, PlayerPosition destination, CancellationToken cancellationToken = default);
    internal ValueTask<PlayerOperationResult> EnterSceneAsync(PlayerSnapshot player, Vega.Contracts.Scenes.ISandboxScene room,
        PlayerPosition spawn, CancellationToken cancellationToken);

    /// <summary>Redirect the original session through its trusted Dimensions proxy.</summary>
    internal ValueTask<PlayerOperationResult> RedirectToDimensionAsync(PlayerSnapshot player, string serverName, CancellationToken cancellationToken);

    internal ValueTask<(PlayerOperationResult Result, PlayerGhostMode Mode)> SetGhostModeAsync(PlayerSnapshot player,
        bool? enabled, bool allowNative, CancellationToken cancellationToken);

    /// <summary>Registers a game-thread player-join callback for this plugin lifetime.</summary>
    void OnJoined(Action<PlayerSessionOpened> handler);

    /// <summary>Registers a game-thread player-leave callback for this plugin lifetime.</summary>
    void OnLeft(Action<PlayerSessionClosed> handler);

    /// <summary>Game-thread player entry into the native world, bound to an exact session.</summary>
    void OnEnteredWorld(Action<PluginPlayer> handler);

    /// <summary>Runs an entry notification on a bounded background worker. Under saturation it is skipped;
    /// use the synchronous event for mandatory immediate bookkeeping. The player is an exact session snapshot.</summary>
    void OnEnteredWorldAsync(Func<PluginPlayer, CancellationToken, ValueTask> handler);

    /// <summary>Game-thread notification before session removal. Use the session ID because the native slot may have been reassigned.</summary>
    void OnClosing(Action<PlayerSessionClosed> handler);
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
    /// <summary>Runs once after the hosted world and persistence are ready.</summary>
    void WhenReady(Func<CancellationToken, ValueTask> operation, string name = "ready") => WhenReady(name, operation);
    /// <summary>Runs background I/O periodically without overlapping executions; optionally runs once at readiness before starting the timer.</summary>
    void EveryAsync(TimeSpan interval, Func<CancellationToken, ValueTask> operation, string name = "periodic-io", bool runImmediately = false) =>
        EveryAsync(name, interval, operation, runImmediately);
    /// <summary>Queues one action on the authoritative game thread.</summary>
    bool Post(Action action, string name = "post") => Post(name, action);
    /// <summary>Runs a repeating action on the authoritative game thread.</summary>
    void Every(TimeSpan interval, Action action, string name = "periodic") => Every(name, interval, action);
    /// <summary>Runs bounded background I/O without a game-thread callback. Returns the terminal outcome.</summary>
    Task<PluginTaskOutcome> RunIoAsync(Func<CancellationToken, ValueTask> operation, string name = "io") =>
        RunIoAsync(name, operation);
    /// <summary>Attempts to start background I/O without waiting or posting a result.</summary>
    bool TryRunIo(Func<CancellationToken, ValueTask> operation, string name = "io") =>
        TryRunIo(name, operation);
    /// <summary>Runs bounded asynchronous I/O and applies its result on the game thread. Returns the terminal outcome.</summary>
    Task<PluginTaskOutcome> RunIoAsync<T>(Func<CancellationToken, ValueTask<T>> operation, Action<T> apply, string name = "io") =>
        RunIoAsync(name, operation, apply);
    /// <summary>Runs bounded CPU work on detached input and applies its result on the game thread.</summary>
    Task<PluginTaskOutcome> RunCpuAsync<T>(Func<CancellationToken, T> compute, Action<T> apply, string name = "cpu") =>
        RunCpuAsync(name, compute, apply);
    /// <summary>Nonblocking admission for a synchronous hook; false means the work did not start.</summary>
    bool TryRunIo<T>(Func<CancellationToken, ValueTask<T>> operation, Action<T> apply, string name = "io") =>
        TryRunIo(name, operation, apply);
    /// <summary>Nonblocking admission of CPU work for a synchronous hook.</summary>
    bool TryRunCpu<T>(Func<CancellationToken, T> compute, Action<T> apply, string name = "cpu") =>
        TryRunCpu(name, compute, apply);
    /// <summary>Runs once on a worker after the hosted world and persistence are ready. Also runs for hot-loaded plugins in a ready world. Cancelled and joined on retirement.</summary>
    internal void WhenReady(string name, Func<CancellationToken, ValueTask> operation);

    /// <summary>Runs asynchronous background work at intervals, without overlapping executions. A busy process skips the interval; retirement cancels and joins the operation.</summary>
    internal void EveryAsync(string name, TimeSpan interval, Func<CancellationToken, ValueTask> operation, bool runImmediately = false);
    internal Task<PluginTaskOutcome> RunIoAsync(string name, Func<CancellationToken, ValueTask> operation);
    internal bool TryRunIo(string name, Func<CancellationToken, ValueTask> operation);

    /// <summary>Runs I/O once and reports whether its result was applied on the game thread.</summary>
    internal Task<PluginTaskOutcome> RunIoAsync<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply);

    /// <summary>Runs bounded CPU work once and reports whether its result was applied on the game thread.</summary>
    internal Task<PluginTaskOutcome> RunCpuAsync<T>(string name, Func<CancellationToken, T> compute, Action<T> apply);

    /// <summary>Queues one action on the authoritative game thread.</summary>
    internal bool Post(string name, Action action);

    /// <summary>
    /// Runs a repeating action on the game thread. Scheduling and cancellation are owned by the host.
    /// </summary>
    internal void Every(string name, TimeSpan interval, Action action);

    /// <summary>Attempts to start I/O using the activation and server budgets. Returns false when
    /// either budget is full or the activation is retiring. Results run on the game thread.</summary>
    internal bool TryRunIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply);

    /// <summary>Admits bounded CPU work on a detached input; publishes the result on the game thread.
    /// Returns false under load or retirement. Do not capture mutable Terraria state. Respect cancellation.</summary>
    internal bool TryRunCpu<T>(string name, Func<CancellationToken, T> compute, Action<T> apply);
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
    Failed,
    /// <summary>Background work completed successfully without a game-thread apply callback.</summary>
    Completed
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
