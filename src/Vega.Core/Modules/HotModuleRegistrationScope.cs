using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;
using Vega.Core.Localization;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope : IPluginWorldContext, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private VegaPluginRuntimeServices worldServices;
    bool IPluginWorldContext.IsActive => executionGuard.AcceptsCallbacks;
    VegaPluginRuntimeServices IPluginWorldContext.WorldServices => executionGuard.AcceptsCallbacks
        ? Volatile.Read(ref worldServices) : VegaPluginRuntimeServices.Empty;

    private readonly object sync = new();
    private readonly List<IDisposable> registrations = [];
    private readonly List<Task> tasks = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly IOperationsLogger logger;
    private readonly string logSource;
    private readonly Vega.Contracts.Localization.ILocalizationService? localizationService;
    private readonly PluginExecutionGuard executionGuard;
    private Exception? earlyCancellationFailure;
    private Task? retirementCancellation;
    private volatile bool disposed;

    public HotModuleRegistrationScope(ServerPluginHostServices host, PluginActivation activation, PluginServiceRegistry? serviceRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(host.Commands);
        logger = host.Logger ?? throw new ArgumentNullException(nameof(host.Logger));
        string pluginName = activation.Name;
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginName);
        ArgumentException.ThrowIfNullOrWhiteSpace(activation.DataDirectory);
        logSource = $"plugin:{pluginName}";
        localizationService = host.Localization;
        ActivationId = activation.Id ?? Guid.NewGuid();
        executionGuard = new PluginExecutionGuard(logger, pluginName, activation.FaultThreshold, activation.FaultWindow, activation.OnQuarantine);

        var players = host.Players;
        var world = host.World;
        var identity = host.Identity;
        var extensions = host.Extensions;
        if (world.Id is { } hosted && host.NativeWorld is { } native && hosted != native.WorldId)
            throw new ArgumentException("Plugin capabilities belong to a different world.", nameof(host));
        worldServices = host.NativeWorld ?? (world.Id is { } id
            ? VegaPluginRuntimeServices.Empty with { WorldId = id } : VegaPluginRuntimeServices.Empty);
        World = VegaPluginRuntime.CreateWorld(this);
        Commands = new PluginCommands(this, host.Commands);
        Players = new PluginPlayers(this, players.Directory, players.Messenger, players.Operations, players.Lifecycle, world.Id);
        WorldEvents = new PluginWorldEvents(this, world.Events);
        Packets = new PluginPackets(this, host.PacketRates, world.Events);
        Activity = new PluginActivity(this, world.Id, players.Directory, players.Messenger, players.GameThread,
            identity.Sessions, world.Chat, host.Commands as ICommandCompletionObservations, host.Commands as ICommandPolicyEvents);
        Identity = new PluginIdentity(this, world.Id, players.Directory, identity.Sessions, identity.Accounts,
            identity.Groups, identity.Permissions, players.GameThread, identity.RoleLeases, activation.AssignableGroups);
        Statistics = new PluginStatistics(this, world.Id, players.Directory, world.Playtime);
        Warps = new PluginWarps(this, world.Id, world.Warps);
        InitializePluginServices(pluginName, serviceRegistry, extensions.Documents);
        InitializeItemInstances(pluginName, extensions.Documents, identity.Sessions, players.Directory, world.Id);
        InitializeNpcEconomy(pluginName, extensions.NpcEconomy);
        InitializePluginRest(pluginName, extensions.Rest);
        Windows = new PluginWindows(this, pluginName, extensions.Windows);
        Localization = new PluginLocalization(this, host.Localization, players.Directory, world.Id);
        InitializePluginCluster(pluginName, extensions.Cluster, extensions.ClusterSender);
        Tasks = new PluginTasks(this, players.GameThread, host.TaskBudget);
        Resources = new PluginResources(this);
        Configuration = new PluginConfiguration(this, pluginName, activation.ConfigurationDirectory);
        Storage = new PluginStorage(this, activation.DataDirectory);
        Log = new PluginLog(logger, logSource);
        Sandboxes = new PluginSandboxFacade(this, host.SandboxControl);
        Debug = host.DebugRegistry?.CreateContext(pluginName, lifetime.Token) ?? VegaDebug.Disabled;
        if (host.DebugRegistry is { Options.Enabled: true } debug)
        {
            Track(debug.RegisterOwned($"plugin:{pluginName}", this));
            Track(debug.RegisterOwned($"plugin-config:{pluginName}", Configuration));
        }
    }

    public IPluginWorld World { get; }
    public IPluginCommands Commands { get; }
    public IPluginPlayers Players { get; }
    public IPluginWorldEvents WorldEvents { get; }
    public IPluginPackets Packets { get; }
    public IPluginActivity Activity { get; }
    public IPluginIdentity Identity { get; }
    public IPluginStatistics Statistics { get; }
    public IPluginWarps Warps { get; }
    public IPluginTasks Tasks { get; }
    public IPluginResources Resources { get; }
    public IPluginConfiguration Configuration { get; }
    public IPluginStorage Storage { get; }
    public IPluginLog Log { get; }
    public IPluginSandboxes Sandboxes { get; }
    public IVegaDebugContext Debug { get; }
    internal Guid ActivationId { get; }
    public IPluginWindows Windows { get; }
    public IPluginLocalization Localization { get; }

    private sealed class PluginLocalization(HotModuleRegistrationScope owner, Vega.Contracts.Localization.ILocalizationService? localization,
        IPlayerDirectory? players, WorldId? world) : IPluginLocalization
    {
        public IDisposable Register(string culture, IReadOnlyDictionary<string, string> messages) =>
            owner.RegisterOwned(() => (localization ?? throw new NotSupportedException(GetText("Plugin localization is unavailable.")))
                .RegisterCatalog(owner.logSource, culture, messages));

        public Vega.Contracts.Messaging.MessageDescriptor Message(Vega.Contracts.Messaging.MessageDescriptor descriptor) => descriptor.WithSource(owner.logSource);

        public string? Format(PlayerSnapshot recipient, Vega.Contracts.Messaging.MessageDescriptor descriptor) =>
            !owner.lifetime.IsCancellationRequested && localization is Vega.Contracts.Localization.IPlayerCultureService cultures &&
            recipient.SessionId.HasValue && recipient.WorldId == world && players is not null && players.TryGet(recipient.Id, out var current) &&
            current?.SessionId == recipient.SessionId && current.WorldId == world
                ? localization.Format(Message(descriptor), cultures.Resolve($"player:{recipient.Id.Slot}")) : null;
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
                await module.StartAsync(this, lifetime.Token).ConfigureAwait(false);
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
        catch (Exception ex) when (!token.IsCancellationRequested) { earlyCancellationFailure = ex; }
        await executionGuard.WaitForIdleAsync(token).ConfigureAwait(false);
        Task[] running;
        lock (sync) running = tasks.ToArray();
        try { await Task.WhenAll(running).WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { /* Dispose observes tracked failures. */ }
    }

    public IDisposable RegisterCommand(ICommandHandler handler) => ((PluginCommands)Commands).RegisterCommand(handler);

    // Publish and claim the registration under the same lock used to collect registrations at unload.
    private IDisposable RegisterOwned(Func<IDisposable> register)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!executionGuard.AcceptsCallbacks) throw new InvalidOperationException(GetText("Plugin activation is retiring."));
            var registration = register();
            registrations.Add(registration);
            return registration;
        }
    }

    private void Subscribe(Action attach, Action detach) => RegisterOwned(() =>
    {
        attach();
        return new CleanupRegistration(detach);
    });

    public T Track<T>(T registration) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!executionGuard.AcceptsCallbacks) throw new InvalidOperationException(GetText("Plugin activation is retiring."));
            registrations.Add(registration);
            return registration;
        }
    }

    public IDisposable RegisterCleanup(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        return Track(new CleanupRegistration(cleanup));
    }

    public async ValueTask DisposeAsync()
    {
        executionGuard.StopAcceptingCallbacks();
        IDisposable[] owned;
        Task[] running;
        Task cancellation;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            cancellation = BeginRetirementCancellationLocked();
            owned = registrations.ToArray();
            running = tasks.ToArray();
            registrations.Clear();
            tasks.Clear();
        }

        List<Exception>? failures = earlyCancellationFailure is { } prior ? [prior] : null;
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { if (earlyCancellationFailure is null) (failures ??= []).Add(ex); }
        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Cancellation while stopping a plugin must not skip its owned scene/command cleanup.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            (failures ??= []).Add(ex);
        }

        for (var index = owned.Length - 1; index >= 0; index--)
        {
            try
            {
                if (owned[index] is AsyncResourceRegistration asyncResource)
                    await asyncResource.DisposeAsync().ConfigureAwait(false);
                else owned[index].Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        lifetime.Dispose();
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
            TrackStartedTaskLocked(start());
        }
    }

    // The caller already admitted this work under sync. Rechecking after allocating its
    // cancellation source could orphan that source during concurrent retirement.
    private void TrackStartedTaskLocked(Task task)
    {
        PruneTrackedTasks();
        if (!task.IsCompletedSuccessfully) tasks.Add(task);
    }

    private void PruneTrackedTasks()
    {
        // Unload reports the first worker failure. Observe later faults without keeping their
        // exceptions and plugin closures for the rest of a long-lived activation.
        bool retainedFault = false;
        int remaining = 0;
        for (int i = 0; i < tasks.Count; i++)
        {
            Task tracked = tasks[i];
            if (tracked.IsCompletedSuccessfully || tracked.IsCanceled) continue;
            if (tracked.IsFaulted)
            {
                _ = tracked.Exception;
                if (retainedFault) continue;
                retainedFault = true;
            }
            tasks[remaining++] = tracked;
        }
        tasks.RemoveRange(remaining, tasks.Count - remaining);
    }

    internal int TrackedTaskCount
    {
        get { lock (sync) { PruneTrackedTasks(); return tasks.Count; } }
    }

    private sealed class PluginResources(HotModuleRegistrationScope owner) : IPluginResources
    {
        public T Own<T>(T resource) where T : class, IDisposable => owner.Track(resource);
        public T OwnAsync<T>(T resource) where T : class, IAsyncDisposable
        {
            ArgumentNullException.ThrowIfNull(resource);
            owner.Track(new AsyncResourceRegistration(resource));
            return resource;
        }
        public void OnCleanup(Action cleanup) => owner.RegisterCleanup(cleanup);
    }

    private sealed class AsyncResourceRegistration(IAsyncDisposable resource) : IDisposable, IAsyncDisposable
    {
        private IAsyncDisposable? owned = resource;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref owned, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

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
                ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) ??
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
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions));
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
        HotModuleRegistrationScope owner, ISandboxControlService? control) : IPluginSandboxes
    {
        public bool CanControl => control is not null && owner.executionGuard.AcceptsCallbacks;

        public IReadOnlyList<SandboxStatus> Snapshot() => CanControl ? control!.Snapshot() : [];

        public ValueTask<SandboxOperationResult> CreateAsync(
            SandboxCreateRequest request,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.CreateAsync(request, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> StartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.StartAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> StopAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.StopAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> RestartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.RestartAsync(worldId, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> ResetAsync(
            WorldId worldId,
            string? replacementSource = null,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.ResetAsync(worldId, replacementSource, token), cancellationToken) : Unavailable();

        public ValueTask<SandboxOperationResult> DestroyAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) =>
            CanControl ? owner.ReadServiceAsync(token => control!.DestroyAsync(worldId, token), cancellationToken) : Unavailable();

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

    private sealed class CleanupRegistration(Action cleanup) : IDisposable
    {
        private Action? cleanup = cleanup;

        public void Dispose() => Interlocked.Exchange(ref cleanup, null)?.Invoke();
    }
}
