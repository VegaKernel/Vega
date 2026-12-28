using Vega.Contracts.Operations;

namespace Vega.Operations.Logging;

public sealed class StructuredOperationsLogger : IOperationsLogger
{
    private readonly IReadOnlyList<IOperationsLogSink> sinks;
    private long sequence;

    public StructuredOperationsLogger(IEnumerable<IOperationsLogSink> sinks)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        this.sinks = Array.AsReadOnly(sinks.ToArray());
    }

    public void Log(
        OperationsLogLevel level,
        string source,
        string text,
        Exception? exception = null,
        string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(text);

        var record = new OperationsLogRecord(
            Interlocked.Increment(ref sequence),
            DateTimeOffset.UtcNow,
            level,
            source,
            text,
            exception?.ToString(),
            correlationId);

        foreach (IOperationsLogSink sink in sinks)
        {
            try
            {
                sink.Emit(record);
            }
            catch
            {
                // A diagnostic sink must never take down the server or block other sinks.
            }
        }
    }
}

public sealed class ConsoleOperationsLogSink(OperationsLogLevel minimumLevel = OperationsLogLevel.Information) : IOperationsLogSink
{
    private static readonly object Sync = new();
    private readonly TextWriter output = Console.Out;
    private readonly TextWriter error = Console.Error;

    public void Emit(OperationsLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        // Native text has already been written to the underlying console by the capture writer.
        if (record.Level < minimumLevel || record.Source == "terraria-console") return;
        string line = $"{record.Timestamp:O} [{record.Level}] {record.Source}: {record.Text}";

        lock (Sync)
        {
            TextWriter writer = record.Level >= OperationsLogLevel.Warning ? error : output;
            writer.WriteLine(line);
            if (!string.IsNullOrWhiteSpace(record.Exception))
            {
                writer.WriteLine(record.Exception);
            }
        }
    }
}
