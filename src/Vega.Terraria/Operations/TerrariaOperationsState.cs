using static Vega.Contracts.Localization.VegaText;
using TerrariaRuntime;
using Vega.Contracts.Operations;

namespace Vega.Terraria.Operations;

/// <summary>
/// Samples Terraria-owned state on the game thread and publishes one immutable operations snapshot.
/// </summary>
public sealed class TerrariaOperationsState : IServerRuntimeStateReader, IDisposable
{
    private readonly TickRateMonitor tickRateMonitor;
    private ServerRuntimeStateSnapshot snapshot = new(
        null,
        0,
        0,
        false,
        0,
        DateTimeOffset.UtcNow);
    private bool attached;
    private int resetRequested;
    private int alertsEnabled;
    private long lastAlert;
    public event Action<double>? LowTickRate;
    public void RequestTickRateReset() => Interlocked.Exchange(ref resetRequested, 1);
    public bool ToggleTickRateAlerts()
    {
        int previous;
        do { previous = Volatile.Read(ref alertsEnabled); }
        while (Interlocked.CompareExchange(ref alertsEnabled, 1 - previous, previous) != previous);
        return previous == 0;
    }

    public TerrariaOperationsState()
        : this(new TickRateMonitor())
    {
    }

    internal TerrariaOperationsState(TickRateMonitor tickRateMonitor)
    {
        this.tickRateMonitor = tickRateMonitor ?? throw new ArgumentNullException(nameof(tickRateMonitor));
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        tickRateMonitor.Reset();
        HookEvents.Terraria.Main.Update += OnGameUpdate;
        global::Terraria.Main.OnTickForThirdPartySoftwareOnly += OnIdleGameUpdate;
        Hooks.Main.DedicatedTickCompleted += tickRateMonitor.RecordCompletedTick;
        attached = true;
    }

    public ServerRuntimeStateSnapshot Read() => Volatile.Read(ref snapshot);

    internal void ResetTickRateStatistics() => tickRateMonitor.Reset();

    public void Dispose()
    {
        if (attached)
        {
            HookEvents.Terraria.Main.Update -= OnGameUpdate;
            global::Terraria.Main.OnTickForThirdPartySoftwareOnly -= OnIdleGameUpdate;
            Hooks.Main.DedicatedTickCompleted -= tickRateMonitor.RecordCompletedTick;
            attached = false;
        }
    }

    private void OnGameUpdate(
        global::Terraria.Main instance,
        HookEvents.Terraria.Main.UpdateEventArgs args) => Sample();

    private void OnIdleGameUpdate()
    {
        // Dedicated Terraria skips Main.Update while no client is fully connected.
        // Its third-party tick is the only callback that still runs once per server frame.
        if (!global::Terraria.Netplay.HasFullyConnectedClients)
        {
            Sample();
        }
    }

    private void Sample()
    {
        try
        {
            if (Interlocked.Exchange(ref resetRequested, 0) != 0) tickRateMonitor.Reset();
            TickRateStatisticsSnapshot tickRate = tickRateMonitor.RecordTick();
            if (Volatile.Read(ref alertsEnabled) != 0 && tickRate.SampleCount > 0 && tickRate.Current < 15 &&
                !ReferenceEquals(Read().TickRate, tickRate) && Environment.TickCount64 - lastAlert >= 5000)
            {
                lastAlert = Environment.TickCount64;
                LowTickRate?.Invoke(tickRate.Current);
            }

            PublishIfChanged(
                string.IsNullOrWhiteSpace(global::Terraria.Main.worldName)
                    ? null
                    : global::Terraria.Main.worldName,
                global::Terraria.Main.maxNetPlayers,
                global::Terraria.Netplay.ListenPort,
                !global::Terraria.Main.gameMenu,
                tickRate);
        }
        catch (Exception ex)
        {
            // Telemetry is never allowed to tear down Terraria's update loop.
            Console.Error.WriteLine(ServerText($"Vega operations sampling failed: {ex}"));
        }
    }

    internal void PublishIfChanged(string? worldName, int maxPlayers, int port, bool worldReady, TickRateStatisticsSnapshot tickRate)
    {
        // The monitor publishes a fresh statistics record at its one-second sample boundary.
        // Preserve immediate readiness/endpoint changes without producing 60 identical records/sec.
        var previous = Read();
        if (ReferenceEquals(previous.TickRate, tickRate) && previous.WorldName == worldName &&
            previous.MaximumPlayers == maxPlayers && previous.ListenerPort == port && previous.IsWorldReady == worldReady) return;

        Volatile.Write(ref snapshot, new ServerRuntimeStateSnapshot(worldName, maxPlayers, port, worldReady,
            tickRate.Current, DateTimeOffset.UtcNow) { TickRate = tickRate });
    }
}
