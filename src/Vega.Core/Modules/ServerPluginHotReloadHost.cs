using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;

namespace Vega.Core.Modules;

public sealed class ServerPluginHotReloadHost :
    IServerPluginController,
    IModuleDirectoryStatusReader,
    IDisposable
{
    private const int MaximumChangedFiles = 32;
    private readonly object sync = new();
    private readonly string directory;
    private readonly ServerPluginHotReloadOptions options;
    private readonly ServerPluginHostServices services;
    private readonly IOperationsLogger logger;
    private readonly PluginServiceRegistry pluginServices = new();
    private readonly string pluginDataRoot;
    private readonly string? pluginConfigurationRoot;
    private readonly Dictionary<string, LoadedPlugin> loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModuleOperationsSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> changedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private ServerPluginDirectoryWatcher? watcher;
    private DateTimeOffset? changedAt;
    private string? failure;
    private string? watcherFailure;
    private bool restartRequired;
    private bool started;
    private bool disposed;

    public ServerPluginHotReloadHost(string directory, ServerPluginHotReloadOptions options,
        ServerPluginHostServices services, string? pluginDataRoot = null, string? pluginConfigurationRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(services.Commands);
        ArgumentNullException.ThrowIfNull(services.Logger);
        this.directory = Path.GetFullPath(directory);
        this.options = ServerPluginHotReloadOptions.Normalize(options);
        this.services = services;
        services.RegisterDebugRoots();
        logger = services.Logger;
        this.pluginDataRoot = Path.GetFullPath(pluginDataRoot ?? Path.Combine(this.directory, ".data"));
        this.pluginConfigurationRoot = pluginConfigurationRoot is null ? null : Path.GetFullPath(pluginConfigurationRoot);
    }

    public bool HotReloadEnabled => options.Enabled;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started)
        {
            return;
        }

        started = true;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            failure = ex.Message;
            watcherFailure = ex.Message;
            restartRequired = true;
            logger.Log(
                OperationsLogLevel.Warning,
                "plugin-loader",
                ServerText("ServerPlugins directory is unavailable; plugin monitoring and hot reload are disabled for this process."),
                ex);
            return;
        }

        if (options.Enabled)
        {
            string[] initialPaths;
            try
            {
                initialPaths = Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                initialPaths = [];
                MarkRestartRequired(directory, ex.Message);
                logger.Log(
                    OperationsLogLevel.Warning,
                    "plugin-loader",
                    ServerText("Existing ServerPlugins could not be enumerated; startup continues without dynamic plugin activation."),
                    ex);
            }

            foreach (string path in initialPaths.Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    LoadInitialAsync(path, shutdown.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    MarkRestartRequired(path, ex.Message);
                    logger.Log(
                        OperationsLogLevel.Error,
                        "plugin-loader",
                        ServerText($"Hot-loadable server plugin '{Path.GetFileName(path)}' failed during startup."),
                        ex);
                }
            }
        }

        try
        {
            watcher = new ServerPluginDirectoryWatcher(directory, options.DebounceMilliseconds, shutdown.Token,
                ApplyDeploymentChangeAsync, ReportWatcherFailure);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            failure = ex.Message;
            watcherFailure = ex.Message;
            restartRequired = true;
            logger.Log(
                OperationsLogLevel.Warning,
                "plugin-loader",
                ServerText("ServerPlugins monitoring is unavailable; hot replacement cannot be trusted."),
                ex);
        }

        logger.Log(
            OperationsLogLevel.Information,
            "plugin-loader",
            ServerText($"Server plugin hot reload is {(options.Enabled ? "enabled" : "disabled")}; ") +
            ServerText($"configuration: config/modules.json."));
    }

    public IReadOnlyList<ModuleOperationsSnapshot> SnapshotModules()
    {
        lock (sync)
        {
            return Array.AsReadOnly(snapshots.Select(pair =>
                loaded.TryGetValue(pair.Key, out var plugin) && plugin.Scope is { } scope
                    ? WithFaults(pair.Value, scope.Faults) : pair.Value)
                .OrderBy(static snapshot => snapshot.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static snapshot => snapshot with
                {
                    Dependencies = Array.AsReadOnly(snapshot.Dependencies.ToArray())
                })
                .ToArray());
        }
    }

    public ModuleDirectoryStatusSnapshot Read()
    {
        lock (sync)
        {
            return new ModuleDirectoryStatusSnapshot(
                watcher is not null && watcherFailure is null && !disposed,
                options.Enabled,
                restartRequired,
                changedAt,
                Array.AsReadOnly(changedFiles.Order(StringComparer.OrdinalIgnoreCase).ToArray()),
                failure);
        }
    }

    public async ValueTask<ServerPluginOperationResult> ReloadAsync(
        string plugin,
        CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return DisabledResult();
        }

        string? path = ResolvePluginPath(plugin);
        if (path is null || !File.Exists(path))
        {
            return new ServerPluginOperationResult(false, false, GetText($"Server plugin '{plugin}' was not found."));
        }

        await mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReplaceAsync(path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutation.Release();
        }
    }

    public async ValueTask<ServerPluginOperationResult> UnloadAsync(
        string plugin,
        CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return DisabledResult();
        }

        await mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LoadedPlugin? current = FindLoaded(plugin);
            if (current is null)
            {
                return new ServerPluginOperationResult(false, false, GetText($"Hot-loadable server plugin '{plugin}' is not loaded."));
            }

            return await UnloadCoreAsync(current, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutation.Release();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        shutdown.Cancel();
        watcher?.Dispose();
        watcher = null;

        mutation.Wait();
        try
        {
            foreach (LoadedPlugin plugin in loaded.Values.ToArray())
            {
                try
                {
                    UnloadCoreAsync(plugin, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    logger.Log(
                        OperationsLogLevel.Error,
                        "plugin-loader",
                        ServerText($"Server plugin '{plugin.Name}' failed to stop during shutdown."),
                        ex);
                }
            }
        }
        finally
        {
            mutation.Release();
        }
    }

    private async Task LoadInitialAsync(string path, CancellationToken cancellationToken)
    {
        StagedPlugin? staged = await StagedPlugin.TryLoadAsync(path, cancellationToken).ConfigureAwait(false);
        if (staged is null)
        {
            return;
        }

        ServerPluginOperationResult result = await ActivateAsync(staged, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded && result.RestartRequired)
        {
            throw new InvalidOperationException(result.Message);
        }
    }

    private async Task<ServerPluginOperationResult> ReplaceAsync(
        string path,
        CancellationToken cancellationToken)
    {
        StagedPlugin? staged;
        try
        {
            staged = await StagedPlugin.TryLoadAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Error,
                "plugin-loader",
                ServerText($"Replacement image for '{Path.GetFileName(path)}' could not be staged; the active revision was preserved."),
                ex);
            return new ServerPluginOperationResult(false, false, ex.Message);
        }

        if (staged is null)
        {
            MarkRestartRequired(path, GetText("Assembly does not implement IHotReloadableVegaModule."));
            return new ServerPluginOperationResult(
                false,
                true,
                GetText($"'{Path.GetFileName(path)}' is not a hot-reloadable Vega plugin; restart is required."));
        }

        LoadedPlugin? previous;
        bool unreclaimed;
        lock (sync)
        {
            loaded.TryGetValue(path, out previous);
            previous ??= loaded.Values.FirstOrDefault(plugin =>
                string.Equals(plugin.Name, staged.Name, StringComparison.OrdinalIgnoreCase));
            unreclaimed = previous is null && snapshots.Any(pair => pair.Value.State == ModuleLoadState.Degraded &&
                !loaded.ContainsKey(pair.Key) && (string.Equals(pair.Key, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Value.Name, staged.Name, StringComparison.OrdinalIgnoreCase)));
        }

        if (unreclaimed)
        {
            await staged.DiscardAsync().ConfigureAwait(false);
            return new ServerPluginOperationResult(false, true, GetText("The previous plugin activation was not reclaimed; restart is required."));
        }

        if (previous is not null)
        {
            ServerPluginOperationResult unloaded = await UnloadCoreAsync(previous, cancellationToken).ConfigureAwait(false);
            if (!unloaded.Succeeded)
            {
                await staged.DiscardAsync().ConfigureAwait(false);
                MarkRestartRequired(path, unloaded.Message);
                return unloaded with { RestartRequired = true };
            }

            if (!string.Equals(previous.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                lock (sync)
                {
                    snapshots.Remove(previous.Path);
                }
            }
        }

        ServerPluginOperationResult activated = await ActivateAsync(staged, cancellationToken).ConfigureAwait(false);
        if (!activated.Succeeded)
        {
            return activated;
        }

        logger.Log(
            OperationsLogLevel.Information,
            "plugin-loader",
            ServerText($"Server plugin '{staged.Name}' was hot-replaced from '{Path.GetFileName(path)}'."));
        return activated;
    }

    private async Task<ServerPluginOperationResult> ActivateAsync(
        StagedPlugin staged,
        CancellationToken cancellationToken)
    {
        bool duplicate;
        lock (sync)
        {
            duplicate = loaded.Values.Any(plugin =>
                string.Equals(plugin.Name, staged.Name, StringComparison.OrdinalIgnoreCase));
        }

        if (duplicate)
        {
            await staged.DiscardAsync().ConfigureAwait(false);
            return new ServerPluginOperationResult(
                false,
                false,
                GetText($"A server plugin named '{staged.Name}' is already loaded."));
        }

        Guid activationId = Guid.NewGuid();
        string activationPath = staged.AssemblyPath;
        var scope = CreateScope(staged.Name, activationPath, activationId);
        long startedAt = Stopwatch.GetTimestamp();
        string startupFailure;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
            await scope.StartModule(staged.Module!).WaitAsync(TimeSpan.FromMilliseconds(options.StartupTimeoutMilliseconds),
                wait.Token).ConfigureAwait(false);
            var active = new LoadedPlugin(staged, scope);
            lock (sync)
            {
                loaded.Add(active.Path, active);
                snapshots[active.Path] = Snapshot(active, ModuleLoadState.Loaded, Stopwatch.GetElapsedTime(startedAt));
            }

            staged.Detach();
            if (scope.Faults.Quarantined) QueueFaultRetirement(activationPath, activationId);
            return new ServerPluginOperationResult(true, false, GetText($"Server plugin '{active.Name}' is loaded."));
        }
        catch (Exception ex)
        {
            startupFailure = ex.Message;
            logger.Log(
                OperationsLogLevel.Error,
                "plugin-loader",
                ServerText($"Server plugin '{staged.Name}' failed to start."),
                ex);
        }

        // A partially initialized activation may have already registered callbacks or
        // launched owned tasks. Retain and retire it through the same bounded path.
        var failedPlugin = new LoadedPlugin(staged, scope);
        staged.Detach();
        scope = null!;
        lock (sync)
        {
            loaded.Add(failedPlugin.Path, failedPlugin);
            snapshots[failedPlugin.Path] = Snapshot(failedPlugin, ModuleLoadState.Failed, Stopwatch.GetElapsedTime(startedAt)) with
            { Failure = startupFailure };
        }
        ServerPluginOperationResult cleanup = await UnloadCoreAsync(failedPlugin, CancellationToken.None).ConfigureAwait(false);
        string failure = cleanup.Succeeded ? startupFailure : $"{startupFailure} Cleanup: {cleanup.Message}";
        lock (sync)
        {
            snapshots[failedPlugin.Path] = snapshots[failedPlugin.Path] with
            { State = cleanup.Succeeded ? ModuleLoadState.Failed : ModuleLoadState.Degraded, Failure = failure };
        }
        return new ServerPluginOperationResult(false, cleanup.RestartRequired, failure);
    }

    private HotModuleRegistrationScope CreateScope(string name, string assemblyPath, Guid activationId)
    {
        var activation = new PluginActivation(name, Path.Combine(pluginDataRoot, PluginActivation.SafeDirectoryName(name)))
        {
            Id = activationId,
            ConfigurationRoot = pluginConfigurationRoot,
            FaultThreshold = options.FaultThreshold,
            FaultWindow = TimeSpan.FromSeconds(options.FaultWindowSeconds),
            OnQuarantine = () => QueueFaultRetirement(assemblyPath, activationId),
            AssignableGroups = options.IdentityGroupAssignments.GetValueOrDefault(name)
        };
        return new HotModuleRegistrationScope(services, activation, pluginServices);
    }

    private void QueueFaultRetirement(string path, Guid activationId) =>
        _ = Task.Run(() => RetireFaultedAsync(path, activationId));

    private async Task RetireFaultedAsync(string path, Guid activationId)
    {
        try
        {
            await mutation.WaitAsync(shutdown.Token).ConfigureAwait(false);
            try
            {
                LoadedPlugin? plugin;
                lock (sync)
                {
                    if (!loaded.TryGetValue(path, out plugin) || plugin.Scope?.ActivationId != activationId ||
                        !plugin.Scope!.Faults.Quarantined) return;
                }
                if (!shutdown.IsCancellationRequested) await UnloadCoreAsync(plugin, CancellationToken.None).ConfigureAwait(false);
            }
            finally { mutation.Release(); }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MarkRestartRequired(path, GetText("Faulted plugin retirement failed."));
            logger.Log(OperationsLogLevel.Error, "plugin-loader", ServerText("Could not retire quarantined server plugin."), ex);
        }
    }

    private static ModuleOperationsSnapshot WithFaults(ModuleOperationsSnapshot snapshot, PluginExecutionGuard.FaultSnapshot faults) =>
        snapshot with
        {
            State = faults.Quarantined && snapshot.State == ModuleLoadState.Loaded ? ModuleLoadState.Degraded : snapshot.State,
            FaultCount = faults.Count, LastFaultOperation = faults.Operation, LastFaultSummary = faults.Summary,
            Failure = faults.Quarantined ? snapshot.Failure ?? GetText("Plugin callback breaker tripped.") : snapshot.Failure
        };

    private async Task<ServerPluginOperationResult> UnloadCoreAsync(
        LoadedPlugin plugin,
        CancellationToken cancellationToken)
    {
        // Keep the activation in the catalog until cleanup actually completes. This
        // prevents a replacement from running beside non-cooperative callbacks.
        TimeSpan timeout = TimeSpan.FromMilliseconds(options.UnloadTimeoutMilliseconds);
        long retirementStarted = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(timeout);
        if (plugin.ReleaseTask is null && plugin.Scope is not null)
        {
            try { await plugin.Scope.DrainForRetirementAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return RetirementTimeout(plugin, GetText("Plugin callbacks or lifetime tasks did not drain within the unload timeout."));
            }
        }

        var faults = plugin.Scope?.Faults ?? plugin.RetiredFaults;
        plugin.RetiredFaults = faults;
        // Even synchronously blocked plugin Stop/Dispose code must not monopolize
        // the mutation lane. Track the actual release and never execute it twice.
        if (plugin.ReleaseTask is null)
        {
            TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(retirementStarted);
            // Use a separate token from the host's wait: plugin cancellation callbacks
            // may themselves block. Its source survives until the actual release ends.
            var releaseDeadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            plugin.ReleaseTask = Task.Run(async () =>
            {
                using (releaseDeadline)
                    return await ReleaseAsync(plugin, releaseDeadline.Token).ConfigureAwait(false);
            });
        }
        (WeakReference contextReference, Exception? cleanupFailure) release;
        try { release = await plugin.ReleaseTask.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return RetirementTimeout(plugin, GetText("Plugin stop or disposal did not complete within the unload timeout."));
        }
        var (contextReference, cleanupFailure) = release;
        lock (sync) loaded.Remove(plugin.Path);
        bool collected = await WaitForCollectionAsync(contextReference, CancellationToken.None).ConfigureAwait(false);
        bool succeeded = cleanupFailure is null && collected;
        string? error = cleanupFailure?.Message;
        if (!collected)
        {
            error = GetText("The collectible AssemblyLoadContext is still referenced after cleanup.");
        }

        lock (sync)
        {
            snapshots[plugin.Path] = WithFaults(new ModuleOperationsSnapshot(
                plugin.Name,
                plugin.Version,
                succeeded ? ModuleLoadState.Disabled : ModuleLoadState.Degraded,
                plugin.Dependencies,
                TimeSpan.Zero,
                error), faults);
        }

        if (!succeeded)
        {
            MarkRestartRequired(plugin.Path, error!);
            logger.Log(
                OperationsLogLevel.Error,
                "plugin-loader",
                ServerText($"Server plugin '{plugin.Name}' detached incompletely; restart is required."),
                cleanupFailure);
            return new ServerPluginOperationResult(false, true, error!);
        }

        logger.Log(
            OperationsLogLevel.Information,
            "plugin-loader",
            ServerText($"Server plugin '{plugin.Name}' was stopped, detached and unloaded."));
        return new ServerPluginOperationResult(true, false, GetText($"Server plugin '{plugin.Name}' is unloaded."));
    }

    private ServerPluginOperationResult RetirementTimeout(LoadedPlugin plugin, string message)
    {
        lock (sync)
        {
            snapshots[plugin.Path] = WithFaults(snapshots[plugin.Path] with
            {
                State = ModuleLoadState.Degraded,
                Failure = message
            }, plugin.Scope?.Faults ?? plugin.RetiredFaults);
        }
        MarkRestartRequired(plugin.Path, message);
        logger.Log(OperationsLogLevel.Error, "plugin-loader",
            ServerText($"Server plugin '{plugin.Name}' is quarantined; {message}"));
        return new ServerPluginOperationResult(false, true, message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference ContextReference, Exception? Failure)> ReleaseAsync(
        LoadedPlugin plugin,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        IHotReloadableVegaModule? module = plugin.Module;
        HotModuleRegistrationScope? scope = plugin.Scope;
        ServerPluginLoadContext? context = plugin.Context;
        var contextReference = new WeakReference(context, trackResurrection: false);

        try
        {
            if (scope is not null)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        try
        {
            if (module is not null)
            {
                await module.StopAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        try
        {
            if (module is not null)
            {
                await module.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = failure is null ? ex : new AggregateException(failure, ex);
        }

        plugin.Detach();
        module = null;
        scope = null;
        context?.Unload();
        context = null;
        return (contextReference, failure);
    }

    private async Task<bool> WaitForCollectionAsync(
        WeakReference contextReference,
        CancellationToken cancellationToken)
    {
        long deadline = Stopwatch.GetTimestamp() +
            (long)(options.UnloadTimeoutMilliseconds / 1000d * Stopwatch.Frequency);
        do
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (!contextReference.IsAlive)
            {
                return true;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        while (Stopwatch.GetTimestamp() < deadline);

        return !contextReference.IsAlive;
    }

    private async Task ApplyDeploymentChangeAsync(string path, CancellationToken stopping)
    {
        try
        {
            await ProcessDeploymentAsync(path, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MarkRestartRequired(path, ex.Message);
            logger.Log(OperationsLogLevel.Error, "plugin-loader",
                ServerText($"ServerPlugins change processing failed for '{Path.GetFileName(path)}'."), ex);
        }
    }

    private async Task ProcessDeploymentAsync(string path, CancellationToken cancellationToken)
    {
        RecordChangedFile(path);
        if (!options.Enabled)
        {
            MarkRestartRequired(path, null);
            logger.Log(
                OperationsLogLevel.Warning,
                "plugin-loader",
                ServerText($"ServerPlugins changed ({Path.GetFileName(path)}); hot reload is disabled and restart is required."));
            return;
        }

        await mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ServerPluginOperationResult result;
            if (File.Exists(path))
            {
                result = await ReplaceAsync(path, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                LoadedPlugin? current;
                lock (sync)
                {
                    loaded.TryGetValue(path, out current);
                }

                if (current is null)
                {
                    bool knownHotPlugin;
                    lock (sync)
                    {
                        knownHotPlugin = snapshots.ContainsKey(path);
                    }
                    if (!knownHotPlugin)
                    {
                        MarkRestartRequired(path, GetText("A non-hot-reloadable server module was removed."));
                    }
                    return;
                }

                result = await UnloadCoreAsync(current, cancellationToken).ConfigureAwait(false);
            }

            if (!result.Succeeded && result.RestartRequired)
            {
                MarkRestartRequired(path, result.Message);
            }
        }
        finally
        {
            mutation.Release();
        }
    }

    private string? ResolvePluginPath(string plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin))
        {
            return null;
        }

        LoadedPlugin? active = FindLoaded(plugin);
        if (active is not null)
        {
            return active.Path;
        }

        string fileName = Path.GetFileName(plugin);
        string direct = Path.Combine(directory, fileName);
        if (File.Exists(direct))
        {
            return Path.GetFullPath(direct);
        }

        // A retired plugin remains in the catalog under its descriptor name, not
        // necessarily its assembly filename. Permit explicit reactivation by that name.
        lock (sync)
        {
            string[] matches = snapshots.Where(pair =>
                string.Equals(pair.Value.Name, plugin, StringComparison.OrdinalIgnoreCase) && File.Exists(pair.Key))
                .Select(static pair => pair.Key).Take(2).ToArray();
            if (matches.Length == 1) return matches[0];
        }

        return Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(path =>
                string.Equals(Path.GetFileNameWithoutExtension(path), plugin, StringComparison.OrdinalIgnoreCase));
    }

    private LoadedPlugin? FindLoaded(string plugin)
    {
        lock (sync)
        {
            return loaded.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, plugin, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(candidate.Path), plugin, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileNameWithoutExtension(candidate.Path), plugin, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RecordChangedFile(string path)
    {
        lock (sync)
        {
            changedAt = DateTimeOffset.UtcNow;
            if (changedFiles.Count < MaximumChangedFiles)
            {
                changedFiles.Add(Path.GetFileName(path));
            }
        }
    }

    private void MarkRestartRequired(string path, string? reason)
    {
        lock (sync)
        {
            restartRequired = true;
            changedAt ??= DateTimeOffset.UtcNow;
            if (changedFiles.Count < MaximumChangedFiles)
            {
                changedFiles.Add(Path.GetFileName(path));
            }

            if (!string.IsNullOrWhiteSpace(reason))
            {
                failure = reason;
            }
        }
    }

    private void ReportWatcherFailure(Exception exception)
    {
        lock (sync)
        {
            watcherFailure = exception.Message;
        }
        MarkRestartRequired(directory, exception.Message);
        logger.Log(
            OperationsLogLevel.Error,
            "plugin-loader",
            ServerText("ServerPlugins watcher failed; restart is required and further changes may not be detected."),
            exception);
    }

    private static ModuleOperationsSnapshot Snapshot(
        LoadedPlugin plugin,
        ModuleLoadState state,
        TimeSpan startupDuration,
        string? failure = null) =>
        new(plugin.Name, plugin.Version, state, plugin.Dependencies, startupDuration, failure);

    private static ServerPluginOperationResult DisabledResult() => new(
        false,
        false,
        GetText("Server plugin hot reload is disabled in config/modules.json."));

    private sealed class LoadedPlugin
    {
        public LoadedPlugin(StagedPlugin staged, HotModuleRegistrationScope scope)
        {
            Path = staged.AssemblyPath;
            Name = staged.Name;
            Version = staged.Version;
            Dependencies = staged.Dependencies;
            Context = staged.Context!;
            Module = staged.Module!;
            Scope = scope;
        }

        public string Path { get; }
        public string Name { get; }
        public string Version { get; }
        public IReadOnlyList<string> Dependencies { get; }
        public ServerPluginLoadContext? Context { get; private set; }
        public IHotReloadableVegaModule? Module { get; private set; }
        public HotModuleRegistrationScope? Scope { get; private set; }
        public Task<(WeakReference ContextReference, Exception? Failure)>? ReleaseTask { get; set; }
        public PluginExecutionGuard.FaultSnapshot RetiredFaults { get; set; }

        public void Detach()
        {
            Context = null;
            Module = null;
            Scope = null;
        }
    }
}
