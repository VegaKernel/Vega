using System.Buffers.Binary;
using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Players;
using Vega.Terraria.Players;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Runtime.Tests.Worlds;

public sealed class InventoryPreviewTests
{
    [Test]
    public void PreviewFramesAddressOnlyTheViewerAndPreserveFlags()
    {
        byte[] bytes = TerrariaPlayerInventoryService.EncodePreview(7, [new(0, 3507, 1, 5, true), new(57, 0, 0)], 2, 127);
        Assert.That(bytes[..5], Is.EqualTo(new byte[] { 7, 0, (byte)PacketTypes.SyncLoadout, 7, 2 }));
        Assert.That(bytes[^4..], Is.EqualTo(new byte[] { 4, 0, (byte)PacketTypes.CustomServerAck, 127 }));
        byte[] frames = bytes[7..^4];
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

    private static InventorySlotReplacement[] Empty() =>
        Enumerable.Range(0, Slots.Count).Select(i => new InventorySlotReplacement(i, 0, 0)).ToArray();

    private static void Send(InventoryPreviewInput input, int wire, byte item)
    {
        input.Receive(PacketTypes.PlayerSlot, [7, (byte)wire, (byte)(wire >> 8), (byte)(item > 0 ? 1 : 0),
            0, 0, item, 0, 0]);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void EveryPacketSlotRoundTripsAndOnlyChangesAreRecorded(int loadout)
    {
        var items = Empty();
        using var input = new InventoryPreviewInput(items, loadout, true, default);
        var frames = TerrariaPlayerInventoryService.EncodePreview(7, items, loadout, 0);
        var wires = Enumerable.Range(0, 139).Concat(Enumerable.Range(299, 40))
            .Concat(Enumerable.Range(499, 41)).Concat(Enumerable.Range(700, 40))
            .Concat(Enumerable.Range(900, 90)).ToArray();
        Assert.That(frames.Length, Is.EqualTo(7 + 12 * wires.Length));
        for (int i = 0; i < wires.Length; i++)
        {
            var payload = frames.AsSpan(7 + 12 * i + 3, 9);
            Assert.That(BinaryPrimitives.ReadInt16LittleEndian(payload[1..]), Is.EqualTo(wires[i]));
            input.Receive(PacketTypes.PlayerSlot, payload);
            Assert.That(input.HasChanges, Is.False);
            if (i >= Slots.Loadout1Armor && (i - Slots.Loadout1Armor) / 30 == loadout) continue;
            Send(input, wires[i], 9);
            Assert.That(input.ReadChanges()!.Changes.Single(), Is.EqualTo(new InventorySlotReplacement(i, 9, 1)));
            input.Receive(PacketTypes.PlayerSlot, payload);
        }
        Assert.That(input.ReadChanges(true)!.Changes, Is.Empty);
        Assert.That(input.ReadChanges(), Is.Null);
    }

    [Test]
    public void LoadoutChangesAreMappedToOriginalSetAndIncompleteDragsCannotFinish()
    {
        using var input = new InventoryPreviewInput(Empty(), 2, true, default);
        input.Receive(PacketTypes.SyncLoadout, [7, 1, 0, 0]);
        Send(input, 59, 9);
        Send(input, 980, 8);
        Send(input, 930, 0);
        Send(input, 58, 7);
        Assert.That(input.ReadChanges(true)!.CursorOccupied, Is.True);
        Send(input, 58, 0);
        Assert.That(input.ReadChanges(true)!.Changes, Is.EquivalentTo(new InventorySlotReplacement[]
            { new(Slots.Loadout2Armor, 9, 1), new(Slots.Dye, 8, 1) }));
        Assert.That(input.ReadChanges(), Is.Null);
    }

    [TestCase(139)]
    [TestCase(900)]
    [TestCase(990)]
    [TestCase(-1)]
    public void InvalidOrHiddenSlotsInvalidateTheEntireDraft(int wire)
    {
        using var input = new InventoryPreviewInput(Empty(), 0, true, default);
        Send(input, 20, 9);
        Send(input, wire, 9);
        Assert.That(input.ReadChanges(true), Is.Null);
    }

    [Test]
    public void ReadOnlyProjectionAndActivationCancellationPreventChanges()
    {
        using var lifetime = new CancellationTokenSource();
        using var input = new InventoryPreviewInput(Empty(), 0, false, lifetime.Token);
        Send(input, 20, 9);
        Assert.That(input.ReadChanges()!.Changes, Is.Empty);
        lifetime.Cancel();
        Assert.That(input.ReadChanges(true), Is.Null);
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
