using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;
using Vega.Terraria.Hooking;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture]
public sealed class NativeWiringWorkBudgetTests
{
    [Test]
    public void CompleteOperationsAreChargedAndNewWorkRecoversWithoutQueuing()
    {
        var clock = new ManualClock();
        using var budget = new NativeWiringWorkBudget(new GameThread(), new QuietLogger(), 250, clock);
        Assert.That(budget.TryBegin(), Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(4));
        Assert.That(budget.TryBegin(), Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(4));
        budget.End();
        budget.End();
        // A nested call belongs to the same activation, not another independent charge.
        Assert.That(budget.TryBegin(), Is.True);
        clock.Advance(TimeSpan.FromMilliseconds(12));
        budget.End();
        Assert.That(budget.TryBegin(), Is.False);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.That(budget.TryBegin(), Is.True);
        budget.End();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public void Advance(TimeSpan elapsed) => timestamp += elapsed.Ticks;
    }

    private sealed class GameThread : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => step();
        public void AssertGameThread() { }
    }

    private sealed class QuietLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text,
            Exception? exception = null, string? correlationId = null) { }
    }
}
