namespace Vega.Persistence.Relational;

internal static class SnapshotTiming
{
    // Commits and authenticated IPC hints wake workers immediately. Poll only for missed changes.
    internal const int ReconcileMs = 30_000;
    internal const int MaximumAgeMs = 5 * 60_000;

    internal static int NextDelay(ref int retry, bool success, int period)
    {
        retry = success ? 0 : Math.Min(retry == 0 ? 2_000 : retry * 2, period);
        return success ? period : retry;
    }
}
