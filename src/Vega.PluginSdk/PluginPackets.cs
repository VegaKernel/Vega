using Vega.Contracts.Networking;

namespace Vega.PluginSdk;

/// <summary>Provides per-player packet counters and lets the plugin register restrictive inbound packet policies.</summary>
public interface IPluginPackets : IInboundPacketRateReader
{
    /// <summary>Resolves a single protocol name such as PlayerUpdate or PlayerSlot, ignoring case.
    /// Use this when loading a configuration. Numeric strings and unknown names are rejected.</summary>
    bool TryGetId(string? name, out byte packetId);

    /// <summary>Returns the protocol name for a known wire ID, or null for an unknown ID or a retired plugin.</summary>
    string? GetName(byte packetId);

    /// <summary>Called synchronously for inbound frames, including pre-login traffic.
    /// Return false to drop this frame. Registration is removed on plugin retirement.</summary>
    void AllowInbound(Func<InboundPacketRate, bool> allow);

    /// <summary>Registers a synchronous filter for one wire message ID in this world, including pre-login attempts.
    /// Return false to drop the frame. Returning true continues normal validation. Calls can overlap across connections.
    /// Keep the callback short and free of blocking I/O. The host removes it when the plugin retires.</summary>
    void AllowInbound(byte packetId, Func<InboundPacketFrame, bool> allow);

    /// <summary>Restrict native broadcasts in the current world. False suppresses a world-wide SendData
    /// or the chat copy of a native join/leave announcement. Direct replies and transport messages are excluded.
    /// Keep the predicate short and thread-safe. Automatically detached on plugin unload.</summary>
    void AllowBroadcast(Func<WorldBroadcast, bool> allow);
}
