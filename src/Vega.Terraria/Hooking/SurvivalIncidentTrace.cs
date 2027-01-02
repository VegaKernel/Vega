using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Terraria.Networking;
using Game = global::Terraria.Main;

namespace Vega.Terraria.Hooking;

// Temporary investigation of simultaneous disconnects during boss fights (Survival #18).
// An absolute deadline keeps a scheduled restart from renewing the capture.
internal sealed class SurvivalIncidentTrace : IDisposable
{
    private readonly NativeTcpTransportHost transport;
    private readonly IOperationsLogger logger;
    private readonly DateTime until;
    private readonly Timer timer;
    private long lastTick, nextSample, nextReport, nextStallReport;
    private int online, previous, boss, kills, closed, kicks, stopped, sampling;

    internal static SurvivalIncidentTrace? Start(NativeTcpTransportHost transport, IOperationsLogger logger)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "config", "survival-incident.trace");
        if (!File.Exists(path)) return null;
        var now = DateTime.UtcNow;
        var start = File.GetLastWriteTimeUtc(path);
        return start <= now && now - start < TimeSpan.FromHours(48)
            ? new(transport, logger, start.AddHours(48)) : null;
    }

    private SurvivalIncidentTrace(NativeTcpTransportHost transport, IOperationsLogger logger, DateTime until)
    {
        this.transport = transport;
        this.logger = logger;
        this.until = until;
        timer = new Timer(Sample, null, 1000, 1000);
        Hooks.Main.DedicatedTickCompleted += Tick;
        Hooks.NPC.Killed += Killed;
        Hooks.Netplay.ServerConnectionClosed += Closed;
        Hooks.NetMessage.SendData += Sending;
        logger.Log(OperationsLogLevel.Information, "survival-incident", $"start pid={Environment.ProcessId} until={until:O}");
    }

    private void Tick(TimeSpan elapsed)
    {
        long now = Environment.TickCount64;
        Volatile.Write(ref lastTick, now);
        if (now < nextSample) return;
        nextSample = now + 500;
        int count = 0;
        for (int i = 0; i < Game.maxPlayers; i++)
            if (Game.player[i] is { active: true } && NativeGameplayReadinessHooks.IsFullyConnected(i)) count++;
        Volatile.Write(ref online, count);
    }

    private void Killed(object? sender, Hooks.NPC.KilledEventArgs args)
    {
        if (!args.Npc.boss) return;
        Volatile.Write(ref boss, args.Npc.type);
        Interlocked.Increment(ref kills);
    }

    private void Closed(int slot, global::Terraria.Net.Sockets.ISocket socket) => Interlocked.Increment(ref closed);

    private void Sending(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (args.MsgType == 2 && args.Event == HookEvent.Before &&
            NativeGameplayReadinessHooks.IsFullyConnected(args.RemoteClient)) Interlocked.Increment(ref kicks);
    }

    private void Sample(object? state)
    {
        if (Volatile.Read(ref stopped) != 0 || Interlocked.Exchange(ref sampling, 1) != 0) return;
        try
        {
            if (DateTime.UtcNow >= until) { Dispose(); return; }
            long now = Environment.TickCount64, tick = Volatile.Read(ref lastTick);
            if (tick == 0) return;
            int current = Volatile.Read(ref online), prior = previous;
            previous = current;
            bool stalled = now - tick >= 2000;
            if (now < nextReport && Volatile.Read(ref kills) == 0 && prior - current < 2 &&
                Volatile.Read(ref kicks) < 2 && (!stalled || now < nextStallReport)) return;
            if (stalled) nextStallReport = now + 15000;
            var (entries, bytes) = transport.Retained;
            logger.Log(OperationsLogLevel.Information, "survival-incident",
                $"pid={Environment.ProcessId} online={current} previous={prior} closed={Interlocked.Exchange(ref closed, 0)} " +
                $"kicks={Interlocked.Exchange(ref kicks, 0)} last_boss={Volatile.Read(ref boss)} kills={Interlocked.Exchange(ref kills, 0)} " +
                $"tick_age_ms={now - tick} queue={entries} bytes={bytes} heap_mb={GC.GetTotalMemory(false) >> 20}");
            nextReport = now + 60000;
        }
        catch (Exception) { Dispose(); } // An optional trace must never terminate the server.
        finally { Volatile.Write(ref sampling, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        timer.Dispose();
        Hooks.Main.DedicatedTickCompleted -= Tick;
        Hooks.NPC.Killed -= Killed;
        Hooks.Netplay.ServerConnectionClosed -= Closed;
        Hooks.NetMessage.SendData -= Sending;
    }
}
