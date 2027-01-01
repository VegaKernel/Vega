using System.Runtime.Versioning;
using Vega.Contracts.Operations;

namespace Vega.Runtime;

/// <summary>Receives fixed operations from the local Windows launcher, independently of terminal focus.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WatchdogSignals : IDisposable
{
    private readonly List<(EventWaitHandle Event, RegisteredWaitHandle Wait)> signals = [];
    private readonly CancellationTokenSource stopping = new();

    internal static WatchdogSignals? Connect(IOperationsCommandService commands, IOperationsLogger logger,
        Func<CancellationToken, ValueTask<bool>> canRestart)
    {
        const string variable = "VEGA_WATCHDOG_WARNING";
        string? warning = Environment.GetEnvironmentVariable(variable);
        if (warning is null) return null;
        Environment.SetEnvironmentVariable(variable, null);
        if (string.IsNullOrWhiteSpace(warning) || warning.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("Invalid Watchdog warning.");
        int id = Environment.ProcessId;

        var listener = new WatchdogSignals();
        try
        {
            listener.Register(id, "save", commands, logger);
            listener.Register(id, "off", commands, logger);
            listener.Register(id, "warning", commands, logger, warning);
            listener.Register(id, "check", commands, logger, canRestart: canRestart);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private void Register(int pid, string operation, IOperationsCommandService commands, IOperationsLogger logger,
        string? warning = null, Func<CancellationToken, ValueTask<bool>>? canRestart = null)
    {
        var signal = EventWaitHandle.OpenExisting($@"Local\Vega.Watchdog.{pid}.{operation}");
        var token = stopping.Token;
        int busy = 0;
        try
        {
            var registration = ThreadPool.RegisterWaitForSingleObject(signal, (state, timedOut) =>
            {
                if (!token.IsCancellationRequested && Interlocked.Exchange(ref busy, 1) == 0)
                    _ = ExecuteAsync();
            }, null, Timeout.Infinite, executeOnlyOnce: false);
            signals.Add((signal, registration));
        }
        catch
        {
            signal.Dispose();
            throw;
        }

        async Task ExecuteAsync()
        {
            bool released = false;
            try
            {
                if (canRestart is not null)
                {
                    bool ready = false;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        ready = await canRestart(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Driver errors can contain connection details.
                        logger.Log(OperationsLogLevel.Warning, "watchdog", $"Database check failed ({ex.GetType().Name}).");
                    }
                    if (token.IsCancellationRequested) return;
                    string reply = ready && !timeout.IsCancellationRequested ? "ready" : "offline";
                    using var response = EventWaitHandle.OpenExisting($@"Local\Vega.Watchdog.{pid}.{reply}");
                    released = true;
                    Volatile.Write(ref busy, 0);
                    response.Set();
                    return;
                }
                string text = warning is null ? operation : "broadcast " + warning;
                for (int i = 0; i < (warning is null ? 1 : 3); i++)
                {
                    var result = await commands.ExecuteAsync(text, token).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        logger.Log(OperationsLogLevel.Error, "watchdog", $"{operation}: {result.ErrorCode ?? result.Status.ToString()}");
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "watchdog", operation, ex); }
            finally { if (!released) Volatile.Write(ref busy, 0); }
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        foreach (var (signal, wait) in signals)
        {
            wait.Unregister(null);
            signal.Dispose();
        }
        stopping.Dispose();
    }
}
