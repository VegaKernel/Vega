using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Vega.Terraria.Networking;

internal static class NetworkDeliveryMetrics
{
    private static readonly Meter Meter = new("Vega.Network");
    internal static readonly Counter<long> InventoryRejected = Meter.CreateCounter<long>("vega.inventory.rejected");
    internal static readonly Counter<long> InventoryResync = Meter.CreateCounter<long>("vega.inventory.resync");
    internal static readonly Counter<long> Coalesced = Meter.CreateCounter<long>("vega.inventory.coalesced");
    internal static readonly Counter<long> DistantCoalesced = Meter.CreateCounter<long>("vega.distant.coalesced");
    internal static readonly Counter<long> CharacterRetries = Meter.CreateCounter<long>("vega.ssc.retries");
    internal static readonly Counter<long> LifeCorrections = Meter.CreateCounter<long>("vega.hp.corrections");
    private static readonly Histogram<double> WriteAge = Meter.CreateHistogram<double>("vega.send.queue_to_write", "ms");

    internal static void RecordWrite(long ticks) => WriteAge.Record(1000d * ticks / Stopwatch.Frequency);
}
