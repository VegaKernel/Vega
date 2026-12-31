using System.Diagnostics.Metrics;

namespace Vega.Sandboxes.Transport;

/// <summary>Bound outbound pipe calls without queuing requests on a slow peer.</summary>
internal sealed class SandboxPipeQuotas : IDisposable
{
    private readonly Meter meter = new("Vega.Sandboxes");
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> queriesByWorld = new(StringComparer.OrdinalIgnoreCase);
    private int queries;
    private int moves;

    // Use a fixed set of labels. No plugin, account or world identifiers in the meter.
    private readonly Dictionary<SandboxPipeOperation, Usage> usage = new()
    {
        [SandboxPipeOperation.Notification] = new("notification"),
        [SandboxPipeOperation.Inspect] = new("inspect"),
        [SandboxPipeOperation.Roster] = new("roster"),
        [SandboxPipeOperation.MovePlayer] = new("move"),
        [SandboxPipeOperation.Arrival] = new("arrival")
    };

    private sealed class Usage(string operation)
    {
        internal readonly KeyValuePair<string, object?> Label = new("operation", operation);
        internal long Active, Busy, Timeouts;
    }

    internal SandboxPipeQuotas()
    {
        meter.CreateObservableGauge<long>("vega.sandbox.ipc.active", () => Sample(static u => u.Active));
        meter.CreateObservableCounter<long>("vega.sandbox.ipc.busy", () => Sample(static u => u.Busy));
        meter.CreateObservableCounter<long>("vega.sandbox.ipc.timeouts", () => Sample(static u => u.Timeouts));
    }

    private Measurement<long>[] Sample(Func<Usage, long> value)
    {
        var result = new Measurement<long>[usage.Count];
        int index = 0;
        lock (gate)
            foreach (var u in usage.Values) result[index++] = new(value(u), u.Label);
        return result;
    }

    internal bool TryBegin(SandboxPipeOperation operation, string target)
    {
        lock (gate)
        {
            var count = usage[operation];
            if (operation is SandboxPipeOperation.MovePlayer or SandboxPipeOperation.Arrival)
            {
                if (moves >= 2) { count.Busy++; return false; }
                moves++;
            }
            else
            {
                int pending = queriesByWorld.GetValueOrDefault(target);
                if (pending >= 3 || queries >= 6) { count.Busy++; return false; }
                queriesByWorld[target] = pending + 1;
                queries++;
            }
            count.Active++;
            return true;
        }
    }

    internal void End(SandboxPipeOperation operation, string target)
    {
        lock (gate)
        {
            usage[operation].Active--;
            if (operation is SandboxPipeOperation.MovePlayer or SandboxPipeOperation.Arrival) moves--;
            else
            {
                queries--;
                if (--queriesByWorld[target] == 0) queriesByWorld.Remove(target);
            }
        }
    }

    internal void TimedOut(SandboxPipeOperation operation)
    {
        lock (gate) usage[operation].Timeouts++;
    }

    public void Dispose() => meter.Dispose();
}
