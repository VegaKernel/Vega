using System.Text.Json;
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
            string log = Path.Combine(directory.FullName, "vega-operations.jsonl");
            string emergency = Path.ChangeExtension(log, "critical.jsonl");
            var normal = new OperationsLogRecord(1, DateTimeOffset.UtcNow, OperationsLogLevel.Information, "fixture", "ordinary", null, null);
            var critical = new OperationsLogRecord(2, DateTimeOffset.UtcNow, OperationsLogLevel.Critical, "fixture", "critical diagnostic", "fixture stack", null);
            using (var sink = new JsonFileOperationsLogSink(log))
            {
                sink.Emit(normal);
                Assert.That(File.Exists(emergency), Is.False);
                sink.Emit(critical);
                Assert.That(JsonSerializer.Deserialize<OperationsLogRecord>(File.ReadAllText(emergency)), Is.EqualTo(critical));
            }
            var records = File.ReadLines(log).Select(line => JsonSerializer.Deserialize<OperationsLogRecord>(line)).ToArray();
            Assert.That(records, Is.EqualTo(new[] { normal, critical }));
        }
        finally { directory.Delete(true); }
    }
}
