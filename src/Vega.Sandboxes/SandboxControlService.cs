using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

public sealed class SandboxControlService : ISandboxControlService
{
    private readonly object sync = new();
    private readonly string baseDirectory;
    private readonly SandboxProcessSupervisor processes;
    private readonly string instancesRoot;
    private readonly SandboxOptions options;
    private int primaryPort;
    private readonly SandboxCatalog catalog;
    private readonly SandboxMaterializer materializer;
    private readonly SandboxTemplateBuilder templateBuilder;
    private readonly IOperationsLogger logger;
    private readonly ISandboxSscStore sscStore;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    // One launch at a time. The launching world remains reserved while other
    // worlds can be probed and stopped during generation and startup.
    private volatile Launch? pendingLaunch;
    private sealed class Launch(SandboxRuntimeState state)
    {
        internal SandboxRuntimeState State { get; } = state;
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<WorldId, SandboxRuntimeState> states;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task monitor;
    private volatile bool disposed;

    public SandboxControlService(
        string baseDirectory,
        SandboxOptions options,
        IOperationsLogger logger,
        string? executablePath = null,
        ISandboxSscStore? sscStore = null,
        Func<string, long>? availableFreeSpace = null,
        int primaryPort = 7777)
    {
        this.baseDirectory = Path.GetFullPath(baseDirectory);
        this.options = options;
        this.primaryPort = primaryPort;
        this.logger = logger;
        string resolvedExecutable = Path.GetFullPath(executablePath ?? Environment.ProcessPath ??
            throw new InvalidOperationException(GetText("Current Vega executable path is unavailable.")));
        string dataRoot = Path.Combine(this.baseDirectory, "data", "sandboxes");
        instancesRoot = Path.Combine(dataRoot, "instances");
        catalog = new SandboxCatalog(Path.Combine(dataRoot, "catalog.json"));
        materializer = new SandboxMaterializer(
            instancesRoot,
            options.MaximumInstanceMegabytes,
            availableFreeSpace);
        templateBuilder = new SandboxTemplateBuilder(this.baseDirectory, resolvedExecutable, options, logger);
        processes = new SandboxProcessSupervisor(dataRoot, resolvedExecutable, options, logger);
        this.sscStore = sscStore ?? new SandboxSscStore(Path.Combine(dataRoot, "ssc.json"));
        states = catalog.Snapshot().ToDictionary(
            static descriptor => descriptor.WorldId,
            static descriptor => new SandboxRuntimeState(descriptor));
        foreach (SandboxRuntimeState state in states.Values) processes.Reconcile(state);
        ReportOrphanedInstanceDirectories();
        monitor = MonitorAsync(stopping.Token);
    }

    public IReadOnlyList<SandboxStatus> Snapshot()
    {
        lock (sync)
        {
            return states.Values
                .OrderBy(static state => state.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(state => state.Snapshot(state == pendingLaunch?.State))
                .ToArray();
        }
    }

    /// <summary>Read the current backend names without scanning world files or probing processes.</summary>
    public string[] SnapshotPlayerNames(WorldId? except = null)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-options.HeartbeatTimeoutSeconds);
        lock (sync)
            return states.Values.Where(s => s != pendingLaunch?.State && s.Descriptor.WorldId != except && s.State == SandboxLifecycleState.Ready &&
                    s.LastHeartbeatAt >= cutoff)
                .SelectMany(s => s.Players).Select(p => p.Name).ToArray();
    }

    public async ValueTask<SandboxOperationResult> CreateAsync(
        SandboxCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!options.Enabled)
        {
            return Rejected("sandbox.disabled", GetText("Sandbox management is disabled."));
        }

        // Take an immutable copy before waiting on another world's lifecycle operation.
        try
        {
            request = request with
            {
                EnabledModules = SandboxModulePlan.Names(request.EnabledModules),
                ServerPlugins = request.ServerPlugins is null ? null : SandboxModulePlan.Names(request.ServerPlugins)
            };
        }
        catch (ArgumentException ex) { return Rejected("sandbox.invalid_modules", ex.Message); }

        var worldId = new WorldId(request.WorldId.Trim());
        await EnterOperationAsync(worldId, cancellationToken).ConfigureAwait(false);
        string? generatedTemplate = null;
        bool templateCommitted = false;
        try
        {
            SandboxMaterializer.ValidateWorldId(worldId);
            ArgumentNullException.ThrowIfNull(request.BuildProtection);
            request.BuildProtection.Validate();
            if (request.IsolationLevel != SandboxIsolationLevel.Process)
                return Rejected("sandbox.isolation_unavailable", GetText("Level 1 scenes do not support independent world simulation. Select Level 2."));
            if (states.TryGetValue(worldId, out var existing))
                return DescribeExistingCreation(worldId, request, existing);

            ValidateCreate(request);
            string instance = materializer.InstancePath(worldId);
            string source;
            int port = request.ListenerPort ?? NextPort();
            if (port == primaryPort || states.Values.Any(state => state.Descriptor.ListenerPort == port))
            {
                return Conflict("sandbox.port_in_use", GetText($"Sandbox port {port} is already assigned."));
            }

            if (request.Generation is not null)
            {
                if (Directory.Exists(Path.GetDirectoryName(instance)))
                    return Conflict("sandbox.instance_exists", GetText("An existing instance directory must be recovered before creating a sandbox."));
                // A generated sandbox has a plan, not a source template. The native backend will
                // generate its instance world on the first explicit start.
                source = string.Empty;
            }
            else if (request.Schematic is { } schematic)
            {
                if (CheckTemplateCreation(request, instance) is { } rejection) return rejection;
                generatedTemplate = await templateBuilder.BuildAsync(worldId, request.SourceWorldPath, schematic, cancellationToken).ConfigureAwait(false);
                source = generatedTemplate;
            }
            else
            {
                source = Path.GetFullPath(request.SourceWorldPath ?? throw new ArgumentException(GetText("A source world is required.")));
                if (request.Persistence == SandboxPersistenceMode.External) instance = source;
            }

            var descriptor = CreateDescriptor(request, worldId, source, instance, port);
            var state = new SandboxRuntimeState(descriptor);
            state.State = SandboxLifecycleState.Materializing;
            lock (sync) states.Add(worldId, state);
            try
            {
                if (descriptor.Persistence != SandboxPersistenceMode.External && descriptor.Generation is null)
                {
                    await materializer.MaterializeAsync(worldId, source, cancellationToken).ConfigureAwait(false);
                }

                state.State = SandboxLifecycleState.Stopped;
                catalog.Add(descriptor);
                templateCommitted = true;
                state.Log(logger, "created");
                return state.Applied(GetText($"Sandbox '{worldId}' created."));
            }
            catch
            {
                lock (sync) states.Remove(worldId);
                if (generatedTemplate is not null && !templateCommitted)
                {
                    // The directory was proven absent before building; do not leave an instance
                    // that a later retry could mistake for a successfully created schematic world.
                    try { materializer.Destroy(descriptor); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { logger.Log(OperationsLogLevel.Warning, "sandbox-schematic", ServerText("Could not clean up uncommitted instance."), ex); }
                }
                throw;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or SocketException or InvalidOperationException)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Sandbox creation failed."), ex);
            return Failed("sandbox.create_failed", ex.Message);
        }
        finally
        {
            try { if (generatedTemplate is not null && !templateCommitted) templateBuilder.Remove(generatedTemplate); }
            finally { operationGate.Release(); }
        }
    }

    private SandboxOperationResult DescribeExistingCreation(WorldId worldId, SandboxCreateRequest request, SandboxRuntimeState existing)
    {
        if (request.Schematic is not null)
            return Conflict("sandbox.exists", GetText($"Schematic creation requires an unused sandbox ID; '{worldId}' already exists."));
        ValidateCreate(request);
        if (request.Generation is null && request.SourceWorldPath is null) return Rejected("sandbox.missing_source", GetText("A source world is required."));
        string requestedSource = request.Generation is null ? Path.GetFullPath(request.SourceWorldPath!) : string.Empty;
        return string.Equals(existing.Descriptor.DisplayName, request.DisplayName.Trim(), StringComparison.Ordinal) &&
               string.Equals(existing.Descriptor.SourceWorldPath, requestedSource, StringComparison.OrdinalIgnoreCase) &&
               existing.Descriptor.Generation == request.Generation &&
               existing.Descriptor.Persistence == request.Persistence &&
               existing.Descriptor.PlayerCapacity == request.PlayerCapacity &&
               existing.Descriptor.SscMode == request.SscMode &&
               existing.Descriptor.InitialBuildProtection == request.BuildProtection &&
               existing.Descriptor.Access.Mode == request.Access.Mode &&
               string.Equals(existing.Descriptor.Access.Permission, request.Access.Permission, StringComparison.OrdinalIgnoreCase) &&
               (existing.Descriptor.Access.AllowedAccounts ?? new HashSet<string>()).SetEquals(request.Access.AllowedAccounts ?? new HashSet<string>()) &&
               existing.Descriptor.EnabledModules.SetEquals(request.EnabledModules) &&
               (existing.Descriptor.ServerPlugins is { } plugins
                   ? request.ServerPlugins is not null && plugins.SetEquals(request.ServerPlugins)
                   : request.ServerPlugins is null) &&
               existing.Descriptor.IdleTimeToLive == (request.IdleTimeToLive ?? (request.Persistence == SandboxPersistenceMode.Temporary
                   ? TimeSpan.FromMinutes(options.DefaultIdleTtlMinutes) : null)) &&
               (request.ListenerPort is null || existing.Descriptor.ListenerPort == request.ListenerPort)
            ? existing.Already(GetText($"Sandbox '{worldId}' already exists with the requested descriptor."))
            : Conflict("sandbox.exists", GetText($"Sandbox '{worldId}' already exists with a different descriptor."));
    }

    private SandboxOperationResult? CheckTemplateCreation(SandboxCreateRequest request, string instance)
    {
        if (request.Persistence is not (SandboxPersistenceMode.Temporary or SandboxPersistenceMode.Persistent))
            return Rejected("sandbox.schematic_external", GetText("Schematic creation requires a newly managed sandbox, not an external world."));
        if (Directory.Exists(Path.GetDirectoryName(instance)))
            return Conflict("sandbox.instance_exists", GetText("An existing instance directory must be recovered before creating a sandbox."));
        int active;
        lock (sync) active = states.Values.Count(state => state == pendingLaunch?.State || state.Process is { HasExited: false });
        if (active >= options.MaximumActiveWorlds)
            return Rejected("sandbox.admission_budget", GetText("The global active-sandbox budget is full."));
        return null;
    }

    private SandboxDescriptor CreateDescriptor(SandboxCreateRequest request, WorldId worldId, string source, string instance, int port)
    {
        return new SandboxDescriptor(
            worldId,
            request.DisplayName.Trim(),
            source,
            instance,
            request.Persistence,
            request.PlayerCapacity,
            request.Access with
            {
                AllowedAccounts = request.Access.AllowedAccounts is null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(request.Access.AllowedAccounts, StringComparer.OrdinalIgnoreCase)
            },
            request.IdleTimeToLive ?? (request.Persistence == SandboxPersistenceMode.Temporary
                ? TimeSpan.FromMinutes(options.DefaultIdleTtlMinutes)
                : null),
            request.SscMode,
            request.EnabledModules,
            port,
            1,
            DateTimeOffset.UtcNow,
            request.Generation is { } generation ? SandboxMaterializer.ComputeGenerationRevision(generation) : SandboxMaterializer.ComputeRevision(source))
            { InitialBuildProtection = request.BuildProtection, IsolationLevel = request.IsolationLevel,
                OwnsSourceTemplate = request.Schematic is not null, Generation = request.Generation, ServerPlugins = request.ServerPlugins };
    }

    public async ValueTask<SandboxOperationResult> StartAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default)
    {
        await EnterOperationAsync(worldId, cancellationToken, startsProcess: true).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async ValueTask<SandboxOperationResult> StopAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default)
    {
        await EnterOperationAsync(worldId, cancellationToken).ConfigureAwait(false);
        try
        {
            return await StopCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async ValueTask<SandboxOperationResult> RestartAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default)
    {
        await EnterOperationAsync(worldId, cancellationToken, startsProcess: true).ConfigureAwait(false);
        try
        {
            if (!TryGet(worldId, out SandboxRuntimeState? state)) return NotFound(worldId);
            bool wasRunning = state.Process is { HasExited: false };
            SandboxOperationResult stopped = await processes.StopAsync(state, cancellationToken).ConfigureAwait(false);
            if (!stopped.IsSuccess) return stopped;
            SandboxOperationResult started = await StartCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
            if (!wasRunning || !started.IsSuccess) return started;
            state.RestartCount++;
            return started with { Sandbox = state.Snapshot() };
        }
        finally
        {
            operationGate.Release();
        }
    }

    public ValueTask<SandboxOperationResult> ResetAsync(
        WorldId worldId,
        string? replacementSource = null,
        CancellationToken cancellationToken = default) => ResetCoreAsync(worldId, replacementSource, null, cancellationToken);

    public ValueTask<SandboxOperationResult> ResetConfirmedAsync(WorldId worldId, long expectedRevision, DateTimeOffset expectedCreatedAt,
        string? replacementSource = null, CancellationToken cancellationToken = default) =>
        ResetCoreAsync(worldId, replacementSource, (expectedRevision, expectedCreatedAt), cancellationToken);

    private async ValueTask<SandboxOperationResult> ResetCoreAsync(WorldId worldId, string? replacementSource,
        (long Revision, DateTimeOffset CreatedAt)? expected, CancellationToken cancellationToken)
    {
        await EnterOperationAsync(worldId, cancellationToken).ConfigureAwait(false);
        SandboxRuntimeState? resetting = null;
        try
        {
            if (!TryGet(worldId, out SandboxRuntimeState? state)) return NotFound(worldId);
            if (expected is { } identity && (state.Descriptor.Revision != identity.Revision || state.Descriptor.CreatedAt != identity.CreatedAt))
                return Conflict("sandbox.revision_conflict", GetText("The observed sandbox descriptor has changed."));
            if (state.Descriptor.Persistence == SandboxPersistenceMode.External)
            {
                return Rejected("sandbox.external_reset", GetText("Externally managed worlds cannot be reset by Vega."));
            }

            SandboxOperationResult stopped = await StopCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
            if (!stopped.IsSuccess) return stopped;
            state.State = SandboxLifecycleState.Resetting;
            resetting = state;
            string source = replacementSource is null
                ? state.Descriptor.SourceWorldPath
                : Path.GetFullPath(replacementSource);
            SandboxWorldGeneration? generation = replacementSource is null ? state.Descriptor.Generation : null;
            if (generation is null)
                await materializer.ResetAsync(state.Descriptor, source, cancellationToken).ConfigureAwait(false);
            else
                materializer.ResetGenerated(state.Descriptor, cancellationToken);
            sscStore.DeleteWorldState(worldId);
            var replacement = state.Descriptor with
            {
                SourceWorldPath = source,
                OwnsSourceTemplate = replacementSource is null && state.Descriptor.OwnsSourceTemplate,
                TemplateRevision = generation is null ? SandboxMaterializer.ComputeRevision(source) : SandboxMaterializer.ComputeGenerationRevision(generation),
                Generation = generation,
                Revision = checked(state.Descriptor.Revision + 1)
            };
            catalog.Replace(replacement);
            state.Descriptor = replacement;
            state.State = SandboxLifecycleState.Stopped;
            state.Failure = null;
            state.Log(logger, "reset");
            return state.Applied(GetText($"Sandbox '{worldId}' reset."));
        }
        catch (OperationCanceledException)
        {
            if (resetting is not null) resetting.State = SandboxLifecycleState.Stopped;
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (resetting is not null)
            {
                resetting.State = SandboxLifecycleState.Failed;
                resetting.Failure = ex.Message;
            }
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText($"Sandbox reset '{worldId}' failed."), ex);
            return Failed("sandbox.reset_failed", ex.Message);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public ValueTask<SandboxOperationResult> DestroyAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default) => DestroyCoreAsync(worldId, null, cancellationToken);

    public ValueTask<SandboxOperationResult> DestroyConfirmedAsync(WorldId worldId, long expectedRevision, DateTimeOffset expectedCreatedAt,
        CancellationToken cancellationToken = default) => DestroyCoreAsync(worldId, (expectedRevision, expectedCreatedAt), cancellationToken);

    private async ValueTask<SandboxOperationResult> DestroyCoreAsync(WorldId worldId,
        (long Revision, DateTimeOffset CreatedAt)? expected, CancellationToken cancellationToken)
    {
        await EnterOperationAsync(worldId, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryGet(worldId, out SandboxRuntimeState? state)) return NotFound(worldId);
            if (expected is { } identity)
            {
                if (state.Descriptor.Revision != identity.Revision || state.Descriptor.CreatedAt != identity.CreatedAt)
                    return Conflict("sandbox.revision_conflict", GetText("The observed sandbox descriptor has changed."));
            }
            SandboxOperationResult stopped = await StopCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
            if (!stopped.IsSuccess) return stopped;
            state.State = SandboxLifecycleState.Destroying;
            materializer.Destroy(state.Descriptor);
            sscStore.DeleteWorldState(worldId);
            catalog.Remove(worldId);
            lock (sync) states.Remove(worldId);
            // Generated templates are owned by Vega; keep any still referenced by another sandbox.
            if (state.Descriptor.OwnsSourceTemplate && state.Descriptor.Persistence != SandboxPersistenceMode.External &&
                !states.Values.Any(other => string.Equals(other.Descriptor.SourceWorldPath, state.Descriptor.SourceWorldPath, StringComparison.OrdinalIgnoreCase)))
                templateBuilder.Remove(state.Descriptor.SourceWorldPath);
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText($"Sandbox '{worldId}' destroyed."));
            return new SandboxOperationResult(SandboxOperationStatus.Applied, Message: GetText($"Sandbox '{worldId}' destroyed."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText($"Sandbox destroy '{worldId}' failed."), ex);
            return Failed("sandbox.destroy_failed", ex.Message);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
        }

        stopping.Cancel();
        try { monitor.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        operationGate.Wait();
        if (pendingLaunch is { } launch)
        {
            operationGate.Release();
            launch.Finished.Task.GetAwaiter().GetResult();
            operationGate.Wait();
        }
        try
        {
            foreach (SandboxRuntimeState state in states.Values)
            {
                if (state.Process is null) continue;
                try
                {
                    processes.StopAsync(state, CancellationToken.None).AsTask().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText($"Sandbox '{state.Descriptor.WorldId}' did not stop cleanly."), ex);
                }
            }
        }
        finally
        {
            operationGate.Release();
            stopping.Dispose();
        }
    }

    private async ValueTask<SandboxOperationResult> StartCoreAsync(WorldId worldId, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return Rejected("sandbox.disabled", GetText("Sandbox management is disabled."));
        if (!TryGet(worldId, out SandboxRuntimeState? state)) return NotFound(worldId);
        if (state.Process is { HasExited: false })
        {
            if (state.State != SandboxLifecycleState.Ready)
                return Conflict("sandbox.not_ready", state.Failure ?? GetText("Sandbox did not reach readiness."));
            state.DesiredRunning = true;
            return state.Already(GetText($"Sandbox '{worldId}' is already ready."));
        }

        int active;
        lock (sync) active = states.Values.Count(static candidate => candidate.Process is { HasExited: false });
        if (active >= options.MaximumActiveWorlds)
        {
            return Rejected("sandbox.admission_budget", GetText("The global active-sandbox budget is full."));
        }

        state.State = SandboxLifecycleState.Starting;
        state.DesiredRunning = true;
        state.Failure = null;
        state.ReleaseProcess();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var launch = new Launch(state);
        pendingLaunch = launch;
        operationGate.Release();
        try
        {
            return await LaunchAsync(state, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            // Restore the caller's gate ownership even after cancellation. Never
            // release same-world waiters before the child and its lease settle.
            await operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            pendingLaunch = null;
            launch.Finished.TrySetResult();
        }
    }

    private async ValueTask<SandboxOperationResult> LaunchAsync(SandboxRuntimeState state, CancellationToken cancellationToken)
    {
        var worldId = state.Descriptor.WorldId;
        try
        {
            bool generated = state.Descriptor.Generation is not null;
            string worldPath = generated ? materializer.PrepareGeneratedWorldPath(state.Descriptor)
                : state.Descriptor.Persistence == SandboxPersistenceMode.External
                    ? state.Descriptor.SourceWorldPath
                    : await materializer.MaterializeAsync(worldId, state.Descriptor.SourceWorldPath, cancellationToken).ConfigureAwait(false);
            bool firstGeneration = generated && !File.Exists(worldPath);
            SandboxOperationResult started = await processes.StartAsync(state, worldPath, primaryPort, cancellationToken).ConfigureAwait(false);
            if (firstGeneration && started.IsSuccess)
            {
                try { materializer.ValidateGeneratedWorldFile(worldPath); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    await processes.StopAsync(state, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }
            return started;
        }
        catch (OperationCanceledException)
        {
            state.State = SandboxLifecycleState.Stopped;
            state.DesiredRunning = false;
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            state.State = SandboxLifecycleState.Failed;
            state.DesiredRunning = false;
            state.Failure = ex.Message;
            return new SandboxOperationResult(SandboxOperationStatus.Failed, state.Snapshot(), "sandbox.start_failed", ex.Message);
        }
    }

    private ValueTask<SandboxOperationResult> StopCoreAsync(WorldId worldId, CancellationToken cancellationToken) =>
        TryGet(worldId, out SandboxRuntimeState? state)
            ? processes.StopAsync(state, cancellationToken)
            : ValueTask.FromResult(NotFound(worldId));

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        List<(SandboxRuntimeState State, Guid InstanceId)> pending = [];
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await operationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) continue;
            try
            {
                SandboxRuntimeState[] current;
                lock (sync) current = states.Values.Where(state => state != pendingLaunch?.State && state.Process is not null).ToArray();
                var heartbeats = await Task.WhenAll(current.Select(state => processes.ProbeAsync(state, cancellationToken))).ConfigureAwait(false);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                lock (sync)
                {
                    for (int index = 0; index < current.Length; index++)
                    {
                        SandboxRuntimeState state = current[index];
                        var action = processes.Observe(state, now, heartbeats[index]);
                        if (action != SandboxProcessAction.None) pending.Add((state, state.InstanceId));
                    }
                }
            }
            finally { operationGate.Release(); }

            foreach (var (state, instanceId) in pending)
            {
                await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    WorldId id = state.Descriptor.WorldId;
                    if (state == pendingLaunch?.State || !TryGet(id, out var current) || current != state || state.InstanceId != instanceId) continue;
                    if (state.Process is not null && !state.DesiredRunning)
                        await processes.StopAsync(state, cancellationToken).ConfigureAwait(false);
                }
                finally { operationGate.Release(); }
            }
            pending.Clear();
        }
    }

    private void ReportOrphanedInstanceDirectories()
    {
        if (!Directory.Exists(instancesRoot)) return;
        HashSet<string> known = states.Keys.Select(static id => id.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in Directory.EnumerateDirectories(instancesRoot))
        {
            string name = Path.GetFileName(directory);
            if (!known.Contains(name))
            {
                logger.Log(
                    OperationsLogLevel.Warning,
                    "sandboxes",
                    ServerText($"Orphaned sandbox instance directory detected and preserved: '{directory}'."));
            }
        }
    }

    private int NextPort()
    {
        HashSet<int> occupied = states.Values.Select(static state => state.Descriptor.ListenerPort).ToHashSet();
        for (int port = options.BasePort; port <= 65535; port++)
        {
            if (port == primaryPort || occupied.Contains(port)) continue;
            var listener = new TcpListener(IPAddress.Parse(options.BackendBindAddress), port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start();
                return port;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { }
            finally { listener.Stop(); }
        }

        throw new InvalidOperationException(GetText("No sandbox listener port remains in the configured range."));
    }

    public void PublishPrimaryPort(int port)
    {
        string path = Path.Combine(baseDirectory, "data", "sandboxes", "primary-port");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temporary, path, true);
            Volatile.Write(ref primaryPort, port);
        }
        finally { File.Delete(temporary); }
    }

    public string ChangePrimaryPort(int port, Func<int, Action<int>, string> change)
    {
        if (!operationGate.Wait(0)) throw new InvalidOperationException(GetText("A sandbox operation is in progress. Retry when it finishes."));
        try
        {
            ThrowIfDisposed();
            if (pendingLaunch is not null)
                throw new InvalidOperationException(GetText("A sandbox operation is in progress. Retry when it finishes."));
            if (states.Values.Any(state => state.Descriptor.ListenerPort == port))
                throw new InvalidOperationException(GetText($"Port {port} is assigned to a sandbox."));
            return change(port, PublishPrimaryPort);
        }
        finally { operationGate.Release(); }
    }

    public static int ReadPrimaryPort(string dataRoot, int fallback)
    {
        string path = Path.Combine(dataRoot, "primary-port");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return int.TryParse(reader.ReadToEnd(), out int port) && port is >= 1 and <= 65535
                ? port : throw new InvalidDataException(GetText("Invalid primary listener port."));
        }
        catch (FileNotFoundException) { return fallback; }
    }

    private static void ValidateCreate(SandboxCreateRequest request)
    {
        if (request.Generation is { } generation && (request.SourceWorldPath is not null || request.Schematic is not null ||
            request.Persistence is not (SandboxPersistenceMode.Temporary or SandboxPersistenceMode.Persistent) ||
            !generation.IsValid() || request.DisplayName.Any(char.IsControl)))
            throw new ArgumentException(GetText("Invalid native world generation settings."));
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 128 ||
            request.PlayerCapacity is < 1 or > 255 ||
            request.ListenerPort is < 1 or > 65535 ||
            request.IdleTimeToLive is { } ttl && (ttl < TimeSpan.FromMinutes(1) || ttl > TimeSpan.FromDays(30)) ||
            request.Access.Mode == SandboxAccessMode.Permission && string.IsNullOrWhiteSpace(request.Access.Permission))
        {
            throw new ArgumentException(GetText("Sandbox descriptor contains an invalid display name, capacity, port, TTL or access policy."));
        }
    }

    private bool TryGet(WorldId worldId, [NotNullWhen(true)] out SandboxRuntimeState? state)
    {
        lock (sync) return states.TryGetValue(worldId, out state);
    }

    private static SandboxOperationResult NotFound(WorldId worldId) =>
        new(SandboxOperationStatus.NotFound, ErrorCode: "sandbox.not_found", Message: GetText($"Sandbox '{worldId}' was not found."));

    private static SandboxOperationResult Rejected(string code, string message) =>
        new(SandboxOperationStatus.Rejected, ErrorCode: code, Message: message);

    private static SandboxOperationResult Conflict(string code, string message) =>
        new(SandboxOperationStatus.Conflict, ErrorCode: code, Message: message);

    private static SandboxOperationResult Failed(string code, string message) =>
        new(SandboxOperationStatus.Failed, ErrorCode: code, Message: message);

    private async ValueTask EnterOperationAsync(WorldId world, CancellationToken cancellationToken, bool startsProcess = false)
    {
        while (true)
        {
            await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (disposed)
            {
                operationGate.Release();
                throw new ObjectDisposedException(nameof(SandboxControlService));
            }
            if (pendingLaunch is not { } launch || (!startsProcess && launch.State.Descriptor.WorldId != world)) return;
            operationGate.Release();
            await launch.Finished.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
}
