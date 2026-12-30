using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes.Transport;

/// <summary>One signed launch frame followed by EOF monitoring for this sandbox generation.</summary>
public sealed class SandboxParentLifetime : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource<IServerControl> control = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task watcher;

    public SandboxBackendLaunchOptions Launch { get; }

    private SandboxParentLifetime(NamedPipeClientStream pipe, SandboxBackendLaunchOptions launch)
    {
        this.pipe = pipe;
        Launch = launch;
        watcher = WatchAsync(stopping.Token);
    }

    private static string Name(WorldId world, Guid generation, byte[] key) =>
        SandboxPipeProtocol.PipeName(world, generation, key, true) + "-parent";

    internal static NamedPipeServerStream CreateLease(WorldId world, Guid generation, byte[] key) =>
        new(Name(world, generation, key), PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private const uint Modules = 1;

    internal static async Task SendModulesAsync(NamedPipeServerStream pipe, SandboxDescriptor descriptor, Guid instance,
        byte[] key, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
        var plan = new SandboxModulePlan(descriptor.EnabledModules.ToArray(), descriptor.ServerPlugins?.ToArray());
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(plan, SandboxPipeJson.Default.SandboxModulePlan);
        await SandboxPipeProtocol.WriteSignedAsync(pipe, key, Encoding.UTF8.GetBytes(descriptor.WorldId.Value),
            MessageKind.Handshake, Modules, instance, payload, token).ConfigureAwait(false);
    }

    /// <summary>Authenticate the module selection before initializing any world or plugin.</summary>
    public static async Task<SandboxParentLifetime> ConnectAsync(SandboxBackendLaunchOptions launch)
    {
        if (!launch.IsBackend) throw new ArgumentException("Backend launch required.", nameof(launch));
        var pipe = new NamedPipeClientStream(".", Name(launch.WorldId, launch.InstanceId, launch.AuthenticationKey),
            PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var frame = await SandboxPipeProtocol.ReadSignedAsync(pipe, launch.AuthenticationKey,
                Encoding.UTF8.GetBytes(launch.WorldId.Value), timeout.Token).ConfigureAwait(false);
            if (frame.Header.Kind != MessageKind.Handshake || frame.Header.MessageType != Modules ||
                frame.Header.CorrelationId != launch.InstanceId)
                throw new InvalidDataException("Incorrect sandbox launch generation.");
            var plan = JsonSerializer.Deserialize(frame.Payload, SandboxPipeJson.Default.SandboxModulePlan)
                ?? throw new InvalidDataException("Missing sandbox module plan.");
            return new(pipe, launch with
            {
                EnabledModules = SandboxModulePlan.Names(plan.BuiltIns),
                ServerPlugins = plan.ServerPlugins is null ? null : SandboxModulePlan.Names(plan.ServerPlugins)
            });
        }
        catch (OperationCanceledException ex) { pipe.Dispose(); throw new TimeoutException("Sandbox launch frame timed out.", ex); }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { pipe.Dispose(); throw new InvalidDataException("Invalid sandbox module plan.", ex); }
        catch { pipe.Dispose(); throw; }
    }

    /// <summary>Use the existing world-saving shutdown path as soon as runtime composition makes it available.</summary>
    public void Bind(IServerControl serverControl) => control.TrySetResult(serverControl);

    private async Task WatchAsync(CancellationToken token)
    {
        try { await pipe.ReadAsync(new byte[1], token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        if (token.IsCancellationRequested) return;

        // No application heartbeat or PID polling: pipe EOF means the owning
        // primary generation is gone. Allow normal world save and scope unwind.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var server = await control.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            while (!deadline.IsCancellationRequested)
            {
                try
                {
                    await server.ShutdownAsync(ServerText("Primary server disconnected; stopping sandbox."), deadline.Token)
                        .AsTask().WaitAsync(deadline.Token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when ((ex is InvalidOperationException or IOException) && !deadline.IsCancellationRequested)
                { await Task.Delay(250, deadline.Token).ConfigureAwait(false); }
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception)
        {
            // Even a failing shutdown path must retain the bounded exit deadline.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
        if (!token.IsCancellationRequested)
        {
            // A hung startup, native loop or plugin must not leave an orphan forever.
            using var process = Process.GetCurrentProcess();
            process.Kill();
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        pipe.Dispose();
        try { watcher.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        stopping.Dispose();
    }
}
