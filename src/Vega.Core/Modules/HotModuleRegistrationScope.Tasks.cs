using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;
using Vega.Contracts.Runtime;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginTasks(HotModuleRegistrationScope owner, IGameThreadDispatcher? gameThread, PluginTaskBudget budget,
        IRuntimeLifecycle? lifecycle) : IPluginTasks
    {
        private readonly CancellationToken stopping = owner.stopping;
        private readonly PluginTaskLimit io = new(8);
        private readonly PluginTaskLimit cpu = new(4);
        private readonly PluginTaskLimit timers = new(16);
        private readonly PluginTaskLimit posts = new(32);

        public void WhenReady(string name, Func<CancellationToken, ValueTask> operation)
        {
            Validate(name, operation);
            if (lifecycle is null) throw new NotSupportedException(GetText("Runtime readiness is unavailable in this host."));
            if (Start(name, timers, budget.Timers, async () =>
            {
                try
                {
                    if (!await WaitReadyAsync().ConfigureAwait(false)) return false;
                    return await RunInitialAsync(name, operation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                return false;
            }) is null) throw new InvalidOperationException(GetText("Plugin task capacity is unavailable."));
        }

        private async ValueTask<bool> RunInitialAsync(string name, Func<CancellationToken, ValueTask> operation)
        {
            while (owner.executionGuard.AcceptsCallbacks && !stopping.IsCancellationRequested)
            {
                if (await TryBackgroundAsync(name, operation).ConfigureAwait(false)) return true;
                await Task.Delay(50, stopping).ConfigureAwait(false);
            }
            return false;
        }

        private async Task<bool> WaitReadyAsync()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnTransition(RuntimeLifecycleTransition transition)
            {
                if (transition.Stage >= RuntimeLifecycleStage.NetworkReady) ready.TrySetResult();
            }
            lifecycle!.Transitioned += OnTransition;
            try
            {
                if (lifecycle.CurrentStage >= RuntimeLifecycleStage.NetworkReady) ready.TrySetResult();
                await ready.Task.WaitAsync(stopping).ConfigureAwait(false);
                return lifecycle.CurrentStage < RuntimeLifecycleStage.Stopping && !stopping.IsCancellationRequested;
            }
            finally { lifecycle.Transitioned -= OnTransition; }
        }

        public void EveryAsync(string name, TimeSpan interval, Func<CancellationToken, ValueTask> operation, bool runImmediately = false)
        {
            Validate(name, operation);
            if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
            if (Start(name, timers, budget.Timers, async () =>
            {
                try
                {
                    if (lifecycle is not null && !await WaitReadyAsync().ConfigureAwait(false)) return false;
                    if (runImmediately && !await RunInitialAsync(name, operation).ConfigureAwait(false)) return false;
                    using var timer = new PeriodicTimer(interval);
                    while (await timer.WaitForNextTickAsync(stopping).ConfigureAwait(false) && owner.executionGuard.AcceptsCallbacks)
                        await TryBackgroundAsync(name, operation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                return true;
            }) is null) throw new InvalidOperationException(GetText("Plugin task capacity is unavailable."));
        }

        private async ValueTask<bool> TryBackgroundAsync(string name, Func<CancellationToken, ValueTask> operation)
        {
            if (stopping.IsCancellationRequested || !owner.executionGuard.AcceptsCallbacks) return true;
            if (!io.TryReserve(budget.Io)) return false;
            try
            {
                stopping.ThrowIfCancellationRequested();
                await operation(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) { owner.executionGuard.Record($"io:{name}", ex); }
            finally { io.Release(budget.Io); }
            return true;
        }

        public bool Post(string name, Action action)
        {
            Validate(name, action);
            SynchronousCallback.Validate(action);
            return TryPost(name, () => owner.executionGuard.TryInvoke($"task:{name}", action));
        }

        private bool TryPost(string name, Action callback, Action? onRetirement = null)
        {
            if (gameThread is null || !owner.executionGuard.AcceptsCallbacks || !posts.TryReserve(budget.Posts)) return false;
            var queued = new PostedAction(callback, posts, budget.Posts, onRetirement);
            try
            {
                queued.CancelOnRetirement(stopping);
                if (gameThread.TryPost(name, queued.Invoke)) return true;
            }
            catch { queued.Cancel(); throw; }
            queued.Cancel();
            return false;
        }

        // A queued dispatcher delegate can outlive unload. Cancellation releases the quota and
        // detaches the callback so the queue cannot retain the plugin assembly or its result.
        private sealed class PostedAction(Action action, PluginTaskLimit local, PluginTaskLimit shared, Action? onRetirement)
        {
            private Action? retired = onRetirement;
            private Action? pending = action;
            private CancellationTokenRegistration retirement;
            internal void CancelOnRetirement(CancellationToken lifetime) =>
                retirement = lifetime.UnsafeRegister(static value => ((PostedAction)value!).Finish(false, retiring: true), this);
            internal void Cancel() => Finish(false);
            internal void Invoke() => Finish(true);
            private void Finish(bool execute, bool retiring = false)
            {
                var callback = Interlocked.Exchange(ref pending, null);
                if (callback is null) return;
                retirement.Unregister();
                var cancel = Interlocked.Exchange(ref retired, null);
                try
                {
                    if (execute) callback();
                    else if (retiring) cancel?.Invoke();
                }
                finally { local.Release(shared); }
            }
        }

        public void Every(string name, TimeSpan interval, Action action)
        {
            Validate(name, action);
            SynchronousCallback.Validate(action);
            if (interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(interval), GetText("The interval must be positive."));
            }

            if (Start(name, timers, budget.Timers, () => RepeatAsync(name, interval, action)) is null)
                throw new InvalidOperationException(GetText("Plugin task capacity is unavailable."));
        }

        public bool TryRunIo(string name, Func<CancellationToken, ValueTask> operation) =>
            StartIo(name, operation) is not null;

        public Task<PluginTaskOutcome> RunIoAsync(string name, Func<CancellationToken, ValueTask> operation) =>
            StartIo(name, operation) ?? Task.FromResult(PluginTaskOutcome.NotAdmitted);

        private Task<PluginTaskOutcome>? StartIo(string name, Func<CancellationToken, ValueTask> operation)
        {
            Validate(name, operation);
            return Start(name, io, budget.Io, async () =>
            {
                try
                {
                    stopping.ThrowIfCancellationRequested();
                    if (!owner.executionGuard.AcceptsCallbacks) return PluginTaskOutcome.Retired;
                    await operation(stopping).ConfigureAwait(false);
                    return PluginTaskOutcome.Completed;
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return PluginTaskOutcome.Retired; }
                catch (Exception ex) { owner.executionGuard.Record($"io:{name}", ex); return PluginTaskOutcome.Failed; }
            });
        }

        public bool TryRunIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply) =>
            StartIo(name, operation, apply) is not null;

        public Task<PluginTaskOutcome> RunIoAsync<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply) =>
            StartIo(name, operation, apply) ?? Task.FromResult(PluginTaskOutcome.NotAdmitted);

        private Task<PluginTaskOutcome>? StartIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(operation);
            SynchronousCallback.Validate(apply);
            return Start(name, io, budget.Io, () => RunIoCoreAsync(name, operation, apply));
        }

        public bool TryRunCpu<T>(string name, Func<CancellationToken, T> compute, Action<T> apply) =>
            StartCpu(name, compute, apply) is not null;

        public Task<PluginTaskOutcome> RunCpuAsync<T>(string name, Func<CancellationToken, T> compute, Action<T> apply) =>
            StartCpu(name, compute, apply) ?? Task.FromResult(PluginTaskOutcome.NotAdmitted);

        private Task<PluginTaskOutcome>? StartCpu<T>(string name, Func<CancellationToken, T> compute, Action<T> apply)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(compute);
            SynchronousCallback.Validate(apply);
            return gameThread is null ? null : Start(name, cpu, budget.Cpu, () => RunCpuCoreAsync(name, compute, apply));
        }

        private Task<T>? Start<T>(string name, PluginTaskLimit local, PluginTaskLimit shared, Func<Task<T>> work)
        {
            if (!owner.executionGuard.AcceptsCallbacks || !local.TryReserve(shared)) return null;
            Task<T>? started = null;
            try
            {
                owner.executionGuard.TryInvoke($"schedule:{name}", () =>
                    owner.TrackTask(() => started = Task.Run(async () =>
                    {
                        try { return await work().ConfigureAwait(false); }
                        finally { local.Release(shared); }
                    })));
                return started;
            }
            finally { if (started is null) local.Release(shared); }
        }

        private async Task<PluginTaskOutcome> RunCpuCoreAsync<T>(string name, Func<CancellationToken, T> compute, Action<T> apply)
        {
            CancellationToken token = owner.stopping;
            try
            {
                await budget.CpuLanes.WaitAsync(token).ConfigureAwait(false);
                T result;
                try { token.ThrowIfCancellationRequested(); result = compute(token); }
                finally { budget.CpuLanes.Release(); }
                token.ThrowIfCancellationRequested();
                var outcome = await ApplyAsync(name, result, apply).ConfigureAwait(false);
                if (outcome == PluginTaskOutcome.DeliveryUnavailable)
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource, ServerText($"CPU plugin result '{name}' could not be posted to the game thread."));
                return outcome;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return PluginTaskOutcome.Retired; }
            catch (Exception ex) { owner.executionGuard.Record($"cpu:{name}", ex); return PluginTaskOutcome.Failed; }
        }

        private async Task<bool> RepeatAsync(string name, TimeSpan interval, Action action)
        {
            try
            {
                using var timer = new PeriodicTimer(interval);
                int pending = 0;
                void Tick()
                {
                    try { action(); }
                    finally { Volatile.Write(ref pending, 0); }
                }
                Action guarded = () => owner.executionGuard.TryInvoke($"task:{name}", Tick);
                while (await timer.WaitForNextTickAsync(owner.stopping).ConfigureAwait(false))
                {
                    if (Interlocked.Exchange(ref pending, 1) == 0 && !TryPost(name, guarded))
                        Volatile.Write(ref pending, 0);
                }
            }
            catch (OperationCanceledException) when (owner.stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                owner.logger.Log(OperationsLogLevel.Error, owner.logSource,
                    ServerText($"Scheduled plugin action '{name}' failed."), ex);
            }
            return true;
        }

        private async Task<PluginTaskOutcome> RunIoCoreAsync<T>(
            string name,
            Func<CancellationToken, ValueTask<T>> operation,
            Action<T> apply)
        {
            try
            {
                owner.stopping.ThrowIfCancellationRequested();
                T result = await operation(owner.stopping).ConfigureAwait(false);
                var outcome = await ApplyAsync(name, result, apply).ConfigureAwait(false);
                if (outcome == PluginTaskOutcome.DeliveryUnavailable)
                {
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource,
                        ServerText($"Async plugin result '{name}' could not be posted to the game thread."));
                }
                return outcome;
            }
            catch (OperationCanceledException) when (owner.stopping.IsCancellationRequested)
            {
                return PluginTaskOutcome.Retired;
            }
            catch (Exception ex)
            {
                owner.executionGuard.Record($"io:{name}", ex);
                return PluginTaskOutcome.Failed;
            }
        }

        // Keep the worker's admission slot until its result actually runs (or retirement cancels it).
        private async ValueTask<PluginTaskOutcome> ApplyAsync<T>(string name, T result, Action<T> apply)
        {
            if (gameThread is null) return PluginTaskOutcome.DeliveryUnavailable;
            var completion = new TaskCompletionSource<PluginTaskOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Invoke()
            {
                var outcome = PluginTaskOutcome.Retired;
                try
                {
                    owner.executionGuard.TryInvoke($"task:{name}", () =>
                    {
                        outcome = PluginTaskOutcome.Failed;
                        apply(result);
                        outcome = PluginTaskOutcome.Applied;
                    });
                }
                finally { completion.TrySetResult(outcome); }
            }

            Action callback = Invoke;
            Action retire = () => completion.TrySetResult(PluginTaskOutcome.Retired);
            for (int attempt = 0; ; attempt++)
            {
                if (!owner.executionGuard.AcceptsCallbacks) return PluginTaskOutcome.Retired;
                if (TryPost(name, callback, retire)) return await completion.Task.ConfigureAwait(false);
                if (attempt == 3) return PluginTaskOutcome.DeliveryUnavailable;
                // Retry only admission of the completed result. The operation may have external side effects.
                await Task.Delay(16 << attempt, stopping).ConfigureAwait(false);
            }
        }

        private static void Validate(string name, Delegate action)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(action);
        }
    }
}
