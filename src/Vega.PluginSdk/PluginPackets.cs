using Vega.Contracts.Networking;

namespace Vega.PluginSdk;

/// <summary>Provides per-player packet counters and lets the plugin register restrictive inbound packet policies.</summary>
public interface IPluginPackets : IInboundPacketRateReader
{
    /// <summary>Called synchronously for inbound frames, including pre-login traffic.
    /// Return false to drop this frame. Registration is removed on plugin retirement.</summary>
    void AllowInbound(Func<InboundPacketRate, bool> allow);
}
