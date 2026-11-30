using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Core.Networking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class PacketRateLimitPolicyTests
{
    [Test]
    public void RejectsOnlyAfterTheIncidentBackedPerSecondLimit()
    {
        var sessions = new FakeSessions();
        using var policy = new PacketRateLimitPolicy(sessions);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        PacketProcessingDecision first = Process(policy, PacketTypes.ChestGetContents, 5, timestamp);
        PacketProcessingDecision second = Process(policy, PacketTypes.ChestGetContents, 5, timestamp);
        PacketProcessingDecision third = Process(policy, PacketTypes.ChestGetContents, 5, timestamp);

        Assert.Multiple(() =>
        {
            Assert.That(first.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(second.Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(third.Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(third.Reason, Is.EqualTo("packet.rate_limit.ChestGetContents"));
        });
    }

    [Test]
    public void NewWindowAndSessionCloseClearConnectionState()
    {
        var sessions = new FakeSessions();
        using var policy = new PacketRateLimitPolicy(sessions);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp);
        Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp);
        Assert.That(Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp).Kind,
            Is.EqualTo(PacketDecisionKind.Reject));

        Assert.That(Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp.AddSeconds(1)).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp.AddSeconds(1));
        sessions.Close(7);
        Assert.That(Process(policy, PacketTypes.PlayerDeathV2, 7, timestamp.AddSeconds(1)).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void ClockRollbackRestartsOnlyTheMatchingWindow()
    {
        var sessions = new FakeSessions();
        using var policy = new PacketRateLimitPolicy(sessions);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;
        Process(policy, PacketTypes.ChestGetContents, 5, timestamp);
        Process(policy, PacketTypes.ChestGetContents, 5, timestamp);
        Process(policy, PacketTypes.ChestGetContents, 6, timestamp);
        Process(policy, PacketTypes.ChestGetContents, 6, timestamp);

        Assert.That(Process(policy, PacketTypes.ChestGetContents, 5, timestamp.AddTicks(-1)).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(policy, PacketTypes.ChestGetContents, 5, timestamp).Kind,
            Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(policy, PacketTypes.ChestGetContents, 6, timestamp).Kind,
            Is.EqualTo(PacketDecisionKind.Reject));
    }

    [Test]
    public void PacketWithoutMeasuredLimitIsNotThrottled()
    {
        var sessions = new FakeSessions();
        using var policy = new PacketRateLimitPolicy(sessions);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        for (var index = 0; index < 500; index++)
        {
            Assert.That(Process(policy, PacketTypes.PlayerHp, 1, timestamp).Kind,
                Is.EqualTo(PacketDecisionKind.Allow));
        }
    }

    [Test]
    public void SharedActionBudgetsChargePerConnectionAndPerAffectedCell()
    {
        using var policy = new PacketRateLimitPolicy(new FakeSessions(), new(TileBreak: 1, TilePlace: 1,
            TilePaint: 1, TileSquareCells: 5, HealOther: 1, DisconnectOnLimit: true));
        var now = DateTimeOffset.UtcNow;
        byte[] Tile(TileAction action) => [(byte)action, 0, 0, 0, 0, 0, 0, 0];
        PacketProcessingDecision Send(PacketTypes type, byte[] payload, int slot = 1) => Process(policy, type, slot, now, payload);
        Assert.That(Send(PacketTypes.Tile, Tile(TileAction.KillWall)).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.Tile, Tile(TileAction.KillTile)).Disconnect, Is.True);
        Assert.That(Send(PacketTypes.PlaceObject, []).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.Tile, Tile(TileAction.PlaceWall)).Disconnect, Is.True);
        Assert.That(Send(PacketTypes.PaintWall, []).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.PaintTile, []).Disconnect, Is.True);
        Assert.That(Send(PacketTypes.PaintTile, [], 2).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.TileSendSquare, [0,0,0,0,3,2,0]).Disconnect, Is.True);
        Assert.That(Send(PacketTypes.TileSendSquare, [0,0,0,0,2,2,0]).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.TileSendSquare, [0,0,0,0,1,2,0]).Disconnect, Is.True);
        Assert.That(Send(PacketTypes.TileSendSquare, [0,0,0,0,1,1,0]).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.PlayerHealOther, []).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Send(PacketTypes.PlayerHealOther, []).Disconnect, Is.True);
    }

    private static PacketProcessingDecision Process(
        PacketRateLimitPolicy policy,
        PacketTypes packetType,
        int slot,
        DateTimeOffset timestamp, ReadOnlySpan<byte> payload = default)
    {
        PacketView packet = PacketView.FromPayload(packetType, payload);
        var context = new PacketProcessingContext<PacketView>(
            packet,
            PacketDirection.Inbound,
            new ConnectionId(slot),
            new PlayerId(slot),
            timestamp,
            CancellationToken.None);
        return policy.Process(in context);
    }

    private sealed class FakeSessions : IPlayerSessionLifecycle
    {
        public event Action<PlayerSessionOpened>? Opened
        {
            add { }
            remove { }
        }

        public event Action<PlayerSessionClosed>? Closed;

        public void Close(int slot) => Closed?.Invoke(new PlayerSessionClosed(
            PlayerSessionId.New(),
            new PlayerId(slot),
            "Player",
            DateTimeOffset.UtcNow));
    }
}
