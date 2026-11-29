using Vega.Contracts.Networking;

namespace Vega.PluginSdk;

/// <summary>Provides per-player packet counters and lets the plugin register restrictive inbound packet policies.</summary>
public interface IPluginPackets : IInboundPacketRateReader
{
    /// <summary>Called synchronously for inbound frames, including pre-login traffic.
    /// Return false to drop this frame. Registration is removed on plugin retirement.</summary>
    void AllowInbound(Func<InboundPacketRate, bool> allow);

    /// <summary>Registers a synchronous filter for one wire message ID in this world, including pre-login attempts.
    /// Return false to drop the frame. Returning true continues normal validation. Calls can overlap across connections.
    /// Keep the callback short and free of blocking I/O. The host removes it when the plugin retires.</summary>
    void AllowInbound(byte packetId, Func<InboundPacketFrame, bool> allow);
}
