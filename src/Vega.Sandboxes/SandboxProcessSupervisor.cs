using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Text;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Cluster;
using Vega.Sandboxes.Transport;

namespace Vega.Sandboxes;

internal sealed class SandboxProcessSupervisor(
    string dataRoot,
    string executablePath,
    SandboxOptions options,
    IOperationsLogger logger)
{
    private readonly string instancesRoot = Path.Combine(dataRoot, "instances");
    private readonly byte[] authenticationKey = SandboxKeyFile.LoadOrCreate(Path.Combine(dataRoot, "control.key"));

    public async ValueTask<SandboxOperationResult> StartAsync(
        SandboxRuntimeState state, string worldPath, int primaryPort, CancellationToken cancellationToken)
    {
        WorldId worldId = state.Descriptor.WorldId;
        bool generating = state.Descriptor.Generation is not null && !File.Exists(worldPath);
        Guid instanceId = Guid.NewGuid();
        string statusPath = StatusPath(worldId);
        if (File.Exists(statusPath)) File.Delete(statusPath);
        var parentLease = SandboxParentLifetime.CreateLease(worldId, instanceId, authenticationKey);
        state.ParentLease = parentLease;
        state.ResetStartupError();
        Process process;
        try { process = Launch(state, worldPath, instanceId, statusPath, primaryPort); }
        catch { state.ReleaseProcess(); throw; }
        state.Process = process;
        state.InstanceId = instanceId;
        state.StartedAt = DateTimeOffset.UtcNow;
        state.ReadyAt = null;
        state.StatusPath = statusPath;
        state.Log(logger, "starting");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(generating ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(options.StartTimeoutSeconds));
        Task parentConnected = parentLease.WaitForConnectionAsync(timeout.Token);
        try
        {
            while (true)
            {
                if (process.HasExited)
                {
                    throw new InvalidOperationException(WithStartupError(state, GetText($"Backend exited with code {process.ExitCode} before readiness.")));
                }

                if (parentConnected.IsCompleted)
                {
                    await parentConnected.ConfigureAwait(false);
                    if (await ProbeAsync(state, timeout.Token).ConfigureAwait(false) is { } heartbeat)
                        ApplyHeartbeat(state, heartbeat);
                }
                if (state.State == SandboxLifecycleState.Ready)
                {
                    state.Log(logger, "ready");
                    return state.Applied(GetText($"Sandbox '{worldId}' is ready on port {state.Descriptor.ListenerPort}."));
                }

                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            state.State = SandboxLifecycleState.Failed;
            state.Failure = WithStartupError(state, GetText("Readiness handshake timed out."));
            state.DesiredRunning = false;
            TryTerminate(process);
            if (process.HasExited) state.ReleaseProcess();
            else parentLease.Dispose();
            return new SandboxOperationResult(
                SandboxOperationStatus.TimedOut,
                state.Snapshot(),
                "sandbox.start_timeout",
                state.Failure);
        }
        catch
        {
            TryTerminate(process);
            if (process.HasExited) state.ReleaseProcess();
            else parentLease.Dispose();
            throw;
        }
        finally
        {
            // Failed launches can exit before connecting. Retire the pending
            // accept without leaving an unobserved pipe operation behind.
            if (!parentConnected.IsCompleted) timeout.Cancel();
            if (!parentConnected.IsCompletedSuccessfully)
            {
                try { await parentConnected.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            }
        }
    }

    public async ValueTask<SandboxOperationResult> StopAsync(
        SandboxRuntimeState state,
        CancellationToken cancellationToken)
    {
        WorldId worldId = state.Descriptor.WorldId;
        state.DesiredRunning = false;
        Process? process = state.Process;
        if (process is null || process.HasExited)
        {
            state.State = SandboxLifecycleState.Stopped;
            state.ReleaseProcess();
            return state.Already(GetText($"Sandbox '{worldId}' is already stopped."));
        }

        state.State = SandboxLifecycleState.Stopping;
        state.Log(logger, "stopping");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.GracefulStopTimeoutSeconds));
            bool acknowledged = false;
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                request.CancelAfter(TimeSpan.FromSeconds(Math.Min(3, options.GracefulStopTimeoutSeconds)));
                var response = await SandboxPipeProtocol.ExchangeAsync(WorldId.Primary, Guid.Empty, worldId, state.InstanceId,
                    authenticationKey, SandboxPipeOperation.Stop, null, request.Token).ConfigureAwait(false);
                acknowledged = response.Status == ClusterDeliveryStatus.Delivered;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or OperationCanceledException or UnauthorizedAccessException)
            { cancellationToken.ThrowIfCancellationRequested(); }
            if (!acknowledged && !process.HasExited)
            {
                // Graceful fallback for an owned backend whose control endpoint is still starting or unavailable.
                if (!process.StartInfo.RedirectStandardInput)
                    throw new IOException(GetText("The reconciled backend has no control stream."));
                await process.StandardInput.WriteLineAsync("off Sandbox control-plane stop").ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText($"Forcing sandbox '{worldId}' to stop."), ex);
            TryTerminate(process);
            if (!process.HasExited)
            {
                state.State = SandboxLifecycleState.Failed;
                state.Failure = ex.Message;
                return new SandboxOperationResult(SandboxOperationStatus.Failed, state.Snapshot(), "sandbox.stop_failed", ex.Message);
            }
        }

        state.ReleaseProcess();
        state.State = SandboxLifecycleState.Stopped;
        state.LastHeartbeatAt = DateTimeOffset.UtcNow;
        state.Log(logger, "stopped");
        return state.Applied(GetText($"Sandbox '{worldId}' stopped."));
    }

    private Process Launch(
        SandboxRuntimeState state,
        string worldPath,
        Guid instanceId,
        string statusPath,
        int primaryPort)
    {
        SandboxDescriptor descriptor = state.Descriptor;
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
        start.ArgumentList.Add($"--vega-backend-ssc-store={Path.Combine(dataRoot, "ssc.json")}");
        start.ArgumentList.Add($"--vega-backend-primary-port={primaryPort}");
        if (descriptor.Generation is { } generation && !File.Exists(worldPath))
        {
            start.ArgumentList.Add($"--vega-backend-generation={System.Text.Json.JsonSerializer.Serialize(generation)}");
            start.ArgumentList.Add($"--vega-backend-world-name={descriptor.DisplayName}");
        }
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
        // Drain both redirected pipes, but let each backend own its own log store and journal.
        // Only retain one bounded pre-readiness stderr diagnostic for failed launches.
        process.ErrorDataReceived += (_, args) => state.RecordStartupError(args.Data);
        try
        {
            if (!process.Start()) throw new InvalidOperationException(GetText("Sandbox backend process did not start."));
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            TryTerminate(process);
            process.Dispose();
            throw;
        }
    }

    // Called while the control service holds its operation gate.
    public SandboxProcessAction Observe(SandboxRuntimeState state, DateTimeOffset now, SandboxBackendHeartbeat? heartbeat)
    {
        if (state.Process is not { } process) return SandboxProcessAction.None;
        if (process.HasExited)
        {
            state.ReleaseProcess();
            state.State = state.DesiredRunning ? SandboxLifecycleState.Failed : SandboxLifecycleState.Stopped;
            state.Failure = state.DesiredRunning ? GetText("Sandbox process exited.") : null;
            state.DesiredRunning = false;
            return SandboxProcessAction.None;
        }

        if (!state.DesiredRunning)
        {
            // A previous primary may have left a live backend behind. Only stop a
            // reconciled process after a fresh authenticated heartbeat proves its identity.
            if (heartbeat is not null) return SandboxProcessAction.Stop;
            return SandboxProcessAction.None;
        }
        if (heartbeat is not null) ApplyHeartbeat(state, heartbeat);
        SampleCpu(state, process, now);
        if (state.LastHeartbeatAt is DateTimeOffset lastHeartbeat &&
            now - lastHeartbeat > TimeSpan.FromSeconds(options.HeartbeatTimeoutSeconds))
        {
            state.State = SandboxLifecycleState.Degraded;
            state.Failure = GetText("Backend heartbeat is stale.");
        }

        state.CpuBudgetBreaches = state.CpuPercent > options.MaximumCpuPercent ? state.CpuBudgetBreaches + 1 : 0;
        if (state.CpuBudgetBreaches >= 3)
            state.Failure = GetText("Backend exceeded its sustained CPU budget.");
        else if (state.WorkingSetBytes > checked((long)options.MaximumWorkingSetMegabytes * 1024 * 1024))
            state.Failure = GetText("Backend exceeded its working-set budget.");
        else if (state.OnlinePlayers != 0 || state.Descriptor.IdleTimeToLive is not TimeSpan ttl ||
                 state.ReadyAt is not DateTimeOffset readyAt || now - readyAt < ttl)
            return SandboxProcessAction.None;

        state.DesiredRunning = false;
        return SandboxProcessAction.Stop;
    }

    public void Reconcile(SandboxRuntimeState state)
    {
        state.State = SandboxLifecycleState.Stopped;
        string statusPath = StatusPath(state.Descriptor.WorldId);
        if (!File.Exists(statusPath) ||
            !SandboxHeartbeatCodec.TryRead(statusPath, authenticationKey, out SandboxBackendHeartbeat? heartbeat) ||
            heartbeat is null || heartbeat.WorldId != state.Descriptor.WorldId ||
            !string.Equals(heartbeat.RuntimeVersion, RuntimeVersion, StringComparison.Ordinal) ||
            DateTimeOffset.UtcNow - heartbeat.Timestamp > TimeSpan.FromSeconds(options.HeartbeatTimeoutSeconds))
        {
            return;
        }

        try
        {
            Process process = Process.GetProcessById(heartbeat.ProcessId);
            if (process.HasExited)
            {
                process.Dispose();
                return;
            }
            state.Process = process;
            state.InstanceId = heartbeat.InstanceId;
            state.StatusPath = statusPath;
            state.DesiredRunning = false;
            ApplyHeartbeat(state, heartbeat);
            state.State = SandboxLifecycleState.Stopping;
            logger.Log(OperationsLogLevel.Information, "sandboxes", ServerText($"Reconciled running sandbox '{state.Descriptor.WorldId}' (PID {heartbeat.ProcessId})."));
        }
        catch (ArgumentException)
        {
        }
    }

    public async Task<SandboxBackendHeartbeat?> ProbeAsync(SandboxRuntimeState state, CancellationToken cancellationToken)
    {
        if (state.Process is not { HasExited: false } process) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var result = await SandboxPipeProtocol.ExchangeAsync(WorldId.Primary, Guid.Empty, state.Descriptor.WorldId, state.InstanceId,
                authenticationKey, SandboxPipeOperation.Status, null, deadline.Token).ConfigureAwait(false);
            if (result.Status != ClusterDeliveryStatus.Delivered || result.Heartbeat is not { } heartbeat ||
                heartbeat.WorldId != state.Descriptor.WorldId || heartbeat.InstanceId != state.InstanceId ||
                heartbeat.ProcessId != process.Id || !string.Equals(heartbeat.RuntimeVersion, RuntimeVersion, StringComparison.Ordinal))
                return null;
            return heartbeat;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        { return null; }
    }

    private static void ApplyHeartbeat(SandboxRuntimeState state, SandboxBackendHeartbeat heartbeat)
    {
        state.State = heartbeat.State;
        state.LastHeartbeatAt = heartbeat.Timestamp;
        state.StartedAt = heartbeat.StartedAt;
        state.OnlinePlayers = heartbeat.OnlinePlayers;
        state.Players = heartbeat.Players;
        state.TicksPerSecond = heartbeat.TicksPerSecond;
        state.WorkingSetBytes = heartbeat.WorkingSetBytes;
        state.ReadyAt ??= heartbeat.State == SandboxLifecycleState.Ready ? heartbeat.Timestamp : null;
        if (heartbeat.State == SandboxLifecycleState.Ready) state.Failure = null;
    }

    private static void SampleCpu(SandboxRuntimeState state, Process process, DateTimeOffset now)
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

    private string StatusPath(WorldId worldId) => Path.Combine(instancesRoot, worldId.Value, "backend-status.json");

    private static string RuntimeVersion =>
        typeof(SandboxProcessSupervisor).Assembly.GetName().Version?.ToString() ?? GetText("unknown");

    private static string WithStartupError(SandboxRuntimeState state, string message) =>
        state.StartupError is { } diagnostic ? $"{message} {diagnostic}" : message;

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
}

internal enum SandboxProcessAction { None, Stop }
