using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;

namespace Vega.Terraria.Hooking;

/// <summary>
/// Game-thread-owned wall-time budget for complete native wiring activations.
/// Suppression never interrupts an activation that has already been admitted.
/// </summary>
internal sealed class NativeWiringWorkBudget : IDisposable
{
    private readonly IGameThreadDispatcher dispatcher;
    private readonly IOperationsLogger logger;
    private readonly TimeProvider time;
    private readonly double budgetMillisecondsPerSecond;
    private readonly double maximumCredit;
    private double credit;
    private long lastReplenished;
    private long startedAt;
    private long lastReport;
    private long suppressed;
    private int depth;
    private bool attached;

    public NativeWiringWorkBudget(IGameThreadDispatcher dispatcher, IOperationsLogger logger,
        int budgetMillisecondsPerSecond, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budgetMillisecondsPerSecond);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(budgetMillisecondsPerSecond, 1000);
        this.dispatcher = dispatcher;
        this.logger = logger;
        this.budgetMillisecondsPerSecond = budgetMillisecondsPerSecond;
        time = timeProvider ?? TimeProvider.System;
        maximumCredit = Math.Min(1000d / 60, budgetMillisecondsPerSecond);
        credit = maximumCredit;
        lastReport = lastReplenished = time.GetTimestamp();
    }

    public void Attach()
    {
        if (attached) return;
        On.Terraria.Wiring.TripWire += OnTripWire;
        Hooks.Main.DedicatedTickCompleted += OnTickCompleted;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached) return;
        On.Terraria.Wiring.TripWire -= OnTripWire;
        Hooks.Main.DedicatedTickCompleted -= OnTickCompleted;
        attached = false;
    }

    private void OnTripWire(On.Terraria.Wiring.orig_TripWire orig, int left, int top, int width, int height)
    {
        if (!dispatcher.IsGameThread || global::Terraria.Main.gameMenu)
        {
            orig(left, top, width, height);
            return;
        }
        if (!TryBegin()) return;
        try { orig(left, top, width, height); }
        finally { End(); }
    }

    internal bool TryBegin()
    {
        // Nested native calls are part of the admitted operation, including native cleanup.
        // They must complete in their original order and are charged only once.
        if (depth != 0)
        {
            depth++;
            return true;
        }
        long now = time.GetTimestamp();
        Replenish(now);
        if (credit <= 0)
        {
            suppressed++;
            return false;
        }
        startedAt = now;
        depth = 1;
        return true;
    }

    internal void End()
    {
        if (--depth != 0) return;
        long now = time.GetTimestamp();
        Replenish(now);
        // Limit recovery debt to two seconds of credits. A single long native call
        // cannot be preempted; charge its cost and temporarily refuse new work instead.
        credit = Math.Max(-2 * budgetMillisecondsPerSecond,
            credit - time.GetElapsedTime(startedAt, now).TotalMilliseconds);
    }

    private void Replenish(long now)
    {
        credit = Math.Min(maximumCredit, credit +
            time.GetElapsedTime(lastReplenished, now).TotalSeconds * budgetMillisecondsPerSecond);
        lastReplenished = now;
    }

    private void OnTickCompleted(TimeSpan _)
    {
        if (suppressed == 0 || !dispatcher.IsGameThread) return;
        long now = time.GetTimestamp();
        if (time.GetElapsedTime(lastReport, now) < TimeSpan.FromSeconds(5)) return;
        long count = suppressed;
        suppressed = 0;
        lastReport = now;
        // Aggregate rather than logging each refusal on the game thread.
        logger.Log(OperationsLogLevel.Warning, "wiring-budget", FormattableString.Invariant(
            $"Native wiring work budget: {count} new activations suppressed; budget={budgetMillisecondsPerSecond:F0} ms/s."));
    }
}
