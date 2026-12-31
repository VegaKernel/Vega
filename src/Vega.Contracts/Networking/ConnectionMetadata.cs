namespace Vega.Contracts.Networking;

public enum ClientPlatformKind
{
    Unknown,
    Mobile,
    Stadia,
    Xbox,
    PlayStation,
    Editor,
    Switch,
    Pc,
    Unrecognized,
    GameCenter
}

public readonly record struct ClientPlatformInfo(
    ClientPlatformKind Kind,
    byte? ReportedCode = null)
{
    public static ClientPlatformInfo Unknown { get; } = new(ClientPlatformKind.Unknown);
}

public enum ConnectionForwardingProvenance
{
    Direct,
    TrustedForwarder,
    UntrustedForwardingMetadata
}

public enum ConnectionLoginPhase
{
    Connected,
    ProtocolAccepted,
    WorldRequested,
    SendingWorld,
    FullyConnected
}

public sealed record ConnectionMetadataSnapshot(
    ConnectionId ConnectionId,
    string? TransportEndpoint,
    string? EffectiveEndpoint,
    ConnectionForwardingProvenance ForwardingProvenance,
    ClientPlatformInfo Platform,
    string? ClientUuid,
    ConnectionLoginPhase LoginPhase)
{
    /// <summary>
    /// Server-authenticated account identity carried by a consumed sandbox transfer admission.
    /// Never populated from client-provided metadata.
    /// </summary>
    public string? TrustedTransferAccountId { get; init; }
    // Correlates the consumed Dimensions admission with this exact native connection.
    internal Guid? TransferId { get; init; }
}
