using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

public sealed class SandboxControlService : ISandboxControlService
{
    private readonly object sync = new();
    private readonly string baseDirectory;
    private readonly string executablePath;
    private readonly string instancesRoot;
    private readonly SandboxOptions options;
    private int primaryPort;
    private readonly SandboxCatalog catalog;
    private readonly SandboxMaterializer materializer;
    private readonly SandboxSchematicTemplateBuilder schematicBuilder;
    private readonly IOperationsLogger logger;
    private readonly byte[] authenticationKey;
    private readonly ISandboxSscStore sscStore;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly SemaphoreSlim startGate;
    private readonly Dictionary<WorldId, RuntimeState> states;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task monitor;
    private bool disposed;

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
        this.executablePath = Path.GetFullPath(executablePath ?? Environment.ProcessPath ??
            throw new InvalidOperationException(GetText("Current Vega executable path is unavailable.")));
        string dataRoot = Path.Combine(this.baseDirectory, "data", "sandboxes");
        instancesRoot = Path.Combine(dataRoot, "instances");
        catalog = new SandboxCatalog(Path.Combine(dataRoot, "catalog.json"));
        materializer = new SandboxMaterializer(
            instancesRoot,
            options.MaximumInstanceMegabytes,
            availableFreeSpace);
        schematicBuilder = new SandboxSchematicTemplateBuilder(this.baseDirectory, this.executablePath, options, logger);
        authenticationKey = SandboxKeyFile.LoadOrCreate(Path.Combine(dataRoot, "control.key"));
        this.sscStore = sscStore ?? new SandboxSscStore(Path.Combine(dataRoot, "ssc.json"));
        startGate = new SemaphoreSlim(options.MaximumConcurrentStarts, options.MaximumConcurrentStarts);
        states = catalog.Snapshot().ToDictionary(
            static descriptor => descriptor.WorldId,
            static descriptor => new RuntimeState(descriptor));
        ReconcileExistingProcesses();
        ReportOrphanedInstanceDirectories();
        monitor = MonitorAsync(stopping.Token);
    }

    public IReadOnlyList<SandboxStatus> Snapshot()
    {
        lock (sync)
        {
            return states.Values
                .OrderBy(static state => state.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(Snapshot)
                .ToArray();
        }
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

        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? generatedTemplate = null;
        bool templateCommitted = false;
        try
        {
            var worldId = new WorldId(request.WorldId.Trim());
            SandboxMaterializer.ValidateWorldId(worldId);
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

            if (request.Schematic is { } schematic)
            {
                if (CheckSchematicCreation(request, instance) is { } rejection) return rejection;
                generatedTemplate = await schematicBuilder.BuildAsync(worldId, request.SourceWorldPath, schematic, cancellationToken).ConfigureAwait(false);
                source = generatedTemplate;
            }
            else
            {
                source = Path.GetFullPath(request.SourceWorldPath ?? throw new ArgumentException(GetText("A source world is required.")));
                if (request.Persistence == SandboxPersistenceMode.External) instance = source;
            }

            var descriptor = CreateDescriptor(request, worldId, source, instance, port);
            var state = new RuntimeState(descriptor);
            state.State = SandboxLifecycleState.Materializing;
            lock (sync) states.Add(worldId, state);
            try
            {
                if (descriptor.Persistence != SandboxPersistenceMode.External)
                {
                    await materializer.MaterializeAsync(worldId, source, cancellationToken).ConfigureAwait(false);
                }

                state.State = SandboxLifecycleState.Stopped;
                catalog.Add(descriptor);
                templateCommitted = true;
                Log("created", state);
                return Applied(state, GetText($"Sandbox '{worldId}' created."));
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
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Sandbox creation failed."), ex);
            return Failed("sandbox.create_failed", ex.Message);
        }
        finally
        {
            try { if (generatedTemplate is not null && !templateCommitted) schematicBuilder.Remove(generatedTemplate); }
            finally { operationGate.Release(); }
        }
    }

    private SandboxOperationResult DescribeExistingCreation(WorldId worldId, SandboxCreateRequest request, RuntimeState existing)
    {
        if (request.Schematic is not null)
            return Conflict("sandbox.exists", GetText($"Schematic creation requires an unused sandbox ID; '{worldId}' already exists."));
        if (request.SourceWorldPath is null) return Rejected("sandbox.missing_source", GetText("A source world is required."));
        string requestedSource = Path.GetFullPath(request.SourceWorldPath);
        return string.Equals(existing.Descriptor.DisplayName, request.DisplayName.Trim(), StringComparison.Ordinal) &&
               string.Equals(existing.Descriptor.SourceWorldPath, requestedSource, StringComparison.OrdinalIgnoreCase) &&
               existing.Descriptor.Persistence == request.Persistence &&
               existing.Descriptor.PlayerCapacity == request.PlayerCapacity &&
               existing.Descriptor.SscMode == request.SscMode &&
               existing.Descriptor.Access.Mode == request.Access.Mode &&
               string.Equals(existing.Descriptor.Access.Permission, request.Access.Permission, StringComparison.OrdinalIgnoreCase) &&
               (existing.Descriptor.Access.AllowedAccounts ?? new HashSet<string>()).SetEquals(request.Access.AllowedAccounts ?? new HashSet<string>()) &&
               existing.Descriptor.EnabledModules.SetEquals(request.EnabledModules) &&
               existing.Descriptor.IdleTimeToLive == (request.IdleTimeToLive ?? (request.Persistence == SandboxPersistenceMode.Temporary
                   ? TimeSpan.FromMinutes(options.DefaultIdleTtlMinutes) : null)) &&
               (request.ListenerPort is null || existing.Descriptor.ListenerPort == request.ListenerPort)
            ? Already(existing, GetText($"Sandbox '{worldId}' already exists with the requested descriptor."))
            : Conflict("sandbox.exists", GetText($"Sandbox '{worldId}' already exists with a different descriptor."));
    }

    private SandboxOperationResult? CheckSchematicCreation(SandboxCreateRequest request, string instance)
    {
        if (request.Persistence is not (SandboxPersistenceMode.Temporary or SandboxPersistenceMode.Persistent))
            return Rejected("sandbox.schematic_external", GetText("Schematic creation requires a newly managed sandbox, not an external world."));
        if (Directory.Exists(Path.GetDirectoryName(instance)))
            return Conflict("sandbox.instance_exists", GetText("An existing instance directory must be recovered before schematic creation."));
        int active;
        lock (sync) active = states.Values.Count(static state => state.Process is { HasExited: false });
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
            new HashSet<string>(request.EnabledModules, StringComparer.OrdinalIgnoreCase),
            port,
            1,
            DateTimeOffset.UtcNow,
            SandboxMaterializer.ComputeRevision(source));
    }

    public async ValueTask<SandboxOperationResult> StartAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
        ThrowIfDisposed();
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StopCoreAsync(worldId, false, cancellationToken).ConfigureAwait(false);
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
        ThrowIfDisposed();
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SandboxOperationResult stopped = await StopCoreAsync(worldId, true, cancellationToken).ConfigureAwait(false);
            return stopped.Status == SandboxOperationStatus.NotFound
                ? stopped
                : await StartCoreAsync(worldId, cancellationToken).ConfigureAwait(false);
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
        ThrowIfDisposed();
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryGet(worldId, out RuntimeState? state)) return NotFound(worldId);
            if (expected is { } identity && (state.Descriptor.Revision != identity.Revision || state.Descriptor.CreatedAt != identity.CreatedAt))
                return Conflict("sandbox.revision_conflict", GetText("The observed sandbox descriptor has changed."));
            if (state.Descriptor.Persistence == SandboxPersistenceMode.External)
            {
                return Rejected("sandbox.external_reset", GetText("Externally managed worlds cannot be reset by Vega."));
            }

            bool restart = state.DesiredRunning || state.Process is { HasExited: false };
            SandboxOperationResult stopped = await StopCoreAsync(worldId, restart, cancellationToken).ConfigureAwait(false);
            if (!stopped.IsSuccess) return stopped;
            state.State = SandboxLifecycleState.Resetting;
            string source = replacementSource is null
                ? state.Descriptor.SourceWorldPath
                : Path.GetFullPath(replacementSource);
            await materializer.ResetAsync(state.Descriptor, source, cancellationToken).ConfigureAwait(false);
            sscStore.DeleteWorldState(worldId);
            state.Descriptor = state.Descriptor with
            {
                SourceWorldPath = source,
                TemplateRevision = SandboxMaterializer.ComputeRevision(source),
                Revision = checked(state.Descriptor.Revision + 1)
            };
            catalog.Replace(state.Descriptor);
            state.State = SandboxLifecycleState.Stopped;
            Log("reset", state);
            return restart
                ? await StartCoreAsync(worldId, cancellationToken).ConfigureAwait(false)
                : Applied(state, GetText($"Sandbox '{worldId}' reset."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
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
        ThrowIfDisposed();
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryGet(worldId, out RuntimeState? state)) return NotFound(worldId);
            if (expected is { } identity)
            {
                if (state.Descriptor.Revision != identity.Revision || state.Descriptor.CreatedAt != identity.CreatedAt)
                    return Conflict("sandbox.revision_conflict", GetText("The observed sandbox descriptor has changed."));
                if (state.Descriptor.Persistence == SandboxPersistenceMode.External)
                    return Rejected("sandbox.external_destroy", GetText("Confirmed management only applies to Vega-owned sandbox instances."));
            }
            SandboxOperationResult stopped = await StopCoreAsync(worldId, false, cancellationToken).ConfigureAwait(false);
            if (!stopped.IsSuccess) return stopped;
            state.State = SandboxLifecycleState.Destroying;
            materializer.Destroy(state.Descriptor);
            sscStore.DeleteWorldState(worldId);
            catalog.Remove(worldId);
            lock (sync) states.Remove(worldId);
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
        if (disposed) return;
        WorldId[] running;
        lock (sync)
        {
            running = states.Values
                .Where(static state => state.Process is { HasExited: false })
                .Select(static state => state.Descriptor.WorldId)
                .ToArray();
        }

        foreach (WorldId worldId in running)
        {
            try
            {
                StopAsync(worldId).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText($"Sandbox '{worldId}' did not stop cleanly."), ex);
            }
        }

        stopping.Cancel();
        try { monitor.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        disposed = true;
        stopping.Dispose();
        operationGate.Dispose();
        startGate.Dispose();
    }

    private async ValueTask<SandboxOperationResult> StartCoreAsync(WorldId worldId, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return Rejected("sandbox.disabled", GetText("Sandbox management is disabled."));
        if (!TryGet(worldId, out RuntimeState? state)) return NotFound(worldId);
        if (state.Process is { HasExited: false } && state.State == SandboxLifecycleState.Ready)
        {
            state.DesiredRunning = true;
            return Already(state, GetText($"Sandbox '{worldId}' is already ready."));
        }

        int active;
        lock (sync) active = states.Values.Count(static candidate => candidate.Process is { HasExited: false });
        if (active >= options.MaximumActiveWorlds)
        {
            return Rejected("sandbox.admission_budget", GetText("The global active-sandbox budget is full."));
        }

        await startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            state.State = SandboxLifecycleState.Starting;
            state.DesiredRunning = true;
            state.Failure = null;
            string worldPath = state.Descriptor.Persistence == SandboxPersistenceMode.External
                ? state.Descriptor.SourceWorldPath
                : await materializer.MaterializeAsync(worldId, state.Descriptor.SourceWorldPath, cancellationToken).ConfigureAwait(false);
            Guid instanceId = Guid.NewGuid();
            string statusPath = StatusPath(worldId);
            if (File.Exists(statusPath)) File.Delete(statusPath);
            Process process = Launch(state.Descriptor, worldPath, instanceId, statusPath);
            state.Process = process;
            state.InstanceId = instanceId;
            state.StartedAt = DateTimeOffset.UtcNow;
            state.ReadyAt = null;
            state.StatusPath = statusPath;
            Log("starting", state);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.StartTimeoutSeconds));
            try
            {
                while (!timeout.IsCancellationRequested)
                {
                    if (process.HasExited)
                    {
                        throw new InvalidOperationException(GetText($"Backend exited with code {process.ExitCode} before readiness."));
                    }

                    if (TryRefreshHeartbeat(state) && state.State == SandboxLifecycleState.Ready)
                    {
                        Log("ready", state);
                        return Applied(state, GetText($"Sandbox '{worldId}' is ready on port {state.Descriptor.ListenerPort}."));
                    }

                    await Task.Delay(250, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryTerminate(process);
                state.State = SandboxLifecycleState.Failed;
                state.Failure = GetText("Readiness handshake timed out.");
                state.DesiredRunning = false;
                return new SandboxOperationResult(
                    SandboxOperationStatus.TimedOut,
                    Snapshot(state),
                    "sandbox.start_timeout",
                    state.Failure);
            }
            catch (OperationCanceledException)
            {
                TryTerminate(process);
                state.Process = null;
                state.State = SandboxLifecycleState.Stopped;
                state.DesiredRunning = false;
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                TryTerminate(process);
                state.State = SandboxLifecycleState.Failed;
                state.Failure = ex.Message;
                state.DesiredRunning = false;
                return Failed("sandbox.start_failed", ex.Message, state);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Failed("sandbox.start_failed", GetText("Sandbox did not reach readiness."), state);
        }
        finally
        {
            startGate.Release();
        }
    }

    private async ValueTask<SandboxOperationResult> StopCoreAsync(
        WorldId worldId,
        bool preserveDesiredRunning,
        CancellationToken cancellationToken)
    {
        if (!TryGet(worldId, out RuntimeState? state)) return NotFound(worldId);
        bool desired = preserveDesiredRunning && state.DesiredRunning;
        state.DesiredRunning = desired;
        Process? process = state.Process;
        if (process is null || process.HasExited)
        {
            state.State = SandboxLifecycleState.Stopped;
            state.Process = null;
            return Already(state, GetText($"Sandbox '{worldId}' is already stopped."));
        }

        state.State = SandboxLifecycleState.Stopping;
        Log("stopping", state);
        try
        {
            if (!process.StartInfo.RedirectStandardInput)
            {
                throw new IOException(GetText("The reconciled backend has no control stream."));
            }

            await process.StandardInput.WriteLineAsync("shutdown Sandbox control-plane stop").ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.GracefulStopTimeoutSeconds));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText($"Forcing sandbox '{worldId}' to stop."), ex);
            TryTerminate(process);
        }

        process.Dispose();
        state.Process = null;
        state.State = SandboxLifecycleState.Stopped;
        state.LastHeartbeatAt = DateTimeOffset.UtcNow;
        Log("stopped", state);
        return Applied(state, GetText($"Sandbox '{worldId}' stopped."));
    }

    private Process Launch(
        SandboxDescriptor descriptor,
        string worldPath,
        Guid instanceId,
        string statusPath)
    {
        bool managedDll = string.Equals(Path.GetExtension(executablePath), ".dll", StringComparison.OrdinalIgnoreCase);
        string worldRuntime = Path.Combine(instancesRoot, descriptor.WorldId.Value, "runtime");
        string saveDirectory = Path.Combine(worldRuntime, "saves");
        Directory.CreateDirectory(saveDirectory);
        var start = new ProcessStartInfo(managedDll ? "dotnet" : executablePath)
        {
            WorkingDirectory = worldRuntime,
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = OperatingSystem.IsWindows() ? new UnicodeEncoding(false, false) : new UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (managedDll) start.ArgumentList.Add(executablePath);
        start.ArgumentList.Add($"--vega-backend-world-id={descriptor.WorldId.Value}");
        start.ArgumentList.Add($"--vega-backend-instance={instanceId:D}");
        start.ArgumentList.Add($"--vega-backend-status={statusPath}");
        start.ArgumentList.Add($"--vega-backend-modules={string.Join(',', descriptor.EnabledModules)}");
        start.ArgumentList.Add($"--vega-backend-ssc-mode={descriptor.SscMode}");
        start.ArgumentList.Add($"--vega-backend-ssc-store={Path.Combine(baseDirectory, "data", "sandboxes", "ssc.json")}");
        start.ArgumentList.Add($"--vega-backend-primary-port={primaryPort}");
        start.ArgumentList.Add("--vega-ui=headless");
        start.ArgumentList.Add("-world");
        start.ArgumentList.Add(worldPath);
        start.ArgumentList.Add("-savedirectory");
        start.ArgumentList.Add(saveDirectory);
        start.ArgumentList.Add("-ip");
        start.ArgumentList.Add(options.BackendBindAddress);
        start.ArgumentList.Add("-port");
        start.ArgumentList.Add(descriptor.ListenerPort.ToString());
        start.ArgumentList.Add("-maxplayers");
        start.ArgumentList.Add(descriptor.PlayerCapacity.ToString());
        // Sandboxes are reached through the configured bind/proxy endpoint, never UPnP discovery.
        start.ArgumentList.Add("-noupnp");
        start.Environment["VEGA_BACKEND_TOKEN"] = Convert.ToBase64String(authenticationKey);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => LogBackend(descriptor.WorldId, args.Data, false);
        process.ErrorDataReceived += (_, args) => LogBackend(descriptor.WorldId, args.Data, true);
        if (!process.Start()) throw new InvalidOperationException(GetText("Sandbox backend process did not start."));
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await operationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) continue;
            List<(WorldId Id, bool Restart)> actions = [];
            try
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                lock (sync)
                {
                    foreach (RuntimeState state in states.Values)
                    {
                        if (state.Process is not { } process) continue;
                        if (process.HasExited)
                        {
                            process.Dispose();
                            state.Process = null;
                            bool restart = state.DesiredRunning && state.RestartCount < options.MaximumAutomaticRestarts;
                            state.State = restart ? SandboxLifecycleState.Degraded : SandboxLifecycleState.Failed;
                            state.Failure = restart ? GetText("Backend exited; restart scheduled.") : GetText("Backend exited; restart budget exhausted.");
                            if (restart)
                            {
                                state.RestartCount++;
                                state.DesiredRunning = false;
                                actions.Add((state.Descriptor.WorldId, true));
                            }

                            continue;
                        }

                        TryRefreshHeartbeat(state);
                        SampleCpu(state, process, now);
                        if (state.LastHeartbeatAt is DateTimeOffset heartbeat &&
                            now - heartbeat > TimeSpan.FromSeconds(options.HeartbeatTimeoutSeconds))
                        {
                            state.State = SandboxLifecycleState.Degraded;
                            state.Failure = GetText("Backend heartbeat is stale.");
                        }

                        if (state.CpuPercent > options.MaximumCpuPercent)
                        {
                            state.CpuBudgetBreaches++;
                        }
                        else
                        {
                            state.CpuBudgetBreaches = 0;
                        }

                        if (state.CpuBudgetBreaches >= 3)
                        {
                            state.Failure = GetText("Backend exceeded its sustained CPU budget.");
                            state.DesiredRunning = false;
                            actions.Add((state.Descriptor.WorldId, false));
                        }
                        else if (state.WorkingSetBytes > checked((long)options.MaximumWorkingSetMegabytes * 1024 * 1024))
                        {
                            state.Failure = GetText("Backend exceeded its working-set budget.");
                            state.DesiredRunning = false;
                            actions.Add((state.Descriptor.WorldId, false));
                        }
                        else if (state.Descriptor.IdleTimeToLive is TimeSpan ttl && state.OnlinePlayers == 0 &&
                                 state.ReadyAt is DateTimeOffset readyAt && now - readyAt >= ttl)
                        {
                            state.DesiredRunning = false;
                            actions.Add((state.Descriptor.WorldId, false));
                        }
                    }
                }
            }
            finally
            {
                operationGate.Release();
            }

            foreach ((WorldId id, bool restart) in actions.Distinct())
            {
                if (restart)
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.RestartBackoffSeconds), cancellationToken).ConfigureAwait(false);
                    await StartAsync(id, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await StopAsync(id, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private void ReconcileExistingProcesses()
    {
        foreach (RuntimeState state in states.Values)
        {
            state.State = SandboxLifecycleState.Stopped;
            string statusPath = StatusPath(state.Descriptor.WorldId);
            if (!File.Exists(statusPath) ||
                !SandboxHeartbeatCodec.TryRead(statusPath, authenticationKey, out SandboxBackendHeartbeat? heartbeat) ||
                heartbeat is null || heartbeat.WorldId != state.Descriptor.WorldId ||
                !string.Equals(heartbeat.RuntimeVersion, RuntimeVersion, StringComparison.Ordinal) ||
                DateTimeOffset.UtcNow - heartbeat.Timestamp > TimeSpan.FromSeconds(options.HeartbeatTimeoutSeconds))
            {
                continue;
            }

            try
            {
                Process process = Process.GetProcessById(heartbeat.ProcessId);
                if (process.HasExited) continue;
                state.Process = process;
                state.InstanceId = heartbeat.InstanceId;
                state.StatusPath = statusPath;
                state.DesiredRunning = true;
                ApplyHeartbeat(state, heartbeat);
                logger.Log(OperationsLogLevel.Information, "sandboxes", ServerText($"Reconciled running sandbox '{state.Descriptor.WorldId}' (PID {heartbeat.ProcessId})."));
            }
            catch (ArgumentException)
            {
            }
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

    private bool TryRefreshHeartbeat(RuntimeState state)
    {
        if (state.StatusPath is null || !File.Exists(state.StatusPath) ||
            !SandboxHeartbeatCodec.TryRead(state.StatusPath, authenticationKey, out SandboxBackendHeartbeat? heartbeat) ||
            heartbeat is null || heartbeat.WorldId != state.Descriptor.WorldId ||
            !string.Equals(heartbeat.RuntimeVersion, RuntimeVersion, StringComparison.Ordinal) ||
            heartbeat.InstanceId != state.InstanceId || heartbeat.ProcessId != state.Process?.Id)
        {
            return false;
        }

        ApplyHeartbeat(state, heartbeat);
        return true;
    }

    private static void ApplyHeartbeat(RuntimeState state, SandboxBackendHeartbeat heartbeat)
    {
        state.State = heartbeat.State;
        state.LastHeartbeatAt = heartbeat.Timestamp;
        state.StartedAt = heartbeat.StartedAt;
        state.OnlinePlayers = heartbeat.OnlinePlayers;
        state.TicksPerSecond = heartbeat.TicksPerSecond;
        state.WorkingSetBytes = heartbeat.WorkingSetBytes;
        state.ReadyAt ??= heartbeat.State == SandboxLifecycleState.Ready ? heartbeat.Timestamp : null;
        if (heartbeat.State == SandboxLifecycleState.Ready) state.Failure = null;
    }

    private static void SampleCpu(RuntimeState state, Process process, DateTimeOffset now)
    {
        TimeSpan cpu;
        try
        {
            cpu = process.TotalProcessorTime;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (state.LastCpuSampleAt is DateTimeOffset previousAt)
        {
            double elapsed = (now - previousAt).TotalSeconds;
            if (elapsed > 0)
            {
                state.CpuPercent = Math.Max(0,
                    (cpu - state.LastCpuTime).TotalSeconds / elapsed / Environment.ProcessorCount * 100);
            }
        }

        state.LastCpuSampleAt = now;
        state.LastCpuTime = cpu;
    }

    private int NextPort()
    {
        HashSet<int> occupied = states.Values.Select(static state => state.Descriptor.ListenerPort).ToHashSet();
        for (int port = options.BasePort; port <= 65535; port++)
        {
            if (port != primaryPort && !occupied.Contains(port)) return port;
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
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 128 ||
            request.PlayerCapacity is < 1 or > 255 ||
            request.ListenerPort is < 1 or > 65535 ||
            request.IdleTimeToLive is { } ttl && (ttl < TimeSpan.FromMinutes(1) || ttl > TimeSpan.FromDays(30)) ||
            request.Access.Mode == SandboxAccessMode.Permission && string.IsNullOrWhiteSpace(request.Access.Permission))
        {
            throw new ArgumentException(GetText("Sandbox descriptor contains an invalid display name, capacity, port, TTL or access policy."));
        }
    }

    private bool TryGet(WorldId worldId, [NotNullWhen(true)] out RuntimeState? state)
    {
        lock (sync) return states.TryGetValue(worldId, out state);
    }

    private string StatusPath(WorldId worldId) => Path.Combine(instancesRoot, worldId.Value, "backend-status.json");

    private static string RuntimeVersion =>
        typeof(SandboxControlService).Assembly.GetName().Version?.ToString() ?? GetText("unknown");

    private static SandboxStatus Snapshot(RuntimeState state) => new(
        state.Descriptor,
        state.State,
        state.State == SandboxLifecycleState.Ready ? new SandboxEndpoint("127.0.0.1", state.Descriptor.ListenerPort) : null,
        state.Process is { HasExited: false } process ? process.Id : null,
        state.StartedAt,
        state.LastHeartbeatAt,
        state.ReadyAt,
        state.OnlinePlayers,
        state.TicksPerSecond,
        new SandboxResourceSnapshot(state.CpuPercent, state.WorkingSetBytes, File.Exists(state.Descriptor.InstanceWorldPath)
            ? new FileInfo(state.Descriptor.InstanceWorldPath).Length
            : 0),
        state.RestartCount,
        state.Failure,
        state.DesiredRunning);

    private static SandboxOperationResult Applied(RuntimeState state, string message) =>
        new(SandboxOperationStatus.Applied, Snapshot(state), Message: message);

    private static SandboxOperationResult Already(RuntimeState state, string message) =>
        new(SandboxOperationStatus.AlreadyInDesiredState, Snapshot(state), Message: message);

    private static SandboxOperationResult NotFound(WorldId worldId) =>
        new(SandboxOperationStatus.NotFound, ErrorCode: "sandbox.not_found", Message: GetText($"Sandbox '{worldId}' was not found."));

    private static SandboxOperationResult Rejected(string code, string message) =>
        new(SandboxOperationStatus.Rejected, ErrorCode: code, Message: message);

    private static SandboxOperationResult Conflict(string code, string message) =>
        new(SandboxOperationStatus.Conflict, ErrorCode: code, Message: message);

    private static SandboxOperationResult Failed(string code, string message, RuntimeState? state = null) =>
        new(SandboxOperationStatus.Failed, state is null ? null : Snapshot(state), code, message);

    private void Log(string transition, RuntimeState state) => logger.Log(
        OperationsLogLevel.Information,
        "sandboxes",
        ServerText($"Sandbox '{state.Descriptor.WorldId}' transition: {transition}; state={state.State}; revision={state.Descriptor.Revision}."));

    private void LogBackend(WorldId worldId, string? text, bool error)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            logger.Log(error ? OperationsLogLevel.Warning : OperationsLogLevel.Debug, $"sandbox:{worldId}", text);
        }
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(5_000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    private sealed class RuntimeState(SandboxDescriptor descriptor)
    {
        public SandboxDescriptor Descriptor { get; set; } = descriptor;
        public SandboxLifecycleState State { get; set; } = SandboxLifecycleState.Defined;
        public Process? Process { get; set; }
        public Guid InstanceId { get; set; }
        public string? StatusPath { get; set; }
        public bool DesiredRunning { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? LastHeartbeatAt { get; set; }
        public DateTimeOffset? ReadyAt { get; set; }
        public int OnlinePlayers { get; set; }
        public double TicksPerSecond { get; set; }
        public long WorkingSetBytes { get; set; }
        public double CpuPercent { get; set; }
        public DateTimeOffset? LastCpuSampleAt { get; set; }
        public TimeSpan LastCpuTime { get; set; }
        public int CpuBudgetBreaches { get; set; }
        public int RestartCount { get; set; }
        public string? Failure { get; set; }
    }
}
