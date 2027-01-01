using System.Security.Cryptography;
using System.Threading.Channels;
using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Operations.Logging;

namespace Vega.Runtime.Tests.Operations;

[TestFixture, NonParallelizable]
public sealed class WatchdogSignalsTests
{
    [Test]
    public async Task LauncherSignalsAreConsumedOnceWithoutUsingConsoleInput()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Ignore("Windows launcher"); return; }
        const string notice = "VEGA_WATCHDOG_WARNING";
        var oldNotice = Environment.GetEnvironmentVariable(notice);
        var commands = new Commands();
        var logger = new StructuredOperationsLogger([]);
        string prefix = $@"Local\Vega.Watchdog.{Environment.ProcessId}.";
        using var save = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "save");
        using var off = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "off");
        using var warning = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "warning");
        using var check = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "check");
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "ready");
        using var offline = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "offline");
        int probes = 0;
        ValueTask<bool> Probe(CancellationToken _) => Interlocked.Increment(ref probes) switch
        {
            1 => throw new TimeoutException(),
            2 => ValueTask.FromResult(false),
            _ => ValueTask.FromResult(true)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            Environment.SetEnvironmentVariable(notice, "Минута до остановки");
            save.Set(); // A tray request can arrive while the world is being prepared.
            using var listener = WatchdogSignals.Connect(commands, logger, Probe);
            Assert.That(listener, Is.Not.Null);
            Assert.That(WatchdogSignals.Connect(commands, logger, Probe), Is.Null);
            Assert.That(Environment.GetEnvironmentVariable(notice), Is.Null);
            Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("save"));
            foreach (var expected in new[] { offline, offline, ready })
            {
                check.Set();
                Assert.That(expected.WaitOne(TimeSpan.FromSeconds(2)), Is.True);
            }
            warning.Set();
            for (int i = 0; i < 3; i++)
                Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("broadcast Минута до остановки"));
            off.Set();
            Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("off"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(notice, oldNotice);
        }
    }

    [Test]
    public void ProtectedPeerKeysAreResolvedWithoutChangingTheProcessEnvironment()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Ignore("Windows DPAPI"); return; }
        string file = Path.GetTempFileName();
        const string name = "VEGA_TESTSOURCE_TO_TESTPEER";
        string? original = Environment.GetEnvironmentVariable(name);
        try
        {
            File.WriteAllBytes(file, ProtectedData.Protect(
                "{\"VEGA_TESTSOURCE_TO_TESTPEER\":\"test-only\"}"u8.ToArray(), null, DataProtectionScope.CurrentUser));
            var resolve = ClusterSecrets.Load(file)!;
            Assert.That(resolve(name), Is.EqualTo("test-only"));
            Assert.That(resolve("SystemRoot"), Is.EqualTo(Environment.GetEnvironmentVariable("SystemRoot")));
            Assert.That(Environment.GetEnvironmentVariable(name), Is.EqualTo(original));
            File.WriteAllBytes(file, [1, 2, 3]);
            Assert.Throws<CryptographicException>(() => ClusterSecrets.Load(file));
        }
        finally { File.Delete(file); }
        Assert.That(ClusterSecrets.Load(file), Is.Null);
    }

    private sealed class Commands : IOperationsCommandService
    {
        private readonly Channel<string> received = Channel.CreateUnbounded<string>();
        public ValueTask<string> ReadAsync(CancellationToken token) => received.Reader.ReadAsync(token);
        public ValueTask<OperationsActionResult> ExecuteAsync(string commandText, CancellationToken cancellationToken)
        {
            received.Writer.TryWrite(commandText);
            return ValueTask.FromResult(new OperationsActionResult(CommandExecutionStatus.Success, null, []));
        }
    }
}
