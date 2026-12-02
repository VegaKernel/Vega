using System.Text;
using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Hooking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class ConnectionMetadataRegistryTests
{
    [Test]
    public void DirectTransferIdentityRequiresExactUuidAndRetiresWithSlot()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.BeginDirectHandoff(3, "exact-uuid", "42", ClientPlatformInfo.Unknown);
        Assert.That(registry.ValidateWorldAdmission(3).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("other-uuid"), 3,
            TerrariaConnectionState.ProtocolAccepted).Kind, Is.EqualTo(PacketDecisionKind.Reject));
        registry.Remove(3);
        registry.BeginDirectHandoff(3, "exact-uuid", "42", ClientPlatformInfo.Unknown);
        Assert.That(registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("exact-uuid"), 3,
            TerrariaConnectionState.ProtocolAccepted).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(registry.ValidateWorldAdmission(3).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(registry.Snapshot(3, "127.0.0.1", TerrariaConnectionState.FullyConnected).TrustedTransferAccountId, Is.EqualTo("42"));
        registry.Remove(3);
        Assert.That(registry.Snapshot(3, "127.0.0.1", TerrariaConnectionState.FullyConnected).TrustedTransferAccountId, Is.Null);
    }

    [Test]
    public void PacketCodecProtocolMatchesPinnedNativeRuntime() =>
        Assert.That(ConnectRequest.CurrentProtocol, Is.EqualTo(global::Terraria.Main.curRelease));

    [Test]
    public void NativePlatformMetadataUsesCurrentTypedSchema()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        var payload = new PlayerPlatformInfo { PlayerSlot = 3, Platform = PlayerPlatform.Nintendo,
            PlatformUserId = "user", PlatformName = "name", IsHost = true }.ToPayloadArray();
        Assert.That(registry.ObserveInbound((byte)PacketTypes.PlayerPlatformInfo, payload, 3,
            TerrariaConnectionState.SendingWorld).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.FullyConnected).Platform.Kind,
            Is.EqualTo(ClientPlatformKind.Switch));
        Assert.That(registry.ObserveInbound((byte)PacketTypes.PlayerPlatformInfo, [3, 5], 3,
            TerrariaConnectionState.SendingWorld).Kind, Is.EqualTo(PacketDecisionKind.Reject));
    }
    [Test]
    public void NativeSocketLifecycleClearsOnlyTheMatchingConnectionGeneration()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        using var hooks = new NativeConnectionLifecycleHooks(registry);
        var first = new global::Terraria.Net.Sockets.TcpSocket();
        var second = new global::Terraria.Net.Sockets.TcpSocket();
        hooks.OnActivated(3, first);
        registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("first"), 3, TerrariaConnectionState.ProtocolAccepted);
        hooks.OnActivated(3, second);
        Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
        registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("second"), 3, TerrariaConnectionState.ProtocolAccepted);
        hooks.OnClosed(3, first);
        Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.EqualTo("second"));
        hooks.OnClosed(3, second);
        Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
    }

    [Test]
    public void StableMetadataReusesImmutableSnapshotAndChangesNeverMutatePublishedRecord()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("first"), 3, TerrariaConnectionState.ProtocolAccepted);
        var initial = registry.Snapshot(3, "192.0.2.10:7777", TerrariaConnectionState.ProtocolAccepted);
        Assert.That(registry.Snapshot(3, "192.0.2.10:7777", TerrariaConnectionState.ProtocolAccepted), Is.SameAs(initial));
        var connected = registry.Snapshot(3, "192.0.2.10:7777", TerrariaConnectionState.FullyConnected);
        Assert.That(connected, Is.Not.SameAs(initial));
        Assert.That(initial.LoginPhase, Is.EqualTo(ConnectionLoginPhase.ProtocolAccepted));
        Assert.That(registry.Snapshot(3, "192.0.2.10:7777", TerrariaConnectionState.FullyConnected), Is.SameAs(connected));
        registry.Remove(3);
        Assert.That(registry.Snapshot(3, "192.0.2.10:7777", TerrariaConnectionState.FullyConnected).ClientUuid, Is.Null);
        Assert.That(connected.ClientUuid, Is.EqualTo("first"));
    }

    [Test]
    public void CachedMetadataReflectsHandshakeChangesAtTheSamePhase()
    {
        const int slot = 3;
        const TerrariaConnectionState phase = TerrariaConnectionState.ProtocolAccepted;
        var registry = new TerrariaConnectionMetadataRegistry();
        var platform = new PlayerPlatformInfo { PlayerSlot = slot, Platform = PlayerPlatform.Steam, PlatformUserId = "test" };
        registry.ObserveInbound((byte)PacketTypes.PlayerPlatformInfo, platform.ToPayloadArray(), slot, phase);
        var initial = registry.Snapshot(slot, null, phase);
        registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("fixture"), slot, phase);
        var withUuid = registry.Snapshot(slot, null, phase);
        Assert.That(initial.ClientUuid, Is.Null);
        Assert.That(withUuid.ClientUuid, Is.EqualTo("fixture"));

        var next = registry.Snapshot(slot, "127.0.0.1:12345", phase);
        Assert.That(next.EffectiveEndpoint, Is.EqualTo("127.0.0.1:12345"));
        Assert.That(withUuid.EffectiveEndpoint, Is.Null);

        registry.Remove(slot);
        registry.ObserveInbound((byte)PacketTypes.ClientUUID, EncodeString("replacement"), slot, phase);
        var reads = new ConnectionMetadataSnapshot[32];
        Parallel.For(0, reads.Length, i => reads[i] = registry.Snapshot(slot, null, phase));
        Assert.That(reads.All(snapshot => ReferenceEquals(snapshot, reads[0]) && snapshot.ClientUuid == "replacement"), Is.True);
        Assert.That(withUuid.ClientUuid, Is.EqualTo("fixture"));
    }

    [Test]
    public void OrdinaryGameplayDoesNotAllocateNewMetadataDecisions()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        var decision = registry.ObserveInbound((byte)PacketTypes.PlayerUpdate, ReadOnlySpan<byte>.Empty, 3,
            TerrariaConnectionState.FullyConnected);
        Assert.That(decision, Is.SameAs(PacketProcessingDecision.Allow));
    }

    [Test]
    public void WorldDataAdmissionRequiresBackendTransferIdentityButNotPrimaryIdentity()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        Assert.That(registry.ValidateWorldAdmission(1).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        registry.ConfigureSandboxAdmission(null, new WorldId("sandbox"), required: true);
        Assert.That(registry.ValidateWorldAdmission(1).Reason, Is.EqualTo("sandbox.transfer.admission_required"));
    }
    [Test]
    public void MissingPlatformRemainsUnknownAndDirectEndpointsStaySeparate()
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        ConnectionMetadataSnapshot snapshot = registry.Snapshot(
            7,
            "192.0.2.10:7777",
            TerrariaConnectionState.FullyConnected);

        Assert.Multiple(() =>
        {
            Assert.That(registry.Snapshot(7, "192.0.2.10:7777", TerrariaConnectionState.FullyConnected), Is.SameAs(snapshot));
            Assert.That(snapshot.Platform, Is.EqualTo(ClientPlatformInfo.Unknown));
            Assert.That(snapshot.TransportEndpoint, Is.EqualTo("192.0.2.10:7777"));
            Assert.That(snapshot.EffectiveEndpoint, Is.EqualTo("192.0.2.10:7777"));
            Assert.That(snapshot.ForwardingProvenance, Is.EqualTo(ConnectionForwardingProvenance.Direct));
            Assert.That(snapshot.LoginPhase, Is.EqualTo(ConnectionLoginPhase.FullyConnected));
        });
    }

    [Test]
    public void PlatformPacketRequiresSenderSlotOwnership()
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.PlayerPlatformInfo,
            new PlayerPlatformInfo { PlayerSlot = 4, Platform = PlayerPlatform.Steam, PlatformUserId = "test" }.ToPayloadArray(),
            3,
            TerrariaConnectionState.SendingWorld);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Violation));
            Assert.That(decision.Reason, Is.EqualTo("connection_metadata.platform_sender_mismatch"));
            Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.SendingWorld).Platform,
                Is.EqualTo(ClientPlatformInfo.Unknown));
        });
    }

    [TestCase(0, ClientPlatformKind.Unknown)]
    [TestCase(2, ClientPlatformKind.Xbox)]
    [TestCase(3, ClientPlatformKind.PlayStation)]
    [TestCase(5, ClientPlatformKind.Switch)]
    [TestCase(6, ClientPlatformKind.Pc)]
    [TestCase(7, ClientPlatformKind.GameCenter)]
    [TestCase(99, ClientPlatformKind.Unrecognized)]
    public void PlatformPacketProjectsReportedValue(byte value, ClientPlatformKind expected)
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.PlayerPlatformInfo,
            new PlayerPlatformInfo { PlayerSlot = 3, Platform = (PlayerPlatform)value, PlatformUserId = "test", PlatformName = "test-name" }.ToPayloadArray(),
            3,
            TerrariaConnectionState.SendingWorld);
        ClientPlatformInfo platform = registry
            .Snapshot(3, null, TerrariaConnectionState.FullyConnected)
            .Platform;

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(platform.Kind, Is.EqualTo(expected));
            Assert.That(platform.ReportedCode, Is.EqualTo(value));
        });
    }

    [Test]
    public void UuidTokenIsAcceptedOnceOnlyDuringProtocolAcceptedPhase()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        const string token = "755A3C87-6F2B-4EC9-AED4-B8EEAF855C81";
        byte[] payload = EncodeString(token);

        PacketProcessingDecision accepted = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            payload,
            9,
            TerrariaConnectionState.ProtocolAccepted);
        PacketProcessingDecision duplicate = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            payload,
            9,
            TerrariaConnectionState.ProtocolAccepted);
        string? uuid = registry
            .Snapshot(9, null, TerrariaConnectionState.ProtocolAccepted)
            .ClientUuid;

        Assert.Multiple(() =>
        {
            Assert.That(accepted.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(duplicate.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(uuid, Is.EqualTo(token), "ClientUUID is an opaque vanilla token and must not be normalized.");
        });
    }

    [TestCase("persisted-client-token")]
    [TestCase("755a3c876f2b4ec9aed4b8eeaf855c81")]
    [TestCase("client-uuid-with-non-guid-format")]
    [TestCase("клиент-uuid")]
    public void UuidAcceptsNonEmptyOpaqueVanillaTokens(string value)
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString(value),
            1,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(registry.Snapshot(1, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid,
                Is.EqualTo(value));
        });
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("\t\r\n")]
    public void UuidRejectsEmptyOrWhitespaceTokens(string value)
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString(value),
            1,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(decision.Reason, Is.EqualTo("connection_metadata.uuid_invalid"));
            Assert.That(registry.Snapshot(1, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
        });
    }

    [Test]
    public void UuidRejectsOverlongTruncatedAndTrailingPayloads()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        string overlong = new('x', 129);
        byte[] trailing = [.. EncodeString("persisted-token"), 0x7f];
        byte[] truncated = [5, (byte)'a'];

        PacketProcessingDecision overlongDecision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString(overlong),
            1,
            TerrariaConnectionState.ProtocolAccepted);
        PacketProcessingDecision trailingDecision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            trailing,
            2,
            TerrariaConnectionState.ProtocolAccepted);
        PacketProcessingDecision truncatedDecision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            truncated,
            3,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(overlongDecision.Reason, Is.EqualTo("connection_metadata.uuid_invalid"));
            Assert.That(trailingDecision.Reason, Is.EqualTo("connection_metadata.uuid_invalid"));
            Assert.That(truncatedDecision.Reason, Is.EqualTo("connection_metadata.uuid_invalid"));
            Assert.That(registry.Snapshot(1, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
            Assert.That(registry.Snapshot(2, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
            Assert.That(registry.Snapshot(3, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid, Is.Null);
        });
    }

    [Test]
    public void UuidRejectsWrongLoginPhase()
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision late = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("persisted-client-token"),
            2,
            TerrariaConnectionState.FullyConnected);

        Assert.Multiple(() =>
        {
            Assert.That(late.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(late.Reason, Is.EqualTo("connection_metadata.uuid_wrong_phase"));
        });
    }

    [Test]
    public void ConnectRequestClearsUuidForReconnectSlotReuse()
    {
        var registry = new TerrariaConnectionMetadataRegistry();

        PacketProcessingDecision first = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("old-persisted-token"),
            4,
            TerrariaConnectionState.ProtocolAccepted);
        PacketProcessingDecision reset = registry.ObserveInbound(
            (byte)PacketTypes.ConnectRequest,
            [],
            4,
            TerrariaConnectionState.AwaitingHello);
        PacketProcessingDecision second = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("new-persisted-token"),
            4,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(first.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(reset.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(second.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(registry.Snapshot(4, null, TerrariaConnectionState.ProtocolAccepted).ClientUuid,
                Is.EqualTo("new-persisted-token"));
        });
    }

    [Test]
    public void EmptyDimensionsListLeavesLoopbackOnTheNativePath()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);
        registry.ConfigureDimensions([]);
        const string endpoint = "127.0.0.1:4567";
        var state = TerrariaConnectionState.ProtocolAccepted;
        var observation = registry.ObserveInboundDetailed(
            (byte)PacketTypes.Placeholder, Convert.FromHexString("0000093132372E302E302E32"), 5, state, endpoint);

        Assert.That(observation.Consumed, Is.False);
        Assert.That(registry.Snapshot(5, endpoint, state).EffectiveEndpoint, Is.EqualTo(endpoint));
    }

    [Test]
    public void TrustedDimensionsPeerEstablishesEffectiveAddressAndConsumesPacket()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);

        ConnectionMetadataObservation observation = registry.ObserveInboundDetailed(
            (byte)PacketTypes.Placeholder,
            EncodeDimensions(0, "203.0.113.9"),
            5,
            TerrariaConnectionState.ProtocolAccepted,
            "127.0.0.1:40000");
        ConnectionMetadataSnapshot snapshot = registry.Snapshot(
            5,
            "127.0.0.1:40000",
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(observation.Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(observation.Consumed, Is.True);
            Assert.That(snapshot.TransportEndpoint, Is.EqualTo("127.0.0.1:40000"));
            Assert.That(snapshot.EffectiveEndpoint, Is.EqualTo("203.0.113.9"));
            Assert.That(snapshot.ForwardingProvenance, Is.EqualTo(ConnectionForwardingProvenance.TrustedForwarder));
        });
    }

    [Test]
    public void DimensionsWireFrameBindsOneAddressDuringTheHandshake()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);
        // Dimensions PacketWriter: length, packet 67, little-endian subtype 0, UTF-8 string.
        byte[] frame = Convert.FromHexString("0F00430000093132372E302E302E32");
        ConnectionMetadataObservation Forward(TerrariaConnectionState state) =>
            registry.ObserveInboundDetailed(frame[2], frame.AsSpan(3), 5, state, "127.0.0.1:4567");
        Assert.That(Forward(TerrariaConnectionState.ProtocolAccepted).Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Forward(TerrariaConnectionState.ProtocolAccepted).Consumed, Is.True);
        foreach (string invalid in new[] { "1", "224.0.0.1", "::ffff:0.0.0.0" })
        {
            var rejected = registry.ObserveInboundDetailed(frame[2], EncodeDimensions(0, invalid), 6,
                TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:4567");
            Assert.That(rejected.Decision.Kind, Is.EqualTo(PacketDecisionKind.Reject), invalid);
        }
        Assert.That(registry.ObserveInboundDetailed(frame[2], EncodeDimensions(0, "127.0.0.3"), 5,
            TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:4567").Decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
        Assert.That(registry.Snapshot(5, "127.0.0.1:4567", TerrariaConnectionState.ProtocolAccepted).EffectiveEndpoint,
            Is.EqualTo("127.0.0.2"));
        Assert.That(Forward(TerrariaConnectionState.FullyConnected).Decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
    }

    [Test]
    public void PublicClientCannotForgeDimensionsAddress()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);

        ConnectionMetadataObservation observation = registry.ObserveInboundDetailed(
            (byte)PacketTypes.Placeholder,
            EncodeDimensions(0, "203.0.113.9"),
            5,
            TerrariaConnectionState.ProtocolAccepted,
            "198.51.100.2:40000");

        Assert.Multiple(() =>
        {
            Assert.That(observation.Decision.Reason, Is.EqualTo("connection_metadata.dimensions_untrusted_peer"));
            Assert.That(registry.Snapshot(5, "198.51.100.2:40000", TerrariaConnectionState.ProtocolAccepted)
                .EffectiveEndpoint, Is.EqualTo("198.51.100.2:40000"));
        });
    }

    [Test]
    public void SandboxBackendConsumesAdmissionAfterTrustedForwardingAndUuid()
    {
        var admission = new RecordingAdmissionService();
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);
        registry.ConfigureSandboxAdmission(admission, new WorldId("arena"), required: true);

        ConnectionMetadataObservation forwarded = registry.ObserveInboundDetailed(
            (byte)PacketTypes.Placeholder,
            EncodeDimensions(0, "203.0.113.9"),
            5,
            TerrariaConnectionState.ProtocolAccepted,
            "127.0.0.1:40000");
        PacketProcessingDecision uuid = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("Persisted-Client-Token"),
            5,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(forwarded.Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(uuid.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(admission.ConsumeCount, Is.EqualTo(1));
            Assert.That(admission.WorldId, Is.EqualTo(new WorldId("arena")));
            Assert.That(admission.EffectiveEndpoint, Is.EqualTo("203.0.113.9"));
            Assert.That(admission.ClientUuid, Is.EqualTo("Persisted-Client-Token"));
            Assert.That(registry.Snapshot(5, null, TerrariaConnectionState.ProtocolAccepted).TrustedTransferAccountId,
                Is.EqualTo("42"));
        });
    }

    [Test]
    public void PrimaryAllowsOrdinaryDimensionsJoinWhenNoTransferAdmissionExists()
    {
        var admission = new RecordingAdmissionService
        {
            ConsumeResult = new SandboxTransferAdmissionResult(
                false,
                "sandbox.transfer.admission_required",
                "No transfer is pending.")
        };
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);
        registry.ConfigureSandboxAdmission(admission, WorldId.Primary, required: false);
        registry.ObserveInboundDetailed(
            (byte)PacketTypes.Placeholder,
            EncodeDimensions(0, "203.0.113.9"),
            5,
            TerrariaConnectionState.ProtocolAccepted,
            "127.0.0.1:40000");

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("persisted-client-token"),
            5,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(admission.ConsumeCount, Is.EqualTo(1));
            Assert.That(registry.Snapshot(5, null, TerrariaConnectionState.ProtocolAccepted).TrustedTransferAccountId, Is.Null);
        });
    }

    [Test]
    public void SandboxBackendRejectsUuidWithoutTrustedTransferAdmission()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureSandboxAdmission(new RecordingAdmissionService(), new WorldId("arena"), required: true);

        PacketProcessingDecision decision = registry.ObserveInbound(
            (byte)PacketTypes.ClientUUID,
            EncodeString("persisted-client-token"),
            5,
            TerrariaConnectionState.ProtocolAccepted);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(decision.Reason, Is.EqualTo("sandbox.transfer.admission_required"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SlowAdmissionDoesNotBlockOtherPlayersOrPublishIntoAReusedSlot(bool disconnectFirst)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var registry = new TerrariaConnectionMetadataRegistry();
        var service = new RecordingAdmissionService
        {
            AccountForUuid = uuid =>
            {
                if (uuid == "slow")
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Slow admission was not released.");
                }
                return uuid;
            }
        };
        registry.ConfigureDimensions(["127.0.0.1"]);
        registry.ConfigureSandboxAdmission(service, new("arena"), required: false);
        void Forward(int slot) => registry.ObserveInboundDetailed((byte)PacketTypes.Placeholder, EncodeDimensions(0, "203.0.113.9"),
            slot, TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:40000");
        ConnectionMetadataObservation Admit(int slot, string uuid) => registry.ObserveInboundDetailed((byte)PacketTypes.ClientUUID,
            EncodeString(uuid), slot, TerrariaConnectionState.ProtocolAccepted, null);
        Forward(5);
        var old = Task.Run(() => Admit(5, "slow"));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);
            await Task.Run(() =>
            {
                Assert.That(registry.ValidateWorldAdmission(5).Kind, Is.EqualTo(PacketDecisionKind.Reject));
                Forward(6);
                Assert.That(Admit(6, "independent").Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
                Assert.That(registry.Snapshot(6, null, TerrariaConnectionState.ProtocolAccepted).TrustedTransferAccountId, Is.EqualTo("independent"));
                if (disconnectFirst) registry.Remove(5);
                else registry.ObserveInbound((byte)PacketTypes.ConnectRequest, [], 5, TerrariaConnectionState.ProtocolAccepted);
                Forward(5);
                Assert.That(Admit(5, "replacement").Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            }).WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { release.Set(); }
        var completion = await old.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(completion.Decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(completion.Consumed, Is.True);
        Assert.That(registry.Snapshot(5, null, TerrariaConnectionState.ProtocolAccepted).TrustedTransferAccountId, Is.EqualTo("replacement"));
    }

    private sealed class RecordingAdmissionService : ISandboxTransferAdmissionService
    {
        public void Withdraw(Guid ticketId) => throw new NotSupportedException();
        public Func<string, string>? AccountForUuid { get; init; }
        public SandboxTransferAdmissionResult? ConsumeResult { get; init; }
        public int ConsumeCount { get; private set; }
        public WorldId WorldId { get; private set; }
        public string? EffectiveEndpoint { get; private set; }
        public string? ClientUuid { get; private set; }

        public SandboxTransferAdmissionResult Register(
            SandboxTransferTicket ticket,
            string effectiveEndpoint,
            string clientUuid,
            DateTimeOffset now) => new(true);

        public SandboxTransferAdmissionResult Consume(
            WorldId receivingWorldId,
            string effectiveEndpoint,
            string clientUuid,
            DateTimeOffset now)
        {
            ConsumeCount++;
            WorldId = receivingWorldId;
            EffectiveEndpoint = effectiveEndpoint;
            ClientUuid = clientUuid;
            if (ConsumeResult is not null)
            {
                return ConsumeResult;
            }

            var ticket = new SandboxTransferTicket(
                Guid.NewGuid(),
                AccountForUuid?.Invoke(clientUuid) ?? "42",
                WorldId.Primary,
                receivingWorldId,
                now,
                now + TimeSpan.FromSeconds(30),
                "nonce",
                "signature");
            return new SandboxTransferAdmissionResult(true, Ticket: ticket);
        }
    }

    internal static byte[] EncodeString(string value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(value);
        writer.Flush();
        return stream.ToArray();
    }

    internal static byte[] EncodeDimensions(short type, string value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(type);
        writer.Write(value);
        writer.Flush();
        return stream.ToArray();
    }
}
