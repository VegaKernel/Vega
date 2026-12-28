using System.Threading.Channels;
using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Operations.Logging;

namespace Vega.Runtime.Tests.Operations;

[TestFixture, NonParallelizable]
public sealed class DailyShutdownSignalsTests
{
    [Test]
    public async Task LauncherSignalsAreConsumedOnceWithoutUsingConsoleInput()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows launcher");
        const string parent = "VEGA_DAILYSHUTDOWN_PID", notice = "VEGA_DAILYSHUTDOWN_WARNING";
        var oldParent = Environment.GetEnvironmentVariable(parent);
        var oldNotice = Environment.GetEnvironmentVariable(notice);
        var commands = new Commands();
        var logger = new StructuredOperationsLogger([]);
        string prefix = $@"Local\Vega.DailyShutdown.{Environment.ProcessId}.";
        using var save = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "save");
        using var off = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "off");
        using var warning = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + "warning");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            Environment.SetEnvironmentVariable(parent, Environment.ProcessId.ToString());
            Environment.SetEnvironmentVariable(notice, "Минута до остановки");
            save.Set(); // A tray request can arrive while the world is being prepared.
            using var listener = DailyShutdownSignals.Connect(commands, logger);
            Assert.That(listener, Is.Not.Null);
            Assert.That(DailyShutdownSignals.Connect(commands, logger), Is.Null);
            Assert.That(Environment.GetEnvironmentVariable(notice), Is.Null);
            Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("save"));
            warning.Set();
            for (int i = 0; i < 3; i++)
                Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("broadcast Минута до остановки"));
            off.Set();
            Assert.That(await commands.ReadAsync(timeout.Token), Is.EqualTo("off"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(parent, oldParent);
            Environment.SetEnvironmentVariable(notice, oldNotice);
        }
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
