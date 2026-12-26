using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Core.Networking;
using Vega.Terraria.Networking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class NpcCoinPickupAuthorityPolicyTests
{
    [Test]
    public void InboundNpcCoinPickupUpdateIsRejectedWithoutReadingTerrariaState()
    {
        PacketProcessingDecision decision = Process(
            PacketTypes.SyncExtraValue,
            PacketDirection.Inbound,
            CreateSyncExtraValuePayload());

        Assert.Multiple(() =>
        {
            Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(decision.Disconnect, Is.False);
            Assert.That(
                decision.Reason,
                Is.EqualTo("packet.npc_coin_pickup_server_authoritative"));
        });
    }

    [Test]
    public void OutboundNpcCoinPickupUpdateRemainsAvailableToServer()
    {
        PacketProcessingDecision decision = Process(
            PacketTypes.SyncExtraValue,
            PacketDirection.Outbound,
            CreateSyncExtraValuePayload());

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void UnrelatedInboundPacketIsIgnored()
    {
        PacketProcessingDecision decision = Process(
            PacketTypes.PlayerActive,
            PacketDirection.Inbound,
            [7, 1]);

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void MultiplicityBoundaryParsesAndRejectsRealPacketPayload()
    {
        byte[] payload = CreateSyncExtraValuePayload();

        PacketProcessingDecision decision = MultiplicityPacketProcessing.ProcessInboundPayload(
            (byte)PacketTypes.SyncExtraValue,
            payload,
            0,
            payload.Length,
            new ConnectionId(7),
            null,
            new NpcCoinPickupAuthorityPolicy(),
            DateTimeOffset.UtcNow);

        Assert.That(decision.Kind, Is.EqualTo(PacketDecisionKind.Reject));
    }

    [Test]
    public void MalformedNotificationsRemainViolations()
    {
        byte[] valid = CreateSyncExtraValuePayload();
        foreach (var payload in new byte[][] { valid[..^1], [.. valid, 0],
                     CreateSyncExtraValuePayload(-1), CreateSyncExtraValuePayload(200),
                     CreateSyncExtraValuePayload(amount: -1), CreateSyncExtraValuePayload(amount: 0),
                     CreateSyncExtraValuePayload(x: float.NaN), CreateSyncExtraValuePayload(y: float.PositiveInfinity) })
            Assert.That(Process(PacketTypes.SyncExtraValue, PacketDirection.Inbound, payload).Kind,
                Is.EqualTo(PacketDecisionKind.Violation));
    }

    private static PacketProcessingDecision Process(
        PacketTypes packetType,
        PacketDirection direction,
        byte[] payload)
    {
        var packet = PacketView.FromPayload(packetType, payload);
        var context = new PacketProcessingContext<PacketView>(
            packet,
            direction,
            new ConnectionId(7),
            null,
            DateTimeOffset.UtcNow);
        var policy = new NpcCoinPickupAuthorityPolicy();

        return policy.Process(in context);
    }

    private static byte[] CreateSyncExtraValuePayload(short npc = 42, int amount = 70, float x = 160, float y = 320)
    {
        var packet = new SyncExtraValue
        {
            NpcIndex = npc,
            ExtraValue = amount,
            X = x,
            Y = y
        };
        using var stream = new MemoryStream();
        packet.ToStream(stream, includeHeader: false);
        return stream.ToArray();
    }
}
