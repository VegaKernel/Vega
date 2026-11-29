namespace Vega.Contracts.Networking;

/// <summary>Attempts in this connection's current fixed one-second window, including the current frame when delivered to a policy.</summary>
public readonly record struct InboundPacketRate(ConnectionId Connection, byte PacketId, int TypeCount, int TotalCount);

/// <summary>Metadata of the current inbound attempt, including the payload size after the message ID.
/// The connection slot may be reused. This value contains no credentials or receive-buffer references.</summary>
public readonly record struct InboundPacketFrame(InboundPacketRate Rate, int PayloadLength);

public interface IInboundPacketRateReader
{
    /// <summary>Returns null for an unoccupied slot. Counts are zero after an idle second.</summary>
    InboundPacketRate? Read(ConnectionId connection, byte packetId);
}
