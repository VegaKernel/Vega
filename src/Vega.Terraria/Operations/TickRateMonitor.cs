using Vega.Contracts.Operations;

namespace Vega.Terraria.Operations;

internal sealed class TickRateMonitor
{
    internal const int OneMinuteSampleCapacity = 60;
    internal const int OneMinuteTickCapacity = 3_600;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan sampleInterval;
    private readonly Func<long?> readThreadCpu;
    private readonly Queue<double> history = new(OneMinuteSampleCapacity);
    private readonly double[] tickDurations = new double[OneMinuteTickCapacity];
    private readonly double[] nativeWorkDurations = new double[OneMinuteTickCapacity];
    private readonly double[] percentileScratch = new double[OneMinuteTickCapacity];
    private long windowStartedAt;
    private long previousTickAt;
    private bool hasPreviousTick;
    private int tickDurationIndex;
    private int tickDurationCount;
    private int nativeWorkIndex;
    private int nativeWorkCount;
    private int updatesInWindow;
    private double minimum = double.PositiveInfinity;
    private double maximum;
    private DateTimeOffset? minimumAt;
    private DateTimeOffset? maximumAt;
    private TickRateStatisticsSnapshot snapshot = TickRateStatisticsSnapshot.Empty;
    private long? previousThreadCpu;
    private int previousThreadId;

    public TickRateMonitor(TimeProvider? timeProvider = null, TimeSpan? sampleInterval = null, Func<long?>? readThreadCpu = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.readThreadCpu = readThreadCpu ?? (() => ThreadCpuClock.TryGetTimestampNanoseconds(out long value) ? value : null);
        this.sampleInterval = sampleInterval ?? TimeSpan.FromSeconds(1);
        if (this.sampleInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleInterval));
        }

        windowStartedAt = this.timeProvider.GetTimestamp();
    }

    public TickRateStatisticsSnapshot RecordTick()
    {
        long now = timeProvider.GetTimestamp();
        RecordTickDuration(now);
        updatesInWindow++;
        TimeSpan elapsed = timeProvider.GetElapsedTime(windowStartedAt, now);
        if (elapsed < sampleInterval)
        {
            return snapshot;
        }

        double current = updatesInWindow / elapsed.TotalSeconds;
        updatesInWindow = 0;
        windowStartedAt = now;

        history.Enqueue(current);
        if (history.Count > OneMinuteSampleCapacity)
        {
            history.Dequeue();
        }

        DateTimeOffset sampledAt = timeProvider.GetUtcNow();
        if (current < minimum)
        {
            minimum = current;
            minimumAt = sampledAt;
        }

        if (current > maximum)
        {
            maximum = current;
            maximumAt = sampledAt;
        }

        (double p50, double p95, double p99) = CalculatePercentiles();
        double intervalMaximum = tickDurationCount == 0 ? 0 : percentileScratch[tickDurationCount - 1];
        (double workP99, double workMaximum, int overruns) = CalculateNativeWork();
        snapshot = new TickRateStatisticsSnapshot(
            current,
            history.Average(),
            minimum,
            minimumAt,
            maximum,
            maximumAt,
            history.Count,
            p50,
            p95,
            p99)
        {
            GameThreadCpuPercent = SampleThreadCpu(elapsed),
            TickIntervalMaximumMilliseconds = intervalMaximum,
            NativeTickWorkSampleCount = nativeWorkCount,
            NativeTickWorkP99Milliseconds = workP99,
            NativeTickWorkMaximumMilliseconds = workMaximum,
            NativeTickWorkOverrunCount = overruns
        };
        return snapshot;
    }

    public void RecordCompletedTick(TimeSpan nativeWork)
    {
        if (nativeWork < TimeSpan.Zero) return;
        nativeWorkDurations[nativeWorkIndex] = nativeWork.TotalMilliseconds;
        nativeWorkIndex = (nativeWorkIndex + 1) % nativeWorkDurations.Length;
        nativeWorkCount = Math.Min(nativeWorkCount + 1, nativeWorkDurations.Length);
    }

    public void Reset()
    {
        history.Clear();
        updatesInWindow = 0;
        previousTickAt = 0;
        hasPreviousTick = false;
        tickDurationIndex = 0;
        tickDurationCount = 0;
        nativeWorkIndex = nativeWorkCount = 0;
        Array.Clear(tickDurations);
        minimum = double.PositiveInfinity;
        maximum = 0;
        minimumAt = null;
        maximumAt = null;
        snapshot = TickRateStatisticsSnapshot.Empty;
        previousThreadCpu = null;
        previousThreadId = 0;
        windowStartedAt = timeProvider.GetTimestamp();
    }

    private double? SampleThreadCpu(TimeSpan elapsed)
    {
        int threadId = Environment.CurrentManagedThreadId;
        long? current = readThreadCpu();
        double? result = current is long value && previousThreadCpu is long previous && threadId == previousThreadId && value >= previous
            ? Math.Clamp((value - previous) / (elapsed.TotalSeconds * 10_000_000d), 0, 100) : null;
        previousThreadCpu = current;
        previousThreadId = threadId;
        return result;
    }

    private void RecordTickDuration(long now)
    {
        if (hasPreviousTick)
        {
            double milliseconds = timeProvider.GetElapsedTime(previousTickAt, now).TotalMilliseconds;
            if (milliseconds > 0 && double.IsFinite(milliseconds))
            {
                tickDurations[tickDurationIndex] = milliseconds;
                tickDurationIndex = (tickDurationIndex + 1) % tickDurations.Length;
                tickDurationCount = Math.Min(tickDurationCount + 1, tickDurations.Length);
            }
        }

        previousTickAt = now;
        hasPreviousTick = true;
    }

    private (double P50, double P95, double P99) CalculatePercentiles()
    {
        if (tickDurationCount == 0)
        {
            return (0, 0, 0);
        }

        for (int index = 0; index < tickDurationCount; index++)
        {
            percentileScratch[index] = tickDurations[index];
        }

        Array.Sort(percentileScratch, 0, tickDurationCount);
        return (
            PercentileFromSorted(0.50),
            PercentileFromSorted(0.95),
            PercentileFromSorted(0.99));
    }

    private double PercentileFromSorted(double percentile)
    {
        int rank = Math.Clamp(
            (int)Math.Ceiling(percentile * tickDurationCount) - 1,
            0,
            tickDurationCount - 1);
        return percentileScratch[rank];
    }

    private (double P99, double Maximum, int Overruns) CalculateNativeWork()
    {
        if (nativeWorkCount == 0) return (0, 0, 0);
        int overruns = 0;
        for (int index = 0; index < nativeWorkCount; index++)
        {
            double work = nativeWorkDurations[index];
            percentileScratch[index] = work;
            if (work > 1000d / 60) overruns++;
        }
        Array.Sort(percentileScratch, 0, nativeWorkCount);
        return (percentileScratch[(int)Math.Ceiling(0.99 * nativeWorkCount) - 1],
            percentileScratch[nativeWorkCount - 1], overruns);
    }
}
