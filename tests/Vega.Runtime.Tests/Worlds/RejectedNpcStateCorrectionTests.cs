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
    public void InventoryDenialsTargetTheAuthoritativeSlotAcross255Players()
    {
        var saved = Main.player;
        var correction = new RejectedContentStateCorrection();
        var sent = new int[255];
        int unexpected = 0;
        void Observe(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != HookEvent.Before) return;
            e.Result = HookResult.Cancel;
            if (e.MsgType != (int)PacketTypes.PlayerSlot || (uint)e.RemoteClient >= 255 ||
                e.Number != e.RemoteClient || e.Number2 != 3) unexpected++;
            else sent[e.RemoteClient]++;
        }
        try
        {
            Main.player = (global::Terraria.Player[])saved.Clone();
            Hooks.NetMessage.SendData += Observe;
            Assert.That(RejectedContentStateCorrection.ShouldRestore(PacketTypes.PlayerSlot, "packet.inventory.stack_out_of_range"), Is.True);
            for (int slot = 0; slot < 255; slot++)
            {
                var player = Main.player[slot] = new global::Terraria.Player { whoAmI = slot, active = true, chest = -1 };
                player.inventory[3] = new global::Terraria.Item { type = 1, stack = slot + 1 };
                using var stream = new MemoryStream();
                new PlayerSlot { PlayerId = (byte)slot, SlotId = 3, Stack = 9999, ItemNetId = 8 }.ToStream(stream, includeHeader: false);
                var packet = PacketView.FromPayload(PacketTypes.PlayerSlot, stream.ToArray());
                for (int i = 0; i < 64; i++) correction.Restore(packet, slot, "packet.item_policy.denied");
                correction.Restore(packet, (slot + 1) % 255, "packet.player_identity_mismatch");
                stream.SetLength(0);
                new ChestItem { ChestId = 1, ItemSlot = 3, Stack = 9999, ItemNetId = 8 }.ToStream(stream, includeHeader: false);
                correction.Restore(PacketView.FromPayload(PacketTypes.ChestItem, stream.ToArray()), slot, "packet.item_policy.denied");
                Assert.That((player.inventory[3].type, player.inventory[3].stack), Is.EqualTo((1, slot + 1)));
            }
            Assert.That(sent, Is.All.EqualTo(64));
            Assert.That(unexpected, Is.Zero);
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            Main.player = saved;
        }
    }

    [Test]
    public void RejectedContentRestoresOnlyOriginatingClient()
    {
        const int slot = 2;
        var requests = new List<(int Message, int Recipient, int Number, float Number2, float Number3, float Number4)>();
        void Observe(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != HookEvent.Before) return;
            requests.Add((e.MsgType, e.RemoteClient, e.Number, e.Number2, e.Number3, e.Number4));
            e.Result = HookResult.Cancel;
        }
        int oldWidth = Main.maxTilesX, oldHeight = Main.maxTilesY;
        const int localProjectileSlot = 1;
        int serverProjectileSlot = NativeTestAccess.ProjectileIndex[slot, localProjectileSlot];
        var oldProjectile = Main.projectile[serverProjectileSlot];
        try
        {
            Main.maxTilesX = 4200;
            Main.maxTilesY = 1200;
            Main.projectile[serverProjectileSlot] = new global::Terraria.Projectile { whoAmI = serverProjectileSlot };
            Hooks.NetMessage.SendData += Observe;
            var correction = new RejectedContentStateCorrection();
            using var bytes = new MemoryStream();
            new Tile { Action = TileAction.PlaceTile, TileX = 50, TileY = 50, Value = (short)global::Terraria.ID.TileID.Dirt }.ToStream(bytes, includeHeader: false);
            correction.Restore(PacketView.FromPayload(PacketTypes.Tile, bytes.ToArray()), slot, "restriction.tile");
            var tile = requests.Single();
            Assert.That(tile, Is.EqualTo(((int)PacketTypes.TileSendSquare, slot, 48, 48f, 5f, 5f)));
            bytes.SetLength(0);
            var key = new Multiplicity.Packets.Models.ProjectileKey(slot, localProjectileSlot, 1);
            new ProjectileNew { Key = key, Type = global::Terraria.ID.ProjectileID.WoodenArrowFriendly }.ToStream(bytes, includeHeader: false);
            correction.Restore(PacketView.FromPayload(PacketTypes.ProjectileNew, bytes.ToArray()), slot, "restriction.projectile");
            var projectile = requests.Last();
            Assert.Multiple(() =>
            {
                Assert.That(projectile.Message, Is.EqualTo((int)PacketTypes.ProjectileDestroy));
                Assert.That(projectile.Recipient, Is.EqualTo(slot));
                Assert.That(projectile.Number, Is.EqualTo(key.ToInt32()));
                Assert.That(float.IsNaN(projectile.Number2) && float.IsNaN(projectile.Number3), Is.True);
            });
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            Main.maxTilesX = oldWidth;
            Main.maxTilesY = oldHeight;
            Main.projectile[serverProjectileSlot] = oldProjectile;
        }
    }

    [TestCase("restriction.item_use")]
    [TestCase("restriction.projectile")]
    [TestCase("packet.combat.damage_limit")]
    public void RejectedHitRestoresOnlyTheAttackingClientsAuthoritativeNpcState(string reason)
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
            var correction = new RejectedContentStateCorrection();
            Assert.That(RejectedContentStateCorrection.ShouldRestore(packet.PacketType, reason), Is.True);
            Assert.That(RejectedContentStateCorrection.ShouldRestore(PacketTypes.PlayerUpdate, "packet.combat.damage_limit"), Is.False);
            correction.Restore(packet, playerSlot, reason);
            correction.Restore(packet, playerSlot, reason);
            Assert.That(sent, Is.EqualTo(new[]
            {
                ((int)PacketTypes.DamageNPCAck, playerSlot, 0),
                ((int)PacketTypes.NpcUpdate, playerSlot, npcSlot),
                ((int)PacketTypes.NpcUpdateBuff, playerSlot, npcSlot),
                ((int)PacketTypes.DamageNPCAck, playerSlot, 0)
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
