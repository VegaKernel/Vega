using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Modules;

internal sealed class PluginActivationWork(object sync, PluginExecutionGuard executionGuard, PluginTaskLimit sharedOperations) : IDisposable
{
    private readonly List<Task> tasks = [];
    private readonly CancellationTokenSource lifetime = new();
    private Task? retirementCancellation;
    internal CancellationToken Token => lifetime.Token;
    internal Task[] SnapshotLocked() => tasks.ToArray();
    internal Task[] TakeLocked()
    {
        var running = tasks.ToArray();
        tasks.Clear();
        return running;
    }

    public void Dispose() => lifetime.Dispose();

    // The caller already admitted this work under sync. Rechecking after allocating its
    // cancellation source could orphan that source during concurrent retirement.
    internal void TrackStartedTaskLocked(Task task)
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

    // CancelAsync marks its own token synchronously, but propagation to a linked token
    // is an asynchronous callback. Track the actual service tokens and cancel each
    // directly at retirement, before awaiting general activation cancellation.
    private readonly Dictionary<CancellationTokenSource, Task?> pendingActionTokens = [];

    internal Task BeginRetirementLocked()
    {
        if (retirementCancellation is not null) return retirementCancellation;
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

    private const int MaximumScopedOperations = 64;
    private readonly PluginTaskLimit scopedOperations = new(MaximumScopedOperations);

    private int worldOperations;
    private TaskCompletionSource? worldDrained;

    internal ValueTask<T> RunWorldOperation<TState, T>(TState state,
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
    internal ValueTask<T> RunScopedAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken token) =>
        RunTrackedOperationAsync(operation, token, offload: true, discardAfterRetirement: false);

    internal ValueTask<T> ReadServiceAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken token) =>
        RunTrackedOperationAsync(operation, token, offload: false, discardAfterRetirement: true);

    internal ValueTask<T> RunTrackedOperationAsync<T>(Func<CancellationToken, ValueTask<T>> operation,
        CancellationToken callerToken, bool offload, bool discardAfterRetirement)
    {
        CancellationTokenSource source;
        TaskCompletionSource settled;
        lock (sync)
        {
            if (!executionGuard.AcceptsCallbacks || lifetime.IsCancellationRequested || callerToken.IsCancellationRequested)
                return ValueTask.FromCanceled<T>(new CancellationToken(true));
            if (!scopedOperations.TryReserve(sharedOperations)) throw new PluginScopeBusyException();
            source = callerToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(callerToken) : new CancellationTokenSource();
            settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TrackActionLocked(source, settled.Task);
        }
        return RunTrackedCoreAsync(operation, source, settled, offload, discardAfterRetirement);
    }

    private void TrackActionLocked(CancellationTokenSource source, Task settlement)
    {
        pendingActionTokens.Add(source, null);
        TrackStartedTaskLocked(settlement);
    }

    private async ValueTask ReleaseActionAsync(CancellationTokenSource source)
    {
        Task? cancellation;
        lock (sync)
        {
            pendingActionTokens.Remove(source, out cancellation);
        }
        if (cancellation is null) return;
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception) { /* Retirement observes the cancellation failure. */ }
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
            await ReleaseActionAsync(source).ConfigureAwait(false);
            source.Dispose();
            scopedOperations.Release(sharedOperations);
            settled.TrySetResult();
        }
    }
}

internal sealed class PluginScopeBusyException() : InvalidOperationException(GetText("Plugin service/database work queue is full."));
