using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Core.Networking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class PlayerCharacterSyncPolicyTests
{
    private static IEnumerable<TerrariaPacket> OrdinaryPackets()
    {
        yield return new PlayerInfo { PlayerId = 7, Name = "Player", VoicePitchOffset = 0.25f };
        yield return new Zones { PlayerId = 7, Zone1 = 1 };
        yield return new PlayerAnimation { PlayerId = 7, ItemRotation = 0.5f, ItemAnimation = 10, ItemAnimationMax = 20 };
        yield return new Emoji { PlayerId = 7, EmoteId = 1 };
        yield return new NumberOfAnglerQuestsCompleted { PlayerId = 7, AnglerQuestsCompleted = 10, GolferScoreAccumulated = 4 };
        yield return new PlayerBuff { PlayerId = 7, BuffTypes = [1, 2, 0] };
    }

    [TestCaseSource(nameof(OrdinaryPackets))]
    public void OrdinarySelfSynchronizationRemainsSupported(TerrariaPacket packet)
    {
        Assert.That(Process(packet, 7, PacketDirection.Inbound).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(packet, 7, PacketDirection.Outbound).Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public void NativeBuffSlotCountAndTypeBoundsAreEnforced()
    {
        Assert.That(Process(new PlayerBuff { PlayerId = 7, BuffTypes = [0] }, 7, PacketDirection.Inbound).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(new PlayerBuff { PlayerId = 7, BuffTypes = [1, 2, 3, 4, 0] }, 7, PacketDirection.Inbound).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(Process(new PlayerBuff { PlayerId = 7, BuffTypes = [1, 2, 3, 4, 5, 0] }, 7, PacketDirection.Inbound).Reason, Is.EqualTo("packet.character.buff_layout"));
        Assert.That(Process(new PlayerBuff { PlayerId = 7, BuffTypes = [1, 2, 500, 0] }, 7, PacketDirection.Inbound).Reason, Is.EqualTo("packet.character.buff_type_out_of_range"));
    }

    [Test]
    public void ForwardedBuffsRemoveOnlyProxyHolesAndStillValidateEverything()
    {
        byte[] original = [7, 1, 0, 0, 0, 44, 1, 0, 0];
        int size = Terraria.Hooking.NativePlayerPacketSecurityHooks.CompactForwardedBuffs(original, 4);
        Assert.That(original[..size], Is.EqualTo(new byte[] { 7, 1, 0, 44, 1, 0, 0 }));
        Assert.That(Check(original, size).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        byte[] invalid = [7, 0, 0, 244, 1, 0, 0];
        size = Terraria.Hooking.NativePlayerPacketSecurityHooks.CompactForwardedBuffs(invalid, 4);
        Assert.That(Check(invalid, size).Reason, Is.EqualTo("packet.character.buff_type_out_of_range"));
        byte[] malformed = [7, 0, 0, 3, 0];
        Assert.That(Terraria.Hooking.NativePlayerPacketSecurityHooks.CompactForwardedBuffs(malformed, 4), Is.EqualTo(malformed.Length));
        Assert.That(Terraria.Hooking.NativePlayerPacketSecurityHooks.CompactForwardedBuffs(original, 2), Is.EqualTo(original.Length));

        static PacketProcessingDecision Check(byte[] bytes, int length) =>
            Terraria.Networking.MultiplicityPacketProcessing.ProcessInboundPayload((byte)PacketTypes.PlayerBuff,
                bytes, 0, length, new(7), null, new PlayerCharacterSyncPolicy(() => 4, 500), DateTimeOffset.UtcNow);
    }

    private static PacketProcessingDecision Process(TerrariaPacket packet, int slot, PacketDirection direction)
    {
        using var buffer = new MemoryStream();
        packet.ToStream(buffer, includeHeader: false);
        var view = PacketView.FromPayload(packet.PacketType, buffer.ToArray());
        var context = new PacketProcessingContext<PacketView>(view, direction, new ConnectionId(slot), null, DateTimeOffset.UtcNow);
        return new PlayerCharacterSyncPolicy(() => 4, 500).Process(in context);
    }
}
