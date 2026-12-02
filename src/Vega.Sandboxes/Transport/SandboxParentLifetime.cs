using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.IO.Pipes;
using Vega.Contracts.Runtime;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes.Transport;

/// <summary>One lifetime-only pipe per sandbox generation. Its primary-owned handle closes even on abrupt process exit.</summary>
public sealed class SandboxParentLifetime : IDisposable
{
    private readonly NamedPipeClientStream pipe;
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource<IServerControl> control = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task watcher;

    private SandboxParentLifetime(NamedPipeClientStream pipe)
    {
        this.pipe = pipe;
        watcher = WatchAsync(stopping.Token);
    }

    private static string Name(WorldId world, Guid generation, byte[] key) =>
        SandboxPipeProtocol.PipeName(world, generation, key, true) + "-parent";

    internal static NamedPipeServerStream CreateLease(WorldId world, Guid generation, byte[] key) =>
        new(Name(world, generation, key), PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>Connect before initializing the world; an orphaned launch fails closed.</summary>
    public static SandboxParentLifetime Connect(SandboxBackendLaunchOptions launch)
    {
        if (!launch.IsBackend) throw new ArgumentException("Backend launch required.", nameof(launch));
        var pipe = new NamedPipeClientStream(".", Name(launch.WorldId, launch.InstanceId, launch.AuthenticationKey),
            PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(5000);
            return new(pipe);
        }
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
