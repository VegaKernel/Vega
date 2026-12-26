using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Vega.Contracts.Modules;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Modules;

internal sealed class LoadedServerPlugin
{
    private ServerPluginLoadContext? context;
    private IHotReloadableVegaModule? module;
    private volatile HotModuleRegistrationScope? scope;
    private Task<(WeakReference ContextReference, Exception? Failure)>? releaseTask;
    private PluginExecutionGuard.FaultSnapshot retiredFaults;

    public LoadedServerPlugin(StagedPlugin staged, HotModuleRegistrationScope scope)
    {
        Path = staged.AssemblyPath;
        Name = staged.Name;
        Version = staged.Version;
        Dependencies = staged.Dependencies;
        context = staged.Context!;
        module = staged.Module!;
        this.scope = scope;
        ActivationId = scope.ActivationId;
        staged.Detach();
    }

    public string Path { get; }
    public string Name { get; }
    public string Version { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public Guid ActivationId { get; }
    public PluginExecutionGuard.FaultSnapshot Faults => scope?.Faults ?? retiredFaults;

    public Task StartAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        scope!.StartModule(module!).WaitAsync(timeout, cancellationToken);

    internal readonly record struct Retirement(bool Released, string? Error, Exception? CleanupFailure)
    {
        internal static Retirement Pending(string reason) => new(false, reason, null);
    }

    // Retries join the ongoing stop. A non-cooperative plugin cannot start a second
    // release or overlap its replacement while its callbacks are still running.
    public async Task<Retirement> RetireAsync(TimeSpan timeout)
    {
        long retirementStarted = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(timeout);
        if (releaseTask is null && scope is not null)
        {
            try { await scope.DrainForRetirementAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return Retirement.Pending(GetText("Plugin callbacks or lifetime tasks did not drain within the unload timeout."));
            }
        }

        // Even synchronously blocked plugin Stop/Dispose code must not monopolize
        // the mutation lane. Track the actual release and never execute it twice.
        if (releaseTask is null)
        {
            retiredFaults = Faults;
            TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(retirementStarted);
            // Use a separate token from the host's wait: plugin cancellation callbacks
            // may themselves block. Its source survives until the actual release ends.
            var releaseDeadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            releaseTask = Task.Run(async () =>
            {
                using (releaseDeadline)
                    return await ReleaseAsync(releaseDeadline.Token).ConfigureAwait(false);
            });
        }
        (WeakReference contextReference, Exception? cleanupFailure) release;
        try { release = await releaseTask.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return Retirement.Pending(GetText("Plugin stop or disposal did not complete within the unload timeout."));
        }
        var (contextReference, cleanupFailure) = release;
        bool collected = await WaitForCollectionAsync(contextReference, deadline.Token).ConfigureAwait(false);
        string? error = collected ? cleanupFailure?.Message :
            GetText("The collectible AssemblyLoadContext is still referenced after cleanup.");
        return new Retirement(true, error, cleanupFailure);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference ContextReference, Exception? Failure)> ReleaseAsync(
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        IHotReloadableVegaModule? module = this.module;
        HotModuleRegistrationScope? scope = this.scope;
        ServerPluginLoadContext? context = this.context;
        var contextReference = new WeakReference(context, trackResurrection: false);

        try
        {
            if (module is not null)
            {
                await module.StopAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = AppendDiagnostic(failure, ex);
        }

        try
        {
            if (scope is not null)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = AppendDiagnostic(failure, ex);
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
            failure = AppendDiagnostic(failure, ex);
        }

        this.context = null;
        this.module = null;
        this.scope = null;
        module = null;
        scope = null;
        context?.Unload();
        context = null;
        return (contextReference, failure);
    }

    // Retaining a plugin-defined exception (or its stack) in the release task would pin its ALC.
    private static Exception AppendDiagnostic(Exception? previous, Exception error)
    {
        var diagnostic = new InvalidOperationException(error.Message);
        ExceptionDispatchInfo.SetRemoteStackTrace(diagnostic, error.ToString());
        return previous is null ? diagnostic : new AggregateException(previous, diagnostic);
    }

    private static async Task<bool> WaitForCollectionAsync(WeakReference contextReference, CancellationToken deadline)
    {
        // The catalog is still serialized here. An unrelated finalizer must never hold it
        // indefinitely, and a pinned context must not force full collections every few ticks.
        // The loader allocator has a finalizer. Allow successive background cycles to
        // make progress before backing off, even with the minimum 500 ms timeout.
        int probes = 0, delayMilliseconds = 20;
        while (contextReference.IsAlive && !deadline.IsCancellationRequested)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
            if (!contextReference.IsAlive) return true;
            try { await Task.Delay(delayMilliseconds, deadline).ConfigureAwait(false); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { break; }
            if (++probes >= 3) delayMilliseconds = Math.Min(delayMilliseconds * 2, 1000);
        }
        return !contextReference.IsAlive;
    }
}
