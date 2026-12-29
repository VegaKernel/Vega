using System.Net.Sockets;
using Vega.Contracts.Operations;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Terraria.Networking;

/// <summary>Group peer resets only. A TCP reset alone cannot identify a proxy or a player.</summary>
internal sealed class TcpFaultLog(IOperationsLogger logger) : IDisposable
{
    private readonly Lock gate = new();
    private long nextReport;
    private int beforeData;
    private int afterData;

    public void Report(long generation, string stage, Exception error)
    {
        if (stage is not ("first-receive" or "receive") ||
            error is not SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            logger.Log(OperationsLogLevel.Warning, "network",
                ServerText($"Ordered TCP connection {generation} closed after {stage} failed."), error);
            return;
        }

        lock (gate)
        {
            if (stage == "first-receive") beforeData++;
            else afterData++;
            var now = Environment.TickCount64;
            if (now < nextReport) return;
            nextReport = now + 60_000;
            Flush();
        }
    }

    private void Flush()
    {
        if (beforeData == 0 && afterData == 0) return;
        logger.Log(OperationsLogLevel.Information, "network",
            ServerText($"TCP resets by peer since last report: before first data {beforeData}, after data {afterData}."));
        beforeData = afterData = 0;
    }

    public void Dispose()
    {
        lock (gate) Flush();
    }
}
