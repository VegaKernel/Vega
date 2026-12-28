using System.Buffers.Binary;
using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Terraria.Players;

namespace Vega.Runtime.Tests.Worlds;

public sealed class InventoryPreviewTests
{
    [Test]
    public void PreviewFramesAddressOnlyTheViewerAndPreserveFlags()
    {
        byte[] frames = TerrariaPlayerInventoryService.EncodePreview(7, [new(0, 3507, 1, 5, true), new(57, 0, 0)]);
        Assert.That(frames.Length, Is.EqualTo(24));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(frames), Is.EqualTo(12));
        Assert.That(frames[2], Is.EqualTo((byte)PacketTypes.PlayerSlot));
        Assert.That(frames[3], Is.EqualTo(7));
        Assert.That(frames[8], Is.EqualTo(5));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(frames.AsSpan(9)), Is.EqualTo(3507));
        Assert.That(frames[11], Is.EqualTo(1));
        Assert.That(frames[15], Is.EqualTo(7));
        Assert.That(frames[16], Is.EqualTo(57));
        Assert.That(frames[23], Is.Zero);
    }

    [Test]
    public void OnlyChatHeartbeatSelfDamageAndTeleportAcknowledgementsPass()
    {
        foreach (var type in new[] { PacketTypes.PlayerSlot, PacketTypes.SyncLoadout, PacketTypes.ItemDrop,
            PacketTypes.ChestItem, PacketTypes.Tile, PacketTypes.NpcStrike, PacketTypes.ProjectileNew, PacketTypes.PlayerUpdate })
            Assert.That(InventoryPreviews.Allowed(7, type, [7]), Is.False, type.ToString());
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.Ping, []), Is.True);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.Teleport, [3]), Is.True);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.Teleport, [0]), Is.False);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.LoadNetModule, [1, 0]), Is.True);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.LoadNetModule, [2, 0]), Is.False);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.PlayerHurtV2, [7]), Is.True);
        Assert.That(InventoryPreviews.Allowed(7, PacketTypes.PlayerHurtV2, [5]), Is.False);
    }
}
