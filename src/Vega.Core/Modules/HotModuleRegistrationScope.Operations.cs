using static Vega.Contracts.Localization.VegaText;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    // CancelAsync marks its own token synchronously, but propagation to a linked token
    // is an asynchronous callback. Track the actual service tokens and cancel each
    // directly at retirement, before awaiting general activation cancellation.
    private readonly Dictionary<CancellationTokenSource, Task?> pendingActionTokens = [];

    private Task BeginRetirementCancellationLocked()
    {
        if (retirementCancellation is not null) return retirementCancellation;
        Volatile.Write(ref worldServices, Vega.PluginSdk.VegaPluginRuntimeServices.Empty);
        var cancellations = new List<Task>(pendingActionTokens.Count + 1);
        foreach (CancellationTokenSource source in pendingActionTokens.Keys.ToArray())
        {
            Task cancellation = source.CancelAsync();
            pendingActionTokens[source] = cancellation;
            cancellations.Add(cancellation);
        }
        cancellations.Add(lifetime.CancelAsync());
        if (Volatile.Read(ref worldOperations) > 0)
        {
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref worldDrained, waiter);
            // The last operation may have finished before the waiter was published.
            if (Volatile.Read(ref worldOperations) > 0) cancellations.Add(waiter.Task);
        }
        return retirementCancellation = Task.WhenAll(cancellations);
    }

    private int scopedOperations;
    private const int MaximumScopedOperations = 64;
    private sealed class PluginScopeBusyException() : InvalidOperationException(GetText("Plugin service/database work queue is full."));

    private int worldOperations;
    private TaskCompletionSource? worldDrained;

    ValueTask<T> IPluginWorldContext.RunWorldOperation<TState, T>(TState state,
        Func<TState, CancellationToken, ValueTask<T>> operation, CancellationToken caller)
    {
        // Independent caller cancellation requires a linked lease. The usual game-thread read
        // uses the bounded activation counter and shares the activation token without allocation.
        if (caller.CanBeCanceled) return WithCallerCancellation(state, operation, caller);
        if (Interlocked.Increment(ref worldOperations) > MaximumScopedOperations)
        {
            EndWorldOperation();
            throw new PluginScopeBusyException();
        }
        if (!executionGuard.AcceptsCallbacks)
        {
            EndWorldOperation();
            return ValueTask.FromCanceled<T>(new(true));
        }
        try
        {
            var pending = operation(state, lifetime.Token);
            if (!pending.IsCompleted) return AwaitWorldOperation(pending);
            EndWorldOperation();
            return pending;
        }
        catch
        {
            EndWorldOperation();
            throw;
        }
    }

    private ValueTask<T> WithCallerCancellation<TState, T>(TState state, Func<TState, CancellationToken, ValueTask<T>> operation, CancellationToken token) =>
        RunTrackedOperationAsync(bound => operation(state, bound), token, offload: false, discardAfterRetirement: false);

    private async ValueTask<T> AwaitWorldOperation<T>(ValueTask<T> pending)
    {
        try { return await pending.ConfigureAwait(false); }
        finally { EndWorldOperation(); }
    }

    private void EndWorldOperation()
    {
        if (Interlocked.Decrement(ref worldOperations) == 0) Volatile.Read(ref worldDrained)?.TrySetResult();
    }

    // Service/data/REST/cluster work starts on a worker. Snapshot reads may initiate native
    // dispatch synchronously but discard results after retirement. Both use one bounded drain.
    private ValueTask<T> RunScopedAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken token) =>
        RunTrackedOperationAsync(operation, token, offload: true, discardAfterRetirement: false);

    private ValueTask<T> ReadServiceAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken token) =>
        RunTrackedOperationAsync(operation, token, offload: false, discardAfterRetirement: true);

    private ValueTask<T> RunTrackedOperationAsync<T>(Func<CancellationToken, ValueTask<T>> operation,
        CancellationToken callerToken, bool offload, bool discardAfterRetirement)
    {
        CancellationTokenSource source;
        TaskCompletionSource settled;
        lock (sync)
        {
            if (disposed || !executionGuard.AcceptsCallbacks || lifetime.IsCancellationRequested || callerToken.IsCancellationRequested)
                return ValueTask.FromCanceled<T>(new CancellationToken(true));
            if (scopedOperations >= MaximumScopedOperations) throw new PluginScopeBusyException();
            scopedOperations++;
            source = callerToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(callerToken) : new CancellationTokenSource();
            pendingActionTokens.Add(source, null);
            settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Track settlement rather than the caller-visible result; handled operation failures do not fail unload.
            TrackStartedTaskLocked(settled.Task);
        }
        return RunTrackedCoreAsync(operation, source, settled, offload, discardAfterRetirement);
    }

    private async ValueTask<T> RunTrackedCoreAsync<T>(Func<CancellationToken, ValueTask<T>> operation,
        CancellationTokenSource source, TaskCompletionSource settled, bool offload, bool discardAfterRetirement)
    {
        try
        {
            source.Token.ThrowIfCancellationRequested();
            if (!executionGuard.AcceptsCallbacks) throw new OperationCanceledException(new CancellationToken(true));
            T result = offload
                ? await Task.Run(async () => await operation(source.Token).ConfigureAwait(false), source.Token).ConfigureAwait(false)
                : await operation(source.Token).ConfigureAwait(false);
            if (discardAfterRetirement)
            {
                source.Token.ThrowIfCancellationRequested();
                if (!executionGuard.AcceptsCallbacks) throw new OperationCanceledException(new CancellationToken(true));
            }
            return result;
        }
        finally
        {
            Task? cancellation;
            lock (sync)
            {
                pendingActionTokens.Remove(source, out cancellation);
                scopedOperations--;
            }
            if (cancellation is not null)
            {
                try { await cancellation.ConfigureAwait(false); }
                catch (Exception) { /* Retirement observes cancellation failure. */ }
            }
            source.Dispose();
            settled.TrySetResult();
        }
    }
}
