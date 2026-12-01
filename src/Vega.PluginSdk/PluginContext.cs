using System.Text.Json.Serialization.Metadata;
using System.Diagnostics.CodeAnalysis;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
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
    /// <summary>Finds the session currently occupying a player slot.</summary>
    bool TryGet(PlayerId id, [NotNullWhen(true)] out PluginPlayer? player);

    /// <summary>Attempts to find an online player by exact name.</summary>
    bool TryFindExact(string name, [NotNullWhen(true)] out PluginPlayer? player);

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

    /// <summary>Disconnect only the originally observed session.</summary>
    internal ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason, CancellationToken cancellationToken = default);

    /// <summary>Move only the originally observed session in its hosted world.</summary>
    internal ValueTask<PlayerOperationResult> TeleportAsync(PlayerSnapshot player, PlayerPosition destination, CancellationToken cancellationToken = default);

    /// <summary>Registers a game-thread player-join callback for this plugin lifetime.</summary>
    void OnJoined(Action<PlayerSessionOpened> handler);

    /// <summary>Registers a game-thread player-leave callback for this plugin lifetime.</summary>
    void OnLeft(Action<PlayerSessionClosed> handler);

    /// <summary>Game-thread player entry into the native world, bound to an exact session.</summary>
    void OnEnteredWorld(Action<PluginPlayer> handler);

    /// <summary>Game-thread notification after world entry, once automatic (UUID) login has finished or was not attempted.
    /// Use it for permission checks on join: <see cref="PluginPlayer.Account"/> and <see cref="PluginPlayer.HasPermission"/>
    /// reflect the settled login. The player may still /login later; observe Authentication.OnAuthenticationEstablished for that.</summary>
    void OnReady(Action<PluginPlayer> handler);

    /// <summary>Game-thread notification before the native character/session is reset.</summary>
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
    /// <summary>Runs background I/O periodically without overlapping executions.</summary>
    void EveryAsync(TimeSpan interval, Func<CancellationToken, ValueTask> operation, string name = "periodic-io") => EveryAsync(name, interval, operation);
    /// <summary>Queues one action on the authoritative game thread.</summary>
    bool Post(Action action, string name = "post") => Post(name, action);
    /// <summary>Runs a repeating action on the authoritative game thread.</summary>
    void Every(TimeSpan interval, Action action, string name = "periodic") => Every(name, interval, action);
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
    /// <summary>Runs I/O off the game thread and returns its value: <c>var row = await Tasks.IoAsync(t => db.ReadAsync(t));</c>.
    /// Exceptions thrown by the operation are rethrown to the caller and do not count as plugin faults, so expected
    /// failures such as an unavailable database are handled with try/catch. Uses the same budgets and unload
    /// cancellation as RunIoAsync. The continuation after await is not on the game thread; use Post for world changes.</summary>
    /// <exception cref="InvalidOperationException">The I/O budget is full or the plugin is retiring.</exception>
    /// <exception cref="OperationCanceledException">The plugin was unloaded before the result was delivered.</exception>
    async Task<T> IoAsync<T>(Func<CancellationToken, ValueTask<T>> operation, string name = "io")
    {
        ArgumentNullException.ThrowIfNull(operation);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        T value = default!;
        PluginTaskOutcome outcome = await RunIoAsync(name, async token =>
        {
            try { return (Ok: true, Value: await operation(token).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                return (Ok: false, Value: default(T)!);
            }
        }, result => value = result.Value).ConfigureAwait(false);
        error?.Throw();
        return Unwrap(outcome, value, name);
    }

    /// <summary>Runs pure computation on a bounded CPU worker and returns its value. Do not touch world state from
    /// <paramref name="compute"/>. Exceptions are rethrown to the caller and do not count as plugin faults.</summary>
    /// <exception cref="InvalidOperationException">The CPU budget is full or the plugin is retiring.</exception>
    /// <exception cref="OperationCanceledException">The plugin was unloaded before the result was delivered.</exception>
    async Task<T> CpuAsync<T>(Func<CancellationToken, T> compute, string name = "cpu")
    {
        ArgumentNullException.ThrowIfNull(compute);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        T value = default!;
        PluginTaskOutcome outcome = await RunCpuAsync(name, token =>
        {
            try { return (Ok: true, Value: compute(token)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                return (Ok: false, Value: default(T)!);
            }
        }, result => value = result.Value).ConfigureAwait(false);
        error?.Throw();
        return Unwrap(outcome, value, name);
    }

    private static T Unwrap<T>(PluginTaskOutcome outcome, T value, string name) => outcome switch
    {
        PluginTaskOutcome.Applied => value,
        PluginTaskOutcome.NotAdmitted => throw new InvalidOperationException($"Plugin task '{name}' was not admitted: the task budget is full or the plugin is retiring."),
        PluginTaskOutcome.Failed => throw new InvalidOperationException($"Plugin task '{name}' failed."),
        _ => throw new OperationCanceledException($"Plugin task '{name}' ended with {outcome}.")
    };

    /// <summary>Runs once on a worker after the hosted world and persistence are ready. Also runs for hot-loaded plugins in a ready world. Cancelled and joined on retirement.</summary>
    internal void WhenReady(string name, Func<CancellationToken, ValueTask> operation);

    /// <summary>Runs asynchronous background work at intervals, without overlapping executions. A busy process skips the interval; retirement cancels and joins the operation.</summary>
    internal void EveryAsync(string name, TimeSpan interval, Func<CancellationToken, ValueTask> operation);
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
    Failed
}

/// <summary>Reads and writes JSON files in this plugin's data directory.</summary>
public interface IPluginStorage
{
    /// <summary>Gets the data directory allocated to the plugin.</summary>
    string DataDirectory { get; }

    /// <summary>Reads a JSON data file using the supplied defaults and optional validation.</summary>
    T LoadJson<T>(string fileName, Func<T> defaults, Func<T, string?>? validate = null, JsonTypeInfo<T>? type = null);

    /// <summary>Writes a value to a JSON file in the plugin's data directory.</summary>
    void SaveJson<T>(string fileName, T value, JsonTypeInfo<T>? type = null);
}

/// <summary>Writes plugin-scoped messages to the server operations log.</summary>
public interface IPluginLog
{
    /// <summary>Records a message at the specified level with optional exception details.</summary>
    void Write(OperationsLogLevel level, string message, Exception? exception = null);
}
