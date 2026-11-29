using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginTasks(HotModuleRegistrationScope owner, IGameThreadDispatcher? gameThread, PluginTaskBudget budget) : IPluginTasks
    {
        private readonly CancellationToken stopping = owner.lifetime.Token;
        private readonly PluginTaskLimit io = new(8);
        private readonly PluginTaskLimit cpu = new(4);
        private readonly PluginTaskLimit timers = new(16);
        private readonly PluginTaskLimit posts = new(32);

        public bool Post(string name, Action action)
        {
            Validate(name, action);
            return TryPost(name, () => owner.executionGuard.TryInvoke($"task:{name}", action));
        }

        private bool TryPost(string name, Action callback)
        {
            if (gameThread is null || !owner.executionGuard.AcceptsCallbacks || !posts.TryReserve(budget.Posts)) return false;
            var queued = new PostedAction(callback, posts, budget.Posts);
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
        private sealed class PostedAction(Action action, PluginTaskLimit local, PluginTaskLimit shared)
        {
            private Action? pending = action;
            private CancellationTokenRegistration retirement;
            internal void CancelOnRetirement(CancellationToken lifetime) =>
                retirement = lifetime.UnsafeRegister(static value => ((PostedAction)value!).Cancel(), this);
            internal void Cancel() => Finish(false);
            internal void Invoke() => Finish(true);
            private void Finish(bool execute)
            {
                var callback = Interlocked.Exchange(ref pending, null);
                if (callback is null) return;
                retirement.Unregister();
                try { if (execute) callback(); }
                finally { local.Release(shared); }
            }
        }

        public void Every(string name, TimeSpan interval, Action action)
        {
            Validate(name, action);
            if (interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(interval), GetText("The interval must be positive."));
            }

            if (!TryStart(name, timers, budget.Timers, () => RepeatAsync(name, interval, action)))
                throw new InvalidOperationException(GetText("Plugin task capacity is unavailable."));
        }

        public void RunIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply)
        {
            if (!TryRunIo(name, operation, apply))
                throw new InvalidOperationException(GetText("Plugin task capacity is unavailable."));
        }

        public bool TryRunIo<T>(string name, Func<CancellationToken, ValueTask<T>> operation, Action<T> apply)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentNullException.ThrowIfNull(apply);
            return TryStart(name, io, budget.Io, () => RunIoCoreAsync(name, operation, apply));
        }

        public bool TryRunCpu<T>(string name, Func<CancellationToken, T> compute, Action<T> apply)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(compute);
            ArgumentNullException.ThrowIfNull(apply);
            return gameThread is not null && TryStart(name, cpu, budget.Cpu, () => RunCpuCoreAsync(name, compute, apply));
        }

        private bool TryStart(string name, PluginTaskLimit local, PluginTaskLimit shared, Func<Task> work)
        {
            if (!owner.executionGuard.AcceptsCallbacks || !local.TryReserve(shared)) return false;
            bool started = false;
            try
            {
                owner.executionGuard.TryInvoke($"schedule:{name}", () =>
                {
                    owner.TrackTask(() => Task.Run(async () =>
                    {
                        try { await work().ConfigureAwait(false); }
                        finally { local.Release(shared); }
                    }));
                    started = true;
                });
                return started;
            }
            finally { if (!started) local.Release(shared); }
        }

        private async Task RunCpuCoreAsync<T>(string name, Func<CancellationToken, T> compute, Action<T> apply)
        {
            CancellationToken token = owner.lifetime.Token;
            try
            {
                await budget.CpuLanes.WaitAsync(token).ConfigureAwait(false);
                T result;
                try { token.ThrowIfCancellationRequested(); result = compute(token); }
                finally { budget.CpuLanes.Release(); }
                token.ThrowIfCancellationRequested();
                if (!await ApplyAsync(name, result, apply).ConfigureAwait(false))
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource, ServerText($"CPU plugin result '{name}' could not be posted to the game thread."));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { owner.executionGuard.Record($"cpu:{name}", ex); }
        }

        private async Task RepeatAsync(string name, TimeSpan interval, Action action)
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
                while (await timer.WaitForNextTickAsync(owner.lifetime.Token).ConfigureAwait(false))
                {
                    if (Interlocked.Exchange(ref pending, 1) == 0 && !Post(name, Tick))
                        Volatile.Write(ref pending, 0);
                }
            }
            catch (OperationCanceledException) when (owner.lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                owner.logger.Log(OperationsLogLevel.Error, owner.logSource,
                    ServerText($"Scheduled plugin action '{name}' failed."), ex);
            }
        }

        private async Task RunIoCoreAsync<T>(
            string name,
            Func<CancellationToken, ValueTask<T>> operation,
            Action<T> apply)
        {
            try
            {
                owner.lifetime.Token.ThrowIfCancellationRequested();
                T result = await operation(owner.lifetime.Token).ConfigureAwait(false);
                if (!await ApplyAsync(name, result, apply).ConfigureAwait(false))
                {
                    owner.logger.Log(OperationsLogLevel.Warning, owner.logSource,
                        ServerText($"Async plugin result '{name}' could not be posted to the game thread."));
                }
            }
            catch (OperationCanceledException) when (owner.lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                owner.executionGuard.Record($"io:{name}", ex);
            }
        }

        // Keep the worker's admission slot until its result actually runs (or retirement cancels it).
        private async ValueTask<bool> ApplyAsync<T>(string name, T result, Action<T> apply)
        {
            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!TryPost(name, () =>
            {
                try { owner.executionGuard.TryInvoke($"task:{name}", apply, result); }
                finally { applied.TrySetResult(); }
            })) return false;
            await applied.Task.WaitAsync(stopping).ConfigureAwait(false);
            return true;
        }

        private static void Validate(string name, Action action)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(action);
        }
    }
}
