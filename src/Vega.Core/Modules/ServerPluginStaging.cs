using System.Collections.Concurrent;
using System.Diagnostics;
using Vega.Contracts.Operations;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Modules;

// The host serializes catalog mutations. An abandoned worker may only dispose its own image.
internal sealed class ServerPluginStaging(ServerPluginHotReloadOptions options, CancellationToken shutdown, IOperationsLogger logger)
{
    private const int MaxPendingPaths = 8;
    private readonly ConcurrentDictionary<string, byte> pending = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<StagedPlugin?> LoadAsync(string path, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        var staged = await RunAsync(path, options.StartupTimeoutMilliseconds, token,
            stop => StagedPlugin.TryLoadAsync(path, stop)).ConfigureAwait(false);
        if (staged is null) return null;
        // Retirement of the previous activation has its own deadline.
        staged.RemainingStartupTime = TimeSpan.FromMilliseconds(options.StartupTimeoutMilliseconds) - Stopwatch.GetElapsedTime(started);
        if (staged.RemainingStartupTime > TimeSpan.Zero) return staged;
        await DiscardAsync(staged).ConfigureAwait(false);
        throw StagingTimeout(path);
    }

    internal async Task DiscardAsync(StagedPlugin staged)
    {
        try
        {
            await RunAsync(staged.AssemblyPath, options.UnloadTimeoutMilliseconds, CancellationToken.None,
                async _ => { await staged.DiscardAsync().ConfigureAwait(false); return null; }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "plugin-loader",
                ServerText($"Could not finish discarding staged plugin '{Path.GetFileName(staged.AssemblyPath)}'."), ex);
        }
    }

    private async Task<StagedPlugin?> RunAsync(string path, int milliseconds, CancellationToken caller,
        Func<CancellationToken, Task<StagedPlugin?>> operation)
    {
        // Only the catalog lane adds paths. Cleanup workers only remove their own reservation.
        if (pending.Count >= MaxPendingPaths || !pending.TryAdd(path, 0))
            throw new InvalidOperationException(GetText("Plugin staging is busy. Retry after the pending operation finishes."));

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(caller, shutdown);
        var token = stopping.Token;
        // Always start disposal, including during shutdown. A canceled waiter hands cleanup to the worker.
        var work = Task.Run(async () =>
        {
            try { return await operation(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            // Catalog diagnostics must not evaluate a plugin-defined exception on the mutation lane.
            catch (Exception ex) { throw new InvalidOperationException(ex.Message); }
        });
        try
        {
            var result = await work.WaitAsync(TimeSpan.FromMilliseconds(milliseconds), token).ConfigureAwait(false);
            pending.TryRemove(path, out _);
            return result;
        }
        catch (Exception error)
        {
            stopping.Cancel();
            if (work.IsFaulted || work.IsCanceled)
            {
                _ = work.Exception;
                pending.TryRemove(path, out _);
            }
            else
            {
                // Even a synchronously blocking DisposeAsync must run off the catalog lane.
                _ = Task.Run(() => ReleaseLateAsync(path, work));
            }
            if (error is TimeoutException) throw StagingTimeout(path);
            throw;
        }
    }

    private async Task ReleaseLateAsync(string path, Task<StagedPlugin?> work)
    {
        try
        {
            var image = await work.ConfigureAwait(false);
            if (image is not null) await image.DiscardAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "plugin-loader",
                ServerText($"Late plugin staging operation failed for '{Path.GetFileName(path)}'."), new InvalidOperationException(ex.Message));
        }
        finally { pending.TryRemove(path, out _); }
    }

    private static TimeoutException StagingTimeout(string path) =>
        new(GetText($"Plugin staging timed out for '{Path.GetFileName(path)}'."));
}
