using System.Runtime.Versioning;
using Vega.Contracts.Operations;

namespace Vega.Runtime;

/// <summary>Receives fixed operations from the local Windows launcher, independently of terminal focus.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DailyShutdownSignals : IDisposable
{
    private readonly List<(EventWaitHandle Event, RegisteredWaitHandle Wait)> signals = [];
    private readonly CancellationTokenSource stopping = new();

    internal static DailyShutdownSignals? Connect(IOperationsCommandService commands, IOperationsLogger logger)
    {
        string? pid = Environment.GetEnvironmentVariable("VEGA_DAILYSHUTDOWN_PID");
        if (pid is null) return null;
        string? warning = Environment.GetEnvironmentVariable("VEGA_DAILYSHUTDOWN_WARNING");
        // A sandbox must never subscribe to the primary server's signals.
        Environment.SetEnvironmentVariable("VEGA_DAILYSHUTDOWN_PID", null);
        Environment.SetEnvironmentVariable("VEGA_DAILYSHUTDOWN_WARNING", null);
        if (!int.TryParse(pid, out int id) || id <= 0 || string.IsNullOrWhiteSpace(warning) ||
            warning.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("Invalid DailyShutdown launch settings.");

        var listener = new DailyShutdownSignals();
        try
        {
            listener.Register(id, "save", commands, logger);
            listener.Register(id, "off", commands, logger);
            listener.Register(id, "warning", commands, logger, warning);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private void Register(int pid, string operation, IOperationsCommandService commands, IOperationsLogger logger,
        string? warning = null)
    {
        var signal = EventWaitHandle.OpenExisting($@"Local\Vega.DailyShutdown.{pid}.{operation}");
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
            try
            {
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
            finally { Volatile.Write(ref busy, 0); }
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
