using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;

namespace Vega.Core.Networking;

/// <summary>
/// Keeps NPC coin-pickup state server-authoritative by rejecting client-originated updates.
/// </summary>
public sealed class NpcCoinPickupAuthorityPolicy : IPacketProcessor<PacketView>
{
    private const string Reason = "packet.npc_coin_pickup_server_authoritative";
    private static readonly PacketProcessingDecision Ignored = PacketProcessingDecision.Reject(Reason);
    private static readonly PacketProcessingDecision Malformed = PacketProcessingDecision.Violation(Reason);

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        if (context.Direction != PacketDirection.Inbound || context.Packet.PacketType != PacketTypes.SyncExtraValue)
            return PacketProcessingDecision.Allow;

        // Vanilla sends this in expert mode when the coin is reserved for the local player.
        // Discard every client delta. A normal notification alone is not a violation.
        if (context.Packet.PayloadSpan.Length != SyncExtraValue.PayloadLength) return Malformed;
        var reader = context.Packet.CreatePayloadReader();
        return reader.ReadInt16() is >= 0 and < 200 && reader.ReadInt32() > 0 &&
               float.IsFinite(reader.ReadSingle()) && float.IsFinite(reader.ReadSingle())
            ? Ignored : Malformed;
    }
}
