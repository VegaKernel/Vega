using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Threading.Channels;
using Vega.Contracts.Operations;

namespace Vega.Operations.Logging;

public sealed class FileOperationsLogSink : IOperationsLogSink, IDisposable
{
    private const int QueueCapacity = 16_384;
    private const int BatchSize = 128;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    // Each physical line is one event. A client must not be able to forge log headers
    // or inject terminal escapes. Format off the game thread, except for fatal errors.
    internal static string Format(OperationsLogRecord record)
    {
        string level = record.Level switch
        {
            OperationsLogLevel.Information => "INFO", OperationsLogLevel.Warning => "WARN",
            OperationsLogLevel.Error => "ERROR", OperationsLogLevel.Critical => "FATAL",
            OperationsLogLevel.Debug => "DEBUG", _ => "TRACE"
        };
        string error = record.Exception is { Length: > 0 } ex ? " | " + Clean(ex) : "";
        string trace = record.CorrelationId is { Length: > 0 } id && record.Level >= OperationsLogLevel.Warning
            ? $" [id={Clean(id)}]" : "";
        return string.Create(CultureInfo.InvariantCulture,
            $"[{record.Timestamp.ToLocalTime():HH:mm:ss.fff}] [{level}] [{Clean(record.Source)}] {Clean(record.Text)}{error}{trace}");
    }

    private static string Clean(string text)
    {
        for (int i = 0; i < text.Length; i++)
            if (Control(text[i]))
                return string.Create(text.Length, text, static (span, value) =>
                {
                    for (int j = 0; j < value.Length; j++) span[j] = Control(value[j]) ? ' ' : value[j];
                });
        return text;
    }

    private static bool Control(char c) => char.IsControl(c) || c is '\u2028' or '\u2029' or '\u202e';

    private readonly Channel<OperationsLogRecord> queue;
    private readonly Action<string> report;
    private readonly string? criticalPath;
    private readonly object criticalSync = new();
    private readonly Task worker;
    private long droppedRecords;
    private int disposed;

    public FileOperationsLogSink(string path)
        : this(OpenWriter(path), QueueCapacity, Console.Error.WriteLine,
            Path.ChangeExtension(Path.GetFullPath(path), "critical.log")) { }

    /// <summary>Reserve a separate timestamped log atomically, including simultaneous starts.</summary>
    public static FileOperationsLogSink CreateSession(string directory, DateTimeOffset? timestamp = null)
    {
        Directory.CreateDirectory(directory);
        string name = (timestamp ?? DateTimeOffset.Now).ToString("yyyy-MM-dd_HH-mm-ss.fff", CultureInfo.InvariantCulture);
        for (int suffix = 0; ; suffix++)
        {
            string path = Path.Combine(directory, (suffix == 0 ? name : $"{name}-{suffix}") + ".log");
            try
            {
                var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                    FileShare.ReadWrite, 4096, FileOptions.Asynchronous));
                return new FileOperationsLogSink(writer, QueueCapacity, Console.Error.WriteLine,
                    Path.ChangeExtension(Path.GetFullPath(path), "critical.log"));
            }
            catch (IOException) when (File.Exists(path)) { }
        }
    }

    internal FileOperationsLogSink(TextWriter writer, int capacity, Action<string> report, string? criticalPath = null)
    {
        this.report = report;
        this.criticalPath = criticalPath;
        queue = Channel.CreateBounded<OperationsLogRecord>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        worker = Task.Run(() => WriteAsync(writer));
    }

    public long DroppedRecords => Interlocked.Read(ref droppedRecords);

    public void Emit(OperationsLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        // Dashboard verbosity is interactive. Keep chat and command audit records
        // on disk even if their severity changes, without queuing packet diagnostics.
        if (record.Source == "terraria-console" && record.Level == OperationsLogLevel.Information &&
            (record.Text.EndsWith(" has joined.", StringComparison.Ordinal) ||
             record.Text.EndsWith(" has left.", StringComparison.Ordinal))) return;
        if (record.Level < OperationsLogLevel.Information && record.Source is not ("chat" or "commands")) return;
        // The normal worker may not be scheduled before an unhandled exception
        // terminates the process. Keep only critical records in an independent,
        // durable journal; ordinary gameplay logs still use the nonblocking queue.
        if (record.Level == OperationsLogLevel.Critical && criticalPath is not null && Volatile.Read(ref disposed) == 0)
            PersistCritical(record);
        if (!queue.Writer.TryWrite(record)) Interlocked.Increment(ref droppedRecords);
    }

    private void PersistCritical(OperationsLogRecord record)
    {
        try
        {
            byte[] data = System.Text.Encoding.UTF8.GetBytes(Format(record) + "\n");
            lock (criticalSync)
            {
                using var file = new FileStream(criticalPath!, FileMode.Append, FileAccess.Write, FileShare.Read);
                file.Write(data);
                file.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) { Report($"Vega critical journal write failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        queue.Writer.TryComplete();
        try { worker.WaitAsync(ShutdownTimeout).GetAwaiter().GetResult(); }
        catch (TimeoutException) { Report(GetText("Vega file logging did not finish within 5 seconds; queued records may not be saved.")); }
        long dropped = DroppedRecords;
        if (dropped > 0) Report(GetText($"Vega file logging: {dropped} records dropped or not confirmed written."));
    }

    private async Task WriteAsync(TextWriter writer)
    {
        int unflushed = 0;
        bool reportedOverflow = false;
        try
        {
            while (await queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (unflushed < BatchSize && queue.Reader.TryRead(out OperationsLogRecord? record))
                {
                    unflushed++;
                    await writer.WriteLineAsync(Format(record)).ConfigureAwait(false);
                }
                await writer.FlushAsync().ConfigureAwait(false);
                unflushed = 0;

                if (!reportedOverflow && DroppedRecords > 0 && Volatile.Read(ref disposed) == 0)
                {
                    reportedOverflow = true;
                    Report(GetText("Vega file logging queue overflowed; incoming file log records were dropped."));
                }
            }
        }
        catch (Exception ex)
        {
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out _)) unflushed++;
            Interlocked.Add(ref droppedRecords, unflushed);
            Report(GetText($"Vega file logging disabled after a write failure: {ex.Message}"));
        }
        finally
        {
            try { await writer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Report(GetText($"Vega file logging failed to close: {ex.Message}")); }
        }
    }

    private void Report(string message)
    {
        try { report(message); }
        catch { }
    }

    private static StreamWriter OpenWriter(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        return new StreamWriter(new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous));
    }
}
