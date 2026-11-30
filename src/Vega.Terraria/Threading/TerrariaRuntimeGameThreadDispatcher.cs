using static Vega.Contracts.Localization.VegaText;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;

namespace Vega.Terraria.Threading;

/// <summary>
/// Bounded, time-sliced game-thread scheduler driven directly by the Terraria update hook.
/// </summary>
public sealed class TerrariaRuntimeGameThreadDispatcher : IGameThreadDispatcher, IDisposable
{
    private readonly record struct WorkItem(string Name, Delegate Callback, int EnqueuedAtMilliseconds)
    {
        public bool Step()
        {
            if (Callback is Action action)
            {
                action();
                return true;
            }
            return ((Func<bool>)Callback)();
        }
    }

    private sealed class Lane(int capacity)
    {
        internal readonly ConcurrentQueue<WorkItem> Items = new();
        internal int Capacity => capacity;
        private long admitted;
        private long retired;
        internal int Pending => (int)Math.Clamp(Volatile.Read(ref admitted) - Volatile.Read(ref retired), 0, capacity);

        internal bool TryPost(string name, Delegate callback)
        {
            // Read completions before reserving: a concurrent retirement can only make this
            // estimate conservative. Rejected reservations never enter the FIFO.
            long completed = Volatile.Read(ref retired);
            if (Interlocked.Increment(ref admitted) - completed > capacity)
            {
                Interlocked.Decrement(ref admitted);
                return false;
            }
            Items.Enqueue(new(name, callback, Environment.TickCount));
            return true;
        }

        // Only the authoritative consumer retires reservations. A yielded step keeps its slot.
        internal void Complete() => Volatile.Write(ref retired, retired + 1);
    }

    private readonly Lane pending;
    private readonly Lane control;
    private int ordinaryStepsUntilControl;
    private readonly int maxStepsPerTick;
    private readonly long budgetTicks;
    private long droppedCount;
    private int gameThreadId;
    private int threadMismatchReported;
    private bool attached;

    public TerrariaRuntimeGameThreadDispatcher(
        int queueCapacity = 4096,
        int maxStepsPerTick = 128,
        TimeSpan? budget = null)
    {
        if (queueCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        if (maxStepsPerTick <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStepsPerTick));
        }

        var effectiveBudget = budget ?? TimeSpan.FromMilliseconds(2);
        if (effectiveBudget <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(budget));
        }

        pending = new(queueCapacity);
        control = new(Math.Clamp(queueCapacity / 16, 1, 32));
        this.maxStepsPerTick = maxStepsPerTick;
        budgetTicks = Math.Max(1, (long)Math.Ceiling(effectiveBudget.TotalSeconds * Stopwatch.Frequency));
    }

    public bool IsGameThreadKnown => Volatile.Read(ref gameThreadId) != 0;

    public GameThreadQueueSnapshot ReadQueueMetrics() => new(
        pending.Pending, pending.Capacity, Volatile.Read(ref droppedCount),
        maxStepsPerTick, budgetTicks * 1000d / Stopwatch.Frequency)
    {
        ControlPending = control.Pending,
        ControlCapacity = control.Capacity,
        OldestPendingMilliseconds = OldestMilliseconds(pending.Items),
        OldestControlMilliseconds = OldestMilliseconds(control.Items)
    };

    private static double OldestMilliseconds(ConcurrentQueue<WorkItem> queue) =>
        queue.TryPeek(out var item) ? unchecked((uint)(Environment.TickCount - item.EnqueuedAtMilliseconds)) : 0;

    public bool IsGameThread
    {
        get
        {
            var captured = Volatile.Read(ref gameThreadId);
            return captured != 0 && captured == Environment.CurrentManagedThreadId;
        }
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        HookEvents.Terraria.Main.Update += OnUpdate;
        global::Terraria.Main.OnTickForThirdPartySoftwareOnly += OnIdleUpdate;
        attached = true;
    }

    public void AssertGameThread()
    {
        var captured = Volatile.Read(ref gameThreadId);
        if (captured == 0)
        {
            throw new InvalidOperationException(GetText("The Terraria game thread has not been identified yet."));
        }

        if (captured != Environment.CurrentManagedThreadId)
        {
            throw new InvalidOperationException(
                GetText($"Terraria state must be accessed on game thread {captured}; current thread is {Environment.CurrentManagedThreadId}."));
        }
    }

    public bool TryPost(string name, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return TryEnqueue(name, action, pending);
    }

    public bool TrySchedule(string name, Func<bool> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return TryEnqueue(name, step, pending);
    }

    public bool TryPostControl(string name, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return TryEnqueue(name, action, control);
    }

    private bool TryEnqueue(string name, Delegate callback, Lane lane) =>
        lane.TryPost(name, callback) || ReportDrop(lane.Capacity);

    private bool ReportDrop(int capacity)
    {
        var dropped = Interlocked.Increment(ref droppedCount);
        if ((dropped & 0xFF) == 1)
        {
            Console.Error.WriteLine(
                ServerText($"Vega game-thread queue is full. dropped={dropped}, capacity={capacity}."));
        }

        return false;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        HookEvents.Terraria.Main.Update -= OnUpdate;
        global::Terraria.Main.OnTickForThirdPartySoftwareOnly -= OnIdleUpdate;
        attached = false;
    }

    private void OnUpdate(global::Terraria.Main instance, HookEvents.Terraria.Main.UpdateEventArgs args)
    {
        RunTick();
    }

    private void OnIdleUpdate()
    {
        if (!global::Terraria.Netplay.HasFullyConnectedClients)
        {
            RunTick();
        }
    }

    internal void RunTick()
    {
        if (!TryCaptureGameThread())
        {
            return;
        }

        Drain();
    }

    private bool TryCaptureGameThread()
    {
        int current = Environment.CurrentManagedThreadId;
        int captured = Volatile.Read(ref gameThreadId);
        if (captured == 0)
            captured = Interlocked.CompareExchange(ref gameThreadId, current, 0);
        if (captured == 0 || captured == current)
        {
            return true;
        }

        if (Interlocked.Exchange(ref threadMismatchReported, 1) == 0)
        {
            Console.Error.WriteLine(
                ServerText($"Vega ignored a Terraria update on unexpected thread {current}; game thread is {captured}."));
        }

        return false;
    }

    private void Drain()
    {
        AssertGameThread();
        if (pending.Items.IsEmpty && control.Items.IsEmpty)
        {
            return;
        }

        long startedAt = Stopwatch.GetTimestamp();
        int steps = DrainReady(startedAt);
        if (DrainEvents.Log.IsEnabled())
            DrainEvents.Log.Drained(steps, Stopwatch.GetTimestamp() - startedAt);
    }

    [EventSource(Name = "Vega-GameThread")]
    private sealed class DrainEvents : EventSource
    {
        internal static readonly DrainEvents Log = new();
        [Event(1, Level = EventLevel.Verbose)]
        public void Drained(int steps, long elapsedTicks) => WriteEvent(1, steps, elapsedTicks);
    }

    private int DrainReady(long startedAt)
    {
        // Capture each lane's ready work once. A yielding step or a newly posted callback
        // must wait for another tick, even when the other lane is empty.
        int ordinaryLeft = Math.Min(maxStepsPerTick, pending.Items.Count);
        if (control.Items.IsEmpty)
        {
            ordinaryStepsUntilControl = 0;
            return DrainOrdinary(ordinaryLeft, startedAt);
        }

        int controlLeft = control.Items.Count;
        int stepsLeft = maxStepsPerTick;
        while (stepsLeft > 0 && (ordinaryLeft > 0 || controlLeft > 0))
        {
            if (controlLeft > 0 && (ordinaryLeft == 0 || ordinaryStepsUntilControl == 0))
            {
                if (Stopwatch.GetTimestamp() - startedAt >= budgetTicks || !control.Items.TryDequeue(out var item)) break;
                try { item.Step(); }
                catch (Exception ex) { ReportFailure(item, ex); }
                control.Complete();
                controlLeft--;
                stepsLeft--;
                ordinaryStepsUntilControl = 3;
                continue;
            }

            int count = Math.Min(ordinaryLeft, stepsLeft);
            if (controlLeft > 0) count = Math.Min(count, ordinaryStepsUntilControl);
            int processed = DrainOrdinary(count, startedAt);
            ordinaryStepsUntilControl = Math.Max(0, ordinaryStepsUntilControl - processed);
            ordinaryLeft -= processed;
            stepsLeft -= processed;
            if (processed < count) break;
        }
        return maxStepsPerTick - stepsLeft;
    }

    private int DrainOrdinary(int count, long startedAt)
    {
        for (int i = 0; i < count; i++)
        {
            if (Stopwatch.GetTimestamp() - startedAt >= budgetTicks || !pending.Items.TryDequeue(out var item)) return i;
            bool completed;
            try { completed = item.Step(); }
            catch (Exception ex) { ReportFailure(item, ex); completed = true; }
            if (completed) pending.Complete();
            else pending.Items.Enqueue(item with { EnqueuedAtMilliseconds = Environment.TickCount });
        }
        return count;
    }

    private static void ReportFailure(WorkItem item, Exception ex) =>
        Console.Error.WriteLine(ServerText($"Vega game-thread work '{NormalizeName(item.Name)}' failed: {ex}"));

    private static string NormalizeName(string name) =>
        string.IsNullOrWhiteSpace(name) ? "unnamed" : name.Trim();
}
