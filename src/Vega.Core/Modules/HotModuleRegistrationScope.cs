using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;
using Vega.Core.Localization;
using Vega.Core.Authorization;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope : IPluginWorldContext, IAsyncDisposable
{
    private readonly PluginJsonSession json;

    private VegaPluginRuntimeServices worldServices;
    bool IPluginWorldContext.IsActive => executionGuard.AcceptsCallbacks;
    CancellationToken IPluginWorldContext.ActivationStopping => stopping;
    string IPluginWorldContext.PluginName => pluginName;
    private readonly string pluginName;
    VegaPluginRuntimeServices IPluginWorldContext.WorldServices => executionGuard.AcceptsCallbacks
        ? Volatile.Read(ref worldServices) : VegaPluginRuntimeServices.Empty;

    private readonly object sync = new();
    private readonly PluginActivationResources resources;
    private readonly PluginActivationWork work;
    private readonly CancellationToken stopping;
    private readonly IOperationsLogger logger;
    private readonly string logSource;
    private readonly Vega.Contracts.Localization.ILocalizationService? localizationService;
    private readonly PluginExecutionGuard executionGuard;
    private readonly PluginGeoIp geoIp;
    private volatile bool disposed;
    private volatile bool started;
    private TaskCompletionSource? disposal;

    public HotModuleRegistrationScope(ServerPluginHostServices host, PluginActivation activation, PluginServiceRegistry? serviceRegistry = null, ServerPluginLoadContext? loadContext = null)
    {
        json = new(loadContext);
        ArgumentNullException.ThrowIfNull(host.Commands);
        logger = host.Logger ?? throw new ArgumentNullException(nameof(host.Logger));
        string pluginName = activation.Name;
        this.pluginName = pluginName;
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginName);
        ArgumentException.ThrowIfNullOrWhiteSpace(activation.DataDirectory);
        logSource = $"plugin:{pluginName}";
        localizationService = host.Localization;
        ActivationId = activation.Id ?? Guid.NewGuid();
        executionGuard = new PluginExecutionGuard(logger, pluginName, activation.FaultThreshold, activation.FaultWindow, activation.OnQuarantine);

        work = new(sync, executionGuard, host.TaskBudget.Scoped);
        stopping = work.Token;
        resources = new(sync, executionGuard);

        var players = host.Players;
        var world = host.World;
        var identity = host.Identity;
        var extensions = host.Extensions;
        if (world.Id is { } hosted && host.NativeWorld is { } native && hosted != native.WorldId)
            throw new ArgumentException("Plugin capabilities belong to a different world.", nameof(host));
        worldServices = host.NativeWorld ?? (world.Id is { } id
            ? VegaPluginRuntimeServices.Empty with { WorldId = id } : VegaPluginRuntimeServices.Empty);
        World = VegaPluginRuntime.CreateWorld(this);
        Commands = new PluginCommands(this, host.Commands, identity.Sessions, identity.Permissions, players.GameThread);
        geoIp = new(this, host.GeoIp, players.Directory, world.Id);
        Players = new PluginPlayers(this, players.Directory, players.Messenger, players.Operations, players.Lifecycle, world.Id);
        WorldEvents = new PluginWorldEvents(this, world.Events);
        Packets = new PluginPackets(this, host.PacketRates, world.Events);
        Activity = new PluginActivity(this, world.Id, players.Directory, players.Messenger, players.GameThread,
            identity.Sessions, world.Chat, host.Commands as ICommandCompletionObservations, host.Commands as ICommandPolicyEvents, identity);
        SessionBenefitSource? benefits = null;
        if (activation.SessionBenefitGroups is { Count: > 0 } permitted && identity.Permissions is PlayerSessionAuthorizationService sessions)
        {
            benefits = new(pluginName, permitted, () => executionGuard.AcceptsCallbacks);
            RegisterCleanup(() => sessions.RemoveBenefits(benefits));
        }
        Identity = new PluginIdentity(this, world.Id, players.Directory, identity.Sessions, identity.Accounts,
            identity.Groups, identity.Permissions, players.GameThread, identity.RoleLeases, activation.AssignableGroups, benefits,
            activation.AllowAccountRecovery && world.Id == WorldId.Primary ? identity.RecoveryBans : null,
            activation.AllowOfflineInventory && world.Id == WorldId.Primary ? identity.OfflineInventory : null);
        Statistics = new PluginStatistics(this, world.Id, players.Directory, world.Playtime);
        Warps = new PluginWarps(this, world.Id, world.Warps);
        InitializePluginServices(pluginName, serviceRegistry, extensions.Documents, world.Id);
        InitializeItemInstances(pluginName, extensions.Documents, identity.Sessions, players.Directory, world.Id);
        InitializeNpcEconomy(pluginName, extensions.NpcEconomy);
        InitializePluginRest(pluginName, extensions.Rest);
        Windows = new PluginWindows(this, pluginName, extensions.Windows);
        Localization = new PluginLocalization(this, host.Localization, players.Directory, world.Id);
        InitializePluginCluster(pluginName, extensions.Cluster, extensions.ClusterSender);
        Tasks = new PluginTasks(this, players.GameThread, host.TaskBudget, host.Lifecycle);

        Configuration = new PluginConfiguration(this, pluginName, activation.ConfigurationDirectory);
        Storage = new PluginStorage(this, activation.DataDirectory);
        Log = new PluginLog(logger, logSource);
        Sandboxes = new PluginSandboxFacade(this, host.SandboxControl, host.SandboxDirectory ?? host.SandboxControl, host.SandboxPlayerTransfer,
            new PluginCluster(this, pluginName, extensions.SandboxMessages, extensions.SandboxMessageSender));
        Debug = host.DebugRegistry?.CreateContext(pluginName, stopping) ?? VegaDebug.Disabled;
        if (host.DebugRegistry is { Options.Enabled: true } debug)
        {
            Track(debug.RegisterOwned($"plugin:{pluginName}", this));
            Track(debug.RegisterOwned($"plugin-config:{pluginName}", Configuration));
        }
    }

    public IPluginWorld World { get; }
    public IPluginCommands Commands { get; }
    public IPluginPlayers Players { get; }
    public IPluginGeoIp GeoIp => geoIp;
    internal IPluginWorldEventRegistry WorldEvents { get; }
    IPluginWorldEventRegistry IVegaPluginContext.WorldEvents => WorldEvents;
    public IPluginPackets Packets { get; }
    internal IPluginActivity Activity { get; }
    IPluginActivity IVegaPluginContext.Activity => Activity;
    public IPluginIdentity Identity { get; }
    public IPluginStatistics Statistics { get; }
    public IPluginWarps Warps { get; }
    public IPluginTasks Tasks { get; }
    public IPluginResources Resources => resources;
    public IPluginConfiguration Configuration { get; }
    public IPluginStorage Storage { get; }
    public IPluginLog Log { get; }
    public IPluginSandboxes Sandboxes { get; }
    public IPluginDebug Debug { get; }
    internal Guid ActivationId { get; }
    public IPluginWindows Windows { get; }
    public IPluginLocalization Localization { get; }

    private sealed class PluginLocalization(HotModuleRegistrationScope owner, Vega.Contracts.Localization.ILocalizationService? localization,
        IPlayerDirectory? players, WorldId? world) : IPluginLocalization
    {
        public IDisposable Register(string culture, IReadOnlyDictionary<string, string> messages) =>
            owner.RegisterOwned(() => (localization ?? throw new NotSupportedException(GetText("Plugin localization is unavailable.")))
                .RegisterCatalog(owner.logSource, culture, messages));

        public Vega.Contracts.Messaging.MessageDescriptor Bind(Vega.Contracts.Messaging.MessageDescriptor descriptor) => descriptor.WithSource(owner.logSource);

        public string? Format(PlayerSnapshot recipient, Vega.Contracts.Messaging.MessageDescriptor descriptor) =>
            !owner.stopping.IsCancellationRequested && localization is Vega.Contracts.Localization.IPlayerCultureService cultures &&
            recipient.SessionId.HasValue && recipient.WorldId == world && players is not null && players.TryGet(recipient.Id, out var current) &&
            current?.SessionId == recipient.SessionId && current.WorldId == world
                ? localization.Format(Bind(descriptor), cultures.Resolve($"player:{recipient.Id.Slot}")) : null;
    }

    private sealed class PluginWindows(HotModuleRegistrationScope owner, string plugin, PluginWindowRegistry? registry) : IPluginWindows
    {
        public IPluginWindow Register(string id, string title, params OperatorPageCommand[] commands) =>
            (IPluginWindow)owner.RegisterOwned(() => (registry ?? throw new NotSupportedException(GetText("Operator windows are unavailable.")))
                .Register(plugin, id, title, commands));
    }
    internal PluginExecutionGuard.FaultSnapshot Faults => executionGuard.Snapshot();
    internal Task StartModule(IHotReloadableVegaModule module)
    {
        Task? startup = null;
        TrackTask(() =>
        {
            startup = Task.Run(async () =>
            {
                if (localizationService is not null)
                    EmbeddedMessageCatalogs.Load(module.GetType().Assembly, (culture, messages) =>
                        RegisterOwned(() => localizationService.RegisterResourceCatalog(logSource, culture, messages)));
                await module.StartAsync(this, stopping).ConfigureAwait(false);
                started = true;
            });
            // The caller observes startup failures. Retirement waits until vendor code actually exits.
            return startup.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
        return startup!;
    }

    internal async Task DrainForRetirementAsync(CancellationToken token)
    {
        executionGuard.StopAcceptingCallbacks();
        // All retirement attempts share the original cancellation operation. A timeout
        // must not allow a retry to skip an outstanding non-cooperative cancel callback.
        Task cancellation;
        lock (sync) cancellation = BeginRetirementCancellationLocked();
        try { await cancellation.WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { /* ReleaseAsync observes cancellation failures. */ }
        await executionGuard.WaitForIdleAsync(token).ConfigureAwait(false);
        Task[] running;
        lock (sync) running = work.SnapshotLocked();
        try { await Task.WhenAll(running).WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { /* Dispose observes tracked failures. */ }
    }

    public IDisposable RegisterCommand(ICommandHandler handler) => ((PluginCommands)Commands).RegisterCommand(handler);

    private IDisposable RegisterOwned(Func<IDisposable> register) => resources.Register(register);
    private void Subscribe(Action attach, Action detach) => resources.Subscribe(attach, detach);
    public T Track<T>(T registration) where T : IDisposable => resources.Track(registration);
    public IDisposable RegisterCleanup(Action cleanup) => resources.RegisterCleanup(cleanup);

    ValueTask<T> IPluginWorldContext.RunWorldOperation<TState, T>(TState state,
        Func<TState, CancellationToken, ValueTask<T>> operation, CancellationToken caller) =>
        work.RunWorldOperation(state, operation, caller);

    private Task BeginRetirementCancellationLocked()
    {
        Volatile.Write(ref worldServices, VegaPluginRuntimeServices.Empty);
        return work.BeginRetirementLocked();
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        List<IDisposable> owned;
        Task[] running;
        Task cancellation;
        lock (sync)
        {
            if (disposal is not null) return new(disposal.Task);
            disposal = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            executionGuard.StopAcceptingCallbacks();
            disposed = true;
            cancellation = BeginRetirementCancellationLocked();
            owned = resources.TakeLocked();
            running = work.TakeLocked();
        }

        _ = FinishDisposalAsync(completion, cancellation, running, owned);
        return new(completion.Task);
    }

    private async Task FinishDisposalAsync(TaskCompletionSource completion, Task cancellation, Task[] running, List<IDisposable> owned)
    {
        try
        {
            await ReleaseAsync(cancellation, running, owned).ConfigureAwait(false);
            completion.SetResult();
        }
        catch (Exception ex) { completion.SetException(ex); }
    }

    private async Task ReleaseAsync(Task cancellation, Task[] running, List<IDisposable> owned)
    {
        List<Exception>? failures = null;
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { failures = [ex]; }
        await executionGuard.WaitForIdleAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Cancellation while stopping a plugin must not skip its owned scene/command cleanup.
        }
        catch (Exception ex)
        {
            (failures ??= []).Add(ex);
        }

        failures = await PluginActivationResources.ReleaseAsync(owned, failures).ConfigureAwait(false);
        ((PluginConfiguration)Configuration).Clear();
        json.Dispose();
        work.Dispose();
        if (failures is not null)
        {
            throw new AggregateException(GetText("One or more plugin-owned operations failed to detach."), failures);
        }
    }

    private void TrackTask(Func<Task> start)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!executionGuard.AcceptsCallbacks) throw new InvalidOperationException(GetText("Plugin activation is retiring."));
            work.TrackStartedTaskLocked(start());
        }
    }

    internal int TrackedTaskCount => work.TrackedTaskCount;

    private sealed class PluginStorage : IPluginStorage
    {
        private readonly HotModuleRegistrationScope owner;
        public PluginStorage(HotModuleRegistrationScope owner, string dataDirectory)
        {
            this.owner = owner;
            DataDirectory = Path.GetFullPath(dataDirectory);
        }

        public string DataDirectory { get; }

        public T LoadJson<T>(string fileName, Func<T> defaults, Func<T, string?>? validate = null)
        {
            ArgumentNullException.ThrowIfNull(defaults);
            string path = Resolve(fileName);
            T value = File.Exists(path)
                ? owner.json.Deserialize<T>(File.ReadAllText(path)) ??
                    throw new InvalidDataException(GetText($"Plugin JSON '{path}' contains null."))
                : defaults();
            string? error = validate?.Invoke(value);
            if (!string.IsNullOrWhiteSpace(error))
            {
                throw new InvalidDataException(GetText($"Plugin JSON '{path}' is invalid: {error}"));
            }

            return value;
        }

        public void SaveJson<T>(string fileName, T value) => owner.WritePluginJson(Resolve(fileName), value);

        private string Resolve(string fileName)
        {
            ObjectDisposedException.ThrowIf(owner.disposed, owner);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
            if (Path.IsPathRooted(fileName))
            {
                throw new ArgumentException(GetText("Plugin storage paths must be relative."), nameof(fileName));
            }

            string path = Path.GetFullPath(Path.Combine(DataDirectory, fileName));
            string prefix = DataDirectory.EndsWith(Path.DirectorySeparatorChar)
                ? DataDirectory
                : DataDirectory + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(GetText("Plugin storage paths cannot leave the plugin data directory."), nameof(fileName));
            }

            return path;
        }
    }

    private void WritePluginJson<T>(string path, T value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, json.Serialize(value));
            lock (sync)
            {
                // A stale writer may have finished serializing after its replacement started.
                ObjectDisposedException.ThrowIf(disposed, this);
                File.Move(temporary, path, overwrite: true);
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class PluginSandboxFacade(
        HotModuleRegistrationScope owner, ISandboxControlService? control, ISandboxDirectory? directory,
        Func<PlayerSnapshot, WorldId, CancellationToken, ValueTask<CommandExecutionResult>>? transfer,
        IPluginCluster messages) : IPluginSandboxes
    {
        public IPluginCluster Messages => messages;
        private bool ownsScenes;

        public bool UsesSharedChat(SceneSessionObserver player)
        {
            var world = owner.worldServices;
            return owner.executionGuard.AcceptsCallbacks && (world.Visibility is not Scenes.SceneVisibilityRuntime rooms ||
                rooms.UsesSharedChat(world.WorldId, player.Player, player.Session));
        }

        public ISandboxScene CreateScene(string name, SceneBounds bounds, int capacity = 255)
        {
            lock (owner.sync)
            {
                ObjectDisposedException.ThrowIf(!owner.executionGuard.AcceptsCallbacks, owner);
                var world = owner.worldServices;
                var visibility = world.Visibility ?? throw new NotSupportedException("Scene visibility is unavailable.");
                if (!ownsScenes)
                {
                    owner.RegisterCleanup(() => visibility.ReleaseSandboxes(owner.ActivationId));
                    ownsScenes = true;
                }
                return visibility.CreateSandbox(world.WorldId, name, owner.pluginName, owner.ActivationId,
                    bounds, capacity, owner.stopping);
            }
        }

        public bool CanControl => control is not null && owner.executionGuard.AcceptsCallbacks;

        public IReadOnlyList<SandboxStatus> Snapshot() => owner.executionGuard.AcceptsCallbacks ? directory?.Snapshot() ?? [] : [];

        public ValueTask<SandboxPlayerTransferResult> TransferAsync(PluginPlayer player, WorldId target, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(player);
            if (transfer is null || !owner.executionGuard.AcceptsCallbacks)
                return ValueTask.FromResult(new SandboxPlayerTransferResult(false, "sandbox.transfer.unavailable"));
            return owner.work.ReadServiceAsync(async token =>
            {
                var result = await transfer(player.Snapshot, target, token).ConfigureAwait(false);
                return new SandboxPlayerTransferResult(result.Status == CommandExecutionStatus.Success, result.ErrorCode);
            }, cancellationToken);
        }

        public ValueTask<SandboxOperationResult> CreateAsync(
            SandboxCreateRequest request,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.CreateAsync(request, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> StartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.StartAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> StopAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.StopAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> RestartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.RestartAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> ResetAsync(
            WorldId worldId,
            string? replacementSource = null,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.ResetAsync(worldId, replacementSource, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> DestroyAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.work.ReadServiceAsync(token => control!.DestroyAsync(worldId, token), cancellationToken) : Unavailable();

        private static ValueTask<SandboxOperationResult> Unavailable() => ValueTask.FromResult(
            new SandboxOperationResult(
                SandboxOperationStatus.Rejected,
                ErrorCode: "sandbox.control_unavailable",
                Message: GetText("Sandbox control is unavailable in this Vega process.")));
    }

    private sealed class PluginLog(IOperationsLogger logger, string source) : IPluginLog
    {
        public void Write(OperationsLogLevel level, string message, Exception? exception = null)
        {
            ArgumentNullException.ThrowIfNull(message);
            logger.Log(level, source, message, exception);
        }
    }
}
