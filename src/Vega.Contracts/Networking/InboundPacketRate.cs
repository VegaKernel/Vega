namespace Vega.Contracts.Networking;

/// <summary>Attempts in this connection's current fixed one-second window, including the current frame when delivered to a policy.</summary>
public readonly record struct InboundPacketRate(ConnectionId Connection, byte PacketId, int TypeCount, int TotalCount)
{
    /// <summary>Process-local connection generation; changes when the native slot is activated with a new connection.</summary>
    public long ConnectionGeneration { get; init; }
    /// <summary>Monotonic sample time in units of IInboundPacketRateReader.TimestampFrequency.</summary>
    public long Timestamp { get; init; }
    /// <summary>True only when this inbound attempt occurred after the native world handshake. Counter reads do not infer a login phase.</summary>
    public bool IsInWorld { get; init; }
}

/// <summary>Metadata of the current inbound attempt, including the payload size after the message ID.
/// The connection slot may be reused. This value contains no credentials or receive-buffer references.</summary>
public readonly record struct InboundPacketFrame(InboundPacketRate Rate, int PayloadLength)
{
    /// <summary>The frame carries the native teleport acknowledgement operation, not a teleport request.</summary>
    public bool IsTeleportAcknowledgement { get; init; }
    /// <summary>The world item slot of a parsed ItemDrop, including the new-drop sentinel. Never an inventory slot.</summary>
    public short? ItemIndex { get; init; }
    /// <summary>The current world item owner is releasing an established reservation or confirming a pickup.
    /// A game-thread rate-limit hint only. Native checks still apply.</summary>
    public bool IsWorldItemAcknowledgement { get; init; }
    /// <summary>The frame selects the text module. The message, command and credentials are never exposed.</summary>
    public bool IsChatModule { get; init; }
    /// <summary>A single tile or wall update matches a purification near a player holding a sprayer.
    /// This is a rate-limit hint only. Build permissions and content restrictions still apply.</summary>
    public bool IsPurification { get; init; }
}

/// <summary>A native world broadcast, or a player join/leave announcement when no wire ID is present.
/// Direct sends, console output and transport handshakes are not part of this policy.</summary>
public readonly record struct WorldBroadcast(byte? PacketId)
{
    /// <summary>True for a native player join or leave announcement.</summary>
    public bool IsPlayerAnnouncement => PacketId is null;
}

public interface IInboundPacketRateReader
{
    /// <summary>Number of monotonic timestamp units per second.</summary>
    long TimestampFrequency { get; }
    /// <summary>Returns null for an unoccupied slot. Counts are zero after an idle second.</summary>
    InboundPacketRate? Read(ConnectionId connection, byte packetId);
}
