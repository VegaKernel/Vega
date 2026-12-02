using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using TerrariaRuntime;
using Vega.Terraria.Hooking;
using Main = Terraria.Main;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class RejectedNpcStateCorrectionTests
{
    [Test]
    public void RejectedHitRestoresOnlyTheAttackingClientsAuthoritativeNpcState()
    {
        const int npcSlot = 7, playerSlot = 2;
        var oldNpc = Main.npc[npcSlot];
        var authoritative = new global::Terraria.NPC { whoAmI = npcSlot, active = true, life = 80, lifeMax = 100 };
        var sent = new List<(int Message, int Recipient, int Npc)>();
        void Observe(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != HookEvent.Before) return;
            sent.Add((e.MsgType, e.RemoteClient, e.Number));
            e.Result = HookResult.Cancel;
        }
        try
        {
            Main.npc[npcSlot] = authoritative;
            Hooks.NetMessage.SendData += Observe;
            using var bytes = new MemoryStream();
            new NpcStrike { NpcSlot = npcSlot, Damage = 10 }.ToStream(bytes, includeHeader: false);
            var packet = PacketView.FromPayload(PacketTypes.NpcStrike, bytes.ToArray());
            var correction = new RejectedNpcStateCorrection();
            correction.TryRestore(packet, playerSlot);
            correction.TryRestore(packet, playerSlot);
            Assert.That(sent, Is.EqualTo(new[]
            {
                ((int)PacketTypes.NpcUpdate, playerSlot, npcSlot),
                ((int)PacketTypes.NpcUpdateBuff, playerSlot, npcSlot)
            }));
            Assert.That(authoritative.active, Is.True);
            Assert.That(authoritative.life, Is.EqualTo(80));
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            Main.npc[npcSlot] = oldNpc;
        }
    }
}
