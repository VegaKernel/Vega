using System.Collections.Concurrent;
using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Operations.Logging;

namespace Vega.Runtime.Tests.Operations;

public sealed class FileOperationsLogSinkTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Test]
    public async Task SlowWriterDoesNotBlockProducersAndShutdownDrainsOnlyAcceptedRecords()
    {
        var writer = new ControlledWriter();
        var diagnostics = new ConcurrentQueue<string>();
        using var sink = new FileOperationsLogSink(writer, 2, diagnostics.Enqueue);
        try
        {
            await Task.Run(() => sink.Emit(Record(1))).WaitAsync(Timeout);
            await writer.FlushStarted.Task.WaitAsync(Timeout);
            await Task.Run(() =>
            {
                sink.Emit(Record(2));
                sink.Emit(Record(3));
                sink.Emit(Record(4));
            }).WaitAsync(Timeout);
            Assert.That(sink.DroppedRecords, Is.EqualTo(1));
        }
        finally { writer.ReleaseFlush.TrySetResult(); }

        sink.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(writer.Lines, Is.EqualTo(new[] { Record(1), Record(2), Record(3) }.Select(FileOperationsLogSink.Format)));
            Assert.That(writer.Flushes, Is.EqualTo(2));
            Assert.That(diagnostics, Has.Some.Contains("1 records dropped"));
        });
    }

    [Test]
    public async Task DiskFailureCountsUnconfirmedAndQueuedRecordsWithoutBreakingMemoryHistory()
    {
        var writer = new ControlledWriter();
        var failureReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sink = new FileOperationsLogSink(writer, 2, _ => failureReported.TrySetResult());
        var store = new BoundedOperationsLogStore();
        var logger = new StructuredOperationsLogger([sink, store]);
        try
        {
            logger.Log(OperationsLogLevel.Warning, "test", "unflushed");
            await writer.FlushStarted.Task.WaitAsync(Timeout);
            logger.Log(OperationsLogLevel.Warning, "test", "queued");
            writer.ReleaseFlush.TrySetException(new IOException("disk unavailable"));
            await failureReported.Task.WaitAsync(Timeout);
            logger.Log(OperationsLogLevel.Warning, "test", "after failure");
        }
        finally { writer.ReleaseFlush.TrySetResult(); }

        Assert.Multiple(() =>
        {
            Assert.That(sink.DroppedRecords, Is.EqualTo(3));
            Assert.That(writer.Lines, Has.Count.EqualTo(1));
            Assert.That(store.Query(new OperationsLogFilter()).Select(record => record.Text),
                Is.EqualTo(new[] { "unflushed", "queued", "after failure" }));
        });
    }

    [Test]
    public void FileAlwaysRetainsAuditEventsWithoutQueueingPacketDiagnostics()
    {
        var store = new BoundedOperationsLogStore();
        var output = new StringWriter();
        using (var file = new FileOperationsLogSink(output, 8, Assert.Fail))
        {
            var logger = new StructuredOperationsLogger([store, file]);
            logger.Log(OperationsLogLevel.Trace, "test", "detail");
            logger.Log(OperationsLogLevel.Debug, "packet-security", "rejection");
            logger.Log(OperationsLogLevel.Information, "chat", "public");
            logger.Log(OperationsLogLevel.Debug, "commands", "attempt");
            logger.Log(OperationsLogLevel.Information, "commands", "action");
            logger.Log(OperationsLogLevel.Warning, "packet-security", "violation");
            Assert.That(file.DroppedRecords, Is.Zero);
        }

        var messages = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd().Split("] ")[^1]).ToArray();
        Assert.That(messages, Is.EqualTo(new[] { "public", "attempt", "action", "violation" }));
        Assert.That(store.Query(new()), Has.Count.EqualTo(6));
    }

    [Test]
    public void SeparateInstancesAppendTextToTheSameFile()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        string path = Path.Combine(directory.FullName, "operations.log");
        try
        {
            using (var first = new FileOperationsLogSink(path)) first.Emit(Record(1));
            using (var second = new FileOperationsLogSink(path)) second.Emit(Record(2));

            Assert.That(File.ReadLines(path), Is.EqualTo(new[] { Record(1), Record(2) }.Select(FileOperationsLogSink.Format)));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void SeparateLaunchesUseUniqueNamesAndKeepUnicodeAndEscapeControlCharacters()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            var timestamp = new DateTimeOffset(2026, 12, 2, 14, 30, 0, TimeSpan.Zero);
            var entry = Record(1) with { Text = "Привет — 日本語 + 'test'\n\"test\"" };
            using (var first = FileOperationsLogSink.CreateSession(directory.FullName, timestamp)) first.Emit(entry);
            using (var second = FileOperationsLogSink.CreateSession(directory.FullName, timestamp)) second.Emit(Record(2));
            var files = directory.GetFiles("*.log");
            Assert.That(files, Has.Length.EqualTo(2));
            string text = File.ReadAllText(Path.Combine(directory.FullName, "2026-12-02_14-30-00.000.log"));
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("Привет"));
                Assert.That(text, Does.Contain("日本語"));
                Assert.That(text, Does.Contain("+ 'test'"));
                Assert.That(text, Does.Not.Contain("\"Exception\""));
                Assert.That(text, Does.Not.Contain("\"CorrelationId\""));
                Assert.That(text.TrimEnd(), Is.EqualTo(FileOperationsLogSink.Format(entry)));
                Assert.That(text, Does.Contain("[INFO] [test] Привет"));
                Assert.That(FileOperationsLogSink.Format(entry with { Text = "x\r\n\u001b[31m" }),
                    Does.EndWith("x   [31m"));
                Assert.That(File.ReadAllLines(Path.Combine(directory.FullName, "2026-12-02_14-30-00.000.log")), Has.Length.EqualTo(1));
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public void SessionRecordsKeepAddressAndSuppressNativeDuplicates()
    {
        var writer = new StringWriter();
        using (var sink = new FileOperationsLogSink(writer, 8, Assert.Fail))
        {
            sink.Emit(Record(1) with { Source = "terraria-console", Text = "Alex has joined." });
            sink.Emit(Record(2) with { Source = "join", Text = "Alex [0] (192.0.2.46)" });
            sink.Emit(Record(3) with { Source = "terraria-console", Text = "Alex has left." });
            sink.Emit(Record(4) with { Source = "chat", Text = "Alex has joined." });
        }
        Assert.That(writer.ToString(), Does.Contain("192.0.2.46").And.Contain("[chat]").And.Not.Contain("terraria-console"));
    }

    private static OperationsLogRecord Record(long sequence) =>
        new(sequence, DateTimeOffset.UnixEpoch, OperationsLogLevel.Information, "test", $"message {sequence}");


    private sealed class ControlledWriter : StringWriter
    {
        public TaskCompletionSource FlushStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Lines { get; } = [];
        public int Flushes { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            Lines.Add(value!);
            return Task.CompletedTask;
        }

        public override Task FlushAsync()
        {
            Flushes++;
            FlushStarted.TrySetResult();
            return ReleaseFlush.Task;
        }
    }
}
