using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Operations.Logging;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class CriticalLogPersistenceTests
{
    [Test]
    public void CriticalRecordIsDurableBeforeQueuedWorkerShutdown()
    {
        var directory = Directory.CreateTempSubdirectory("vega-critical-log-");
        try
        {
            string log = Path.Combine(directory.FullName, "vega-operations.log");
            string emergency = Path.ChangeExtension(log, "critical.log");
            var normal = new OperationsLogRecord(1, DateTimeOffset.UtcNow, OperationsLogLevel.Information, "fixture", "ordinary", null, null);
            var critical = new OperationsLogRecord(2, DateTimeOffset.UtcNow, OperationsLogLevel.Critical, "fixture", "critical diagnostic", "fixture stack", null);
            using (var sink = new FileOperationsLogSink(log))
            {
                sink.Emit(normal);
                Assert.That(File.Exists(emergency), Is.False);
                sink.Emit(critical);
                Assert.That(File.ReadAllText(emergency), Does.Contain("[FATAL] [fixture] critical diagnostic | fixture stack"));
            }
            var records = File.ReadAllLines(log);
            Assert.That(records, Is.EqualTo(new[] { normal, critical }.Select(FileOperationsLogSink.Format)));
        }
        finally { directory.Delete(true); }
    }
}
