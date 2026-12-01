namespace Vega.Contracts.Networking;

/// <summary>Attempts in this connection's current fixed one-second window, including the current frame when delivered to a policy.</summary>
public readonly record struct InboundPacketRate(ConnectionId Connection, byte PacketId, int TypeCount, int TotalCount)
{
    /// <summary>Process-local connection generation; changes when the native slot is activated with a new connection.</summary>
    public long ConnectionGeneration { get; init; }
    /// <summary>Monotonic sample time in units of IInboundPacketRateReader.TimestampFrequency.</summary>
    public long Timestamp { get; init; }
}

/// <summary>Metadata of the current inbound attempt, including the payload size after the message ID.
/// The connection slot may be reused. This value contains no credentials or receive-buffer references.</summary>
public readonly record struct InboundPacketFrame(InboundPacketRate Rate, int PayloadLength);

public interface IInboundPacketRateReader
{
    /// <summary>Number of monotonic timestamp units per second.</summary>
    long TimestampFrequency { get; }
    /// <summary>Returns null for an unoccupied slot. Counts are zero after an idle second.</summary>
    InboundPacketRate? Read(ConnectionId connection, byte packetId);
}
