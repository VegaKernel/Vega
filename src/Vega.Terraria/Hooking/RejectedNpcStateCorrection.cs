using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Main = Terraria.Main;
using NetMessage = Terraria.NetMessage;

namespace Vega.Terraria.Hooking;

/// <summary>Corrects client-side prediction without changing server NPC state.</summary>
internal sealed class RejectedNpcStateCorrection
{
    private uint[]? lastCorrection;

    internal void TryRestore(PacketView packet, int playerSlot)
    {
        if ((uint)playerSlot >= (uint)Main.maxPlayers) return;
        // The client pops one pending prediction per strike, including stale generations.
        // Never coalesce ACKs with the per-tick NPC snapshot.
        if (packet.PacketType == PacketTypes.NpcStrike)
            NetMessage.TrySendData((int)PacketTypes.DamageNPCAck, playerSlot);
        int npcSlot = packet.PacketType switch
        {
            PacketTypes.NpcStrike => packet.AsNpcStrikeView().NpcSlot,
            PacketTypes.NpcItemStrike => packet.AsNpcItemStrikeView().NpcId,
            PacketTypes.NpcAddBuff => packet.AsNpcAddBuffView().NpcId,
            _ => -1
        };
        if ((uint)npcSlot >= (uint)Main.maxNPCs || Main.npc[npcSlot] is not { active: true } target) return;
        Restore(playerSlot, npcSlot);
        // Damage prediction on a segmented boss belongs to its head.
        if (packet.PacketType == PacketTypes.NpcStrike && target.realLife != npcSlot &&
            (uint)target.realLife < (uint)Main.maxNPCs && Main.npc[target.realLife] is { active: true })
            Restore(playerSlot, target.realLife);
    }

    private void Restore(int playerSlot, int npcSlot)
    {
        // At most one authoritative resync per exact observer/NPC/tick.
        // The normal outgoing scene visibility filter still applies.
        lastCorrection ??= new uint[Main.maxPlayers * Main.maxNPCs];
        int index = playerSlot * Main.maxNPCs + npcSlot;
        uint stamp = unchecked(Main.GameUpdateCount + 1);
        if (lastCorrection[index] == stamp) return;
        lastCorrection[index] = stamp;
        NetMessage.SendData((int)PacketTypes.NpcUpdate, playerSlot, -1, null, npcSlot);
        NetMessage.SendData((int)PacketTypes.NpcUpdateBuff, playerSlot, -1, null, npcSlot);
    }
}
