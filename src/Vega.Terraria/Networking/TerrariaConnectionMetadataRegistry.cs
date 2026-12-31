using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using System.Collections.Concurrent;
using System.Net;

namespace Vega.Terraria.Networking;

public sealed class TerrariaConnectionMetadataRegistry
{

    private readonly Lock sync = new();
    private readonly ConcurrentDictionary<int, MutableMetadata> connections = new();
    private HashSet<IPAddress> trustedDimensionsPeers = [];
    private sealed record AdmissionPolicy(ISandboxTransferAdmissionService? Service, WorldId World, bool Required);
    private AdmissionPolicy admission = new(null, WorldId.Primary, false);

    public void ConfigureDimensions(IEnumerable<string> trustedPeers)
    {
        ArgumentNullException.ThrowIfNull(trustedPeers);
        var parsed = new HashSet<IPAddress>();
        foreach (string value in trustedPeers)
        {
            if (!IPAddress.TryParse(value, out IPAddress? address) || address.IsIPv6Multicast)
            {
                throw new InvalidDataException(GetText($"Dimensions trusted proxy '{value}' is not a valid IP address."));
            }

            parsed.Add(address.MapToIPv6());
        }

        lock (sync)
        {
            Volatile.Write(ref trustedDimensionsPeers, parsed);
        }
    }

    public void ConfigureSandboxAdmission(
        ISandboxTransferAdmissionService? admission,
        WorldId receivingWorldId,
        bool required)
    {
        lock (sync)
        {
            this.admission = new(admission, receivingWorldId, required);
        }
    }

    // This entry point is reachable only from the authenticated interprocess
    // transport after the durable transfer is consumed and the exact target slot is reserved.
    internal void BeginDirectHandoff(int slot, string expectedUuid, string accountId, ClientPlatformInfo platform)
    {
        if (!ClientUuidToken.IsValid(expectedUuid) || string.IsNullOrWhiteSpace(accountId))
            throw new ArgumentException("Invalid direct transfer identity.");
        lock (sync)
            connections[slot] = new MutableMetadata
            {
                ExpectedDirectUuid = expectedUuid,
                TrustedTransferAccountId = accountId,
                Platform = platform
            };
    }

    internal bool DirectIdentityConfirmed(int slot) => connections.TryGetValue(slot, out var metadata) &&
        metadata.ExpectedDirectUuid is { } uuid && string.Equals(metadata.ClientUuid, uuid, StringComparison.Ordinal);
    public PacketProcessingDecision ObserveInbound(
        byte rawPacketId,
        ReadOnlySpan<byte> payload,
        int senderSlot,
        TerrariaConnectionState connectionState) =>
        ObserveInboundDetailed(rawPacketId, payload, senderSlot, connectionState, null).Decision;

    public ConnectionMetadataObservation ObserveInboundDetailed(
        byte rawPacketId,
        ReadOnlySpan<byte> payload,
        int senderSlot,
        TerrariaConnectionState connectionState,
        string? transportEndpoint)
    {
        if (rawPacketId == (byte)PacketTypes.ConnectRequest)
        {
            lock (sync)
            {
                connections.TryRemove(senderSlot, out _);
            }

            return new ConnectionMetadataObservation(Allow(), false);
        }

        if (rawPacketId == (byte)PacketTypes.Placeholder)
        {
            return ObserveDimensions(payload, senderSlot, connectionState, transportEndpoint);
        }

        if (rawPacketId is not ((byte)PacketTypes.ClientUUID) and not ((byte)PacketTypes.PlayerPlatformInfo))
        {
            return new ConnectionMetadataObservation(Allow(), false);
        }

        PacketView packet = PacketView.FromPayload(rawPacketId, payload);

        MutableMetadata metadata;
        AdmissionPolicy policy;
        string endpoint, uuid;
        lock (sync)
        {
            if (!connections.TryGetValue(senderSlot, out metadata!))
            {
                metadata = new MutableMetadata();
                connections[senderSlot] = metadata;
            }

            PacketProcessingDecision decision = packet.PacketType == PacketTypes.ClientUUID
                ? ObserveUuid(packet, connectionState, metadata)
                : ObservePlatform(packet, senderSlot, connectionState, metadata);
            if (metadata.ExpectedDirectUuid is { } expectedUuid && packet.PacketType == PacketTypes.ClientUUID)
            {
                if (decision.Kind != PacketDecisionKind.Allow || !string.Equals(expectedUuid, metadata.ClientUuid, StringComparison.Ordinal))
                    return new(Reject("sandbox.transfer.identity_invalid"), false);
                metadata.Published = null;
                return new(Allow(), false);
            }
            policy = admission;
            if (decision.Kind != PacketDecisionKind.Allow || packet.PacketType != PacketTypes.ClientUUID || policy.Service is null ||
                !policy.Required && metadata.ForwardingProvenance != ConnectionForwardingProvenance.TrustedForwarder)
                return new(decision, false);
            if (string.IsNullOrWhiteSpace(metadata.EffectiveEndpoint) || string.IsNullOrWhiteSpace(metadata.ClientUuid))
                return new(policy.Required ? Reject("sandbox.transfer.admission_required") : Allow(), false);

            endpoint = metadata.EffectiveEndpoint;
            uuid = metadata.ClientUuid;
            metadata.AdmissionBlocked = true;
        }

        // The file rendezvous and SSC transaction can wait for another process. Only this
        // handshake waits. Remove/ConnectRequest replace the slot's metadata object on reuse.
        SandboxTransferAdmissionResult result;
        try { result = policy.Service.Consume(policy.World, endpoint, uuid, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            result = new(false, ErrorCode: "sandbox.ssc.store_unavailable");
        }

        lock (sync)
        {
            if (!connections.TryGetValue(senderSlot, out var current) || !ReferenceEquals(current, metadata))
                return new(Allow(), true); // Drop the retired packet without attributing a rejection to the new connection.
            if (!ReferenceEquals(policy, admission))
                return new(Reject("sandbox.transfer.admission_rejected"), false);
            if (!result.Accepted && (policy.Required || result.ErrorCode != "sandbox.transfer.admission_required"))
                return new(Reject(result.ErrorCode ?? "sandbox.transfer.admission_rejected"), false);
            metadata.TrustedTransferAccountId = result.Ticket?.AccountId;
            metadata.TransferId = result.Ticket?.TicketId;
            metadata.Published = null;
            metadata.AdmissionBlocked = false;
            return new(Allow(), false);
        }
    }

    public ConnectionMetadataSnapshot Snapshot(
        int slot,
        string? transportEndpoint,
        TerrariaConnectionState state)
    {
        ConnectionLoginPhase phase = ToLoginPhase(state);
        // A fast reader only sees a complete immutable snapshot. Remove/ConnectRequest retire the
        // slot entry, and metadata writers invalidate Published under the handshake lock.
        if (connections.TryGetValue(slot, out var entry) && entry.Published is { } cached &&
            cached.TransportEndpoint == transportEndpoint && cached.LoginPhase == phase)
            return cached;

        lock (sync)
        {
            if (!connections.TryGetValue(slot, out var metadata) && (uint)slot < byte.MaxValue)
            {
                // Native slots can be active before any optional client metadata is received.
                metadata = new MutableMetadata();
                connections[slot] = metadata;
            }
            if (metadata?.Published is { } published && published.TransportEndpoint == transportEndpoint && published.LoginPhase == phase)
                return published;

            var snapshot = new ConnectionMetadataSnapshot(
                new ConnectionId(slot),
                transportEndpoint,
                metadata?.EffectiveEndpoint ?? transportEndpoint,
                metadata?.ForwardingProvenance ?? ConnectionForwardingProvenance.Direct,
                metadata?.Platform ?? ClientPlatformInfo.Unknown,
                metadata?.ClientUuid,
                phase)
            {
                TrustedTransferAccountId = metadata?.TrustedTransferAccountId,
                TransferId = metadata?.TransferId
            };
            if (metadata is not null) metadata.Published = snapshot;
            return snapshot;
        }
    }

    // An address from the forwarding packet is never proof of a trusted transport.
    internal bool IsDimensionsTransport(string? endpoint) =>
        TryGetAddress(endpoint, out var peer) && peer is not null && Volatile.Read(ref trustedDimensionsPeers).Contains(peer.MapToIPv6());

    internal bool CanRedirectToDimension(int slot, string? endpoint)
    {
        lock (sync)
            return connections.TryGetValue(slot, out var metadata) &&
                metadata.ForwardingProvenance == ConnectionForwardingProvenance.TrustedForwarder &&
                !string.IsNullOrEmpty(metadata.EffectiveEndpoint) &&
                IsDimensionsTransport(endpoint);
    }

    private ConnectionMetadataObservation ObserveDimensions(
        ReadOnlySpan<byte> payload,
        int senderSlot,
        TerrariaConnectionState connectionState,
        string? transportEndpoint)
    {
        lock (sync)
        {
            if (trustedDimensionsPeers.Count == 0)
            {
                return new ConnectionMetadataObservation(Allow(), false);
            }

            if (!IsDimensionsTransport(transportEndpoint))
            {
                return new ConnectionMetadataObservation(
                    Reject("connection_metadata.dimensions_untrusted_peer"),
                    true);
            }

            try
            {
                PacketView packet = PacketView.FromPayload(PacketTypes.Placeholder, payload);
                PacketReader reader = packet.CreatePayloadReader();
                short joinType = reader.ReadInt16();
                if (joinType != 0)
                {
                    return new ConnectionMetadataObservation(Allow(), true);
                }

                // Dimensions sends the address immediately after ContinueConnecting, before the client UUID.
                if (connectionState != TerrariaConnectionState.ProtocolAccepted)
                    return new(Reject("connection_metadata.dimensions_wrong_phase"), true);
                if (payload.Length > sizeof(short) + 1 + 64)
                    return new(Reject("connection_metadata.dimensions_invalid_address"), true);

                string forwarded = reader.ReadStringUtf8();
                reader.EnsureEnd();
                if (!IPAddress.TryParse(forwarded, out IPAddress? effective) ||
                    effective.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && forwarded != effective.ToString())
                {
                    return new ConnectionMetadataObservation(
                        Reject("connection_metadata.dimensions_invalid_address"),
                        true);
                }

                if (effective.IsIPv4MappedToIPv6) effective = effective.MapToIPv4();
                if (effective.Equals(IPAddress.Any) || effective.Equals(IPAddress.IPv6Any) ||
                    effective.Equals(IPAddress.Broadcast) || effective.IsIPv6Multicast ||
                    effective.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && effective.GetAddressBytes()[0] is >= 224 and <= 239)
                    return new(Reject("connection_metadata.dimensions_invalid_address"), true);

                if (!connections.TryGetValue(senderSlot, out MutableMetadata? metadata))
                {
                    metadata = new MutableMetadata();
                    connections[senderSlot] = metadata;
                }

                string address = effective.ToString();
                if ((metadata.ClientUuid is not null || metadata.EffectiveEndpoint is not null) && metadata.EffectiveEndpoint != address)
                    return new(Reject("connection_metadata.dimensions_invalid_address"), true);
                if (metadata.EffectiveEndpoint != address || metadata.ForwardingProvenance != ConnectionForwardingProvenance.TrustedForwarder)
                    metadata.Published = null;
                metadata.EffectiveEndpoint = address;
                metadata.ForwardingProvenance = ConnectionForwardingProvenance.TrustedForwarder;
                return new ConnectionMetadataObservation(Allow(), true);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
            {
                return new ConnectionMetadataObservation(
                    Reject("connection_metadata.dimensions_malformed"),
                    true);
            }
        }
    }

    private static bool TryGetAddress(string? endpoint, out IPAddress? address)
    {
        if (IPAddress.TryParse(endpoint, out address))
        {
            return true;
        }

        if (endpoint is not null && IPEndPoint.TryParse(endpoint, out IPEndPoint? parsed))
        {
            address = parsed.Address;
            return true;
        }

        address = null;
        return false;
    }

    public void Remove(int slot)
    {
        lock (sync)
        {
            connections.TryRemove(slot, out _);
        }
    }

    /// <summary>World transfer must be admitted before any world data is sent.</summary>
    public PacketProcessingDecision ValidateWorldAdmission(int slot)
    {
        lock (sync)
        {
            connections.TryGetValue(slot, out var metadata);
            return metadata?.AdmissionBlocked == true || metadata?.ExpectedDirectUuid is { } directUuid && metadata.ClientUuid != directUuid || admission.Required && string.IsNullOrWhiteSpace(metadata?.TrustedTransferAccountId)
                ? Reject("sandbox.transfer.admission_required") : Allow();
        }
    }

    private static PacketProcessingDecision ObserveUuid(
        PacketView packet,
        TerrariaConnectionState state,
        MutableMetadata metadata)
    {
        if (state != TerrariaConnectionState.ProtocolAccepted || metadata.ClientUuid is not null)
        {
            return Reject("connection_metadata.uuid_wrong_phase");
        }

        try
        {
            PacketReader reader = packet.CreatePayloadReader();
            string value = reader.ReadStringUtf8();
            reader.EnsureEnd();
            if (!ClientUuidToken.IsValid(value))
            {
                return Reject("connection_metadata.uuid_invalid");
            }

            // Terraria persists ClientUUID as an opaque string. Preserve the exact token so
            // reconnect, transfer-ticket and moderation comparisons use vanilla semantics.
            metadata.ClientUuid = value;
            metadata.Published = null;
            return Allow();
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException)
        {
            return Reject("connection_metadata.uuid_invalid");
        }
    }

    private static PacketProcessingDecision ObservePlatform(
        PacketView packet,
        int senderSlot,
        TerrariaConnectionState state,
        MutableMetadata metadata)
    {
        if (state < TerrariaConnectionState.ProtocolAccepted)
            return Reject("connection_metadata.platform_invalid");
        try
        {
            // Protocol 329 sends slot/platform, length-prefixed user ID, optional Nintendo name and host flag.
            // The retired two-byte mobile extension is not valid vanilla metadata in this protocol.
            var view = new PlayerPlatformInfoView(packet);
            if (view.PlayerSlot != senderSlot)
                return new PacketProcessingDecision(PacketDecisionKind.Violation, "connection_metadata.platform_sender_mismatch");
            var platform = new ClientPlatformInfo(ToPlatform(view.Platform), (byte)view.Platform);
            if (metadata.Platform.ReportedCode.HasValue && metadata.Platform != platform)
                return Reject("connection_metadata.platform_changed");
            // Account strings and host flag are client-reported, not an authentication source.
            if (metadata.Platform != platform) metadata.Published = null;
            metadata.Platform = platform;
            return Allow();
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or ArgumentException)
        {
            return Reject("connection_metadata.platform_invalid");
        }
    }

    private static ClientPlatformKind ToPlatform(PlayerPlatform value) => value switch
    {
        PlayerPlatform.None => ClientPlatformKind.Unknown,
        PlayerPlatform.Stadia => ClientPlatformKind.Stadia,
        PlayerPlatform.Xbox => ClientPlatformKind.Xbox,
        PlayerPlatform.PlayStation => ClientPlatformKind.PlayStation,
        PlayerPlatform.Editor => ClientPlatformKind.Editor,
        PlayerPlatform.Nintendo => ClientPlatformKind.Switch,
        PlayerPlatform.Steam => ClientPlatformKind.Pc,
        PlayerPlatform.GameCenter => ClientPlatformKind.GameCenter,
        _ => ClientPlatformKind.Unrecognized
    };

    private static ConnectionLoginPhase ToLoginPhase(TerrariaConnectionState state) => state switch
    {
        >= TerrariaConnectionState.FullyConnected => ConnectionLoginPhase.FullyConnected,
        >= TerrariaConnectionState.SendingWorld => ConnectionLoginPhase.SendingWorld,
        >= TerrariaConnectionState.WorldRequested => ConnectionLoginPhase.WorldRequested,
        >= TerrariaConnectionState.ProtocolAccepted => ConnectionLoginPhase.ProtocolAccepted,
        _ => ConnectionLoginPhase.Connected
    };

    private static PacketProcessingDecision Allow() => PacketProcessingDecision.Allow;

    private static PacketProcessingDecision Reject(string reason) =>
        new(PacketDecisionKind.Reject, reason);

    private sealed class MutableMetadata
    {
        public volatile ConnectionMetadataSnapshot? Published;
        public ClientPlatformInfo Platform { get; set; } = ClientPlatformInfo.Unknown;

        public string? ClientUuid { get; set; }
        public string? EffectiveEndpoint { get; set; }
        public ConnectionForwardingProvenance ForwardingProvenance { get; set; } = ConnectionForwardingProvenance.Direct;
        public string? TrustedTransferAccountId { get; set; }
        public Guid? TransferId { get; set; }
        public string? ExpectedDirectUuid { get; set; }
        public bool AdmissionBlocked { get; set; }
    }
}

public readonly record struct ConnectionMetadataObservation(
    PacketProcessingDecision Decision,
    bool Consumed);
