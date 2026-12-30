using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class NativePlayerPacketSecurityHooksTests
{
    [Test]
    public void InFlightGameplayIsDistinctFromAdmissionAndRequiresTheActualTrustedTransport()
    {
        var registry = new TerrariaConnectionMetadataRegistry();
        registry.ConfigureDimensions(["127.0.0.1"]);
        Assert.That(registry.IsDimensionsTransport("127.0.0.1:1002"), Is.True);
        Assert.That(registry.IsDimensionsTransport("192.0.2.5:1002"), Is.False);
        Assert.That(registry.IsDimensionsTransport(null), Is.False);
        foreach (var type in new[] { PacketTypes.ProjectileNew, PacketTypes.ProjectileDestroy, PacketTypes.CustomServerAck })
            Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, type, []), Is.True);
        foreach (var type in new[] { PacketTypes.Placeholder, PacketTypes.PlayerSlot, PacketTypes.PlayerInfo, PacketTypes.PlayerBuff })
            Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, type, []), Is.False);
        Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, PacketTypes.LoadNetModule, [1, 0, 0, 0]), Is.True);
        Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, PacketTypes.LoadNetModule, [2, 0]), Is.False);
        Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, PacketTypes.LoadNetModule, [1]), Is.False);
    }

    [Test]
    public void OldWorldStateIsDiscardedWithoutMaskingJoinPackets()
    {
        foreach (var (type, length) in new[] {
            (PacketTypes.ClientSyncedInventory, 0), (PacketTypes.UpdateMinionTarget, 9),
            (PacketTypes.MinionAttackTargetUpdate, 3), (PacketTypes.SyncProjectileTrackers, 13),
            (PacketTypes.RequestTileEntityInteraction, 5), (PacketTypes.ChestOpen, 7),
            (PacketTypes.TogglePvp, 2), (PacketTypes.TeamChangeFromUI, 2), (PacketTypes.DoorUse, 6),
            (PacketTypes.PlayerAnimation, 9), (PacketTypes.EffectHeal, 3), (PacketTypes.EffectMana, 3),
            (PacketTypes.PlayerAddBuff, 7), (PacketTypes.PlayerDodge, 2), (PacketTypes.NpcHurtByDebuff, 3),
            (PacketTypes.ItemUseSound, 1), (PacketTypes.RequestSection, 4) })
        {
            var payload = new byte[length];
            Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, type, payload), Is.True, type.ToString());
            Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.FullyConnected, type, payload), Is.False, type.ToString());
        }

        foreach (var type in new[] { PacketTypes.ConnectRequest, PacketTypes.PlayerInfo, PacketTypes.PlayerSlot,
            PacketTypes.ContinueConnecting2, PacketTypes.TileGetSection, PacketTypes.PlayerSpawn, PacketTypes.PlayerHp,
            PacketTypes.PlayerMana, PacketTypes.PlayerBuff, PacketTypes.SyncLoadout, PacketTypes.PasswordSend,
            PacketTypes.Placeholder, PacketTypes.ClientUUID, PacketTypes.SocialHandshake, PacketTypes.HostToken,
            PacketTypes.PlayerPlatformInfo, PacketTypes.NpcItemStrike, (PacketTypes)255 })
            Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, type, []), Is.False, type.ToString());

        Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
                TerrariaConnectionState.ProtocolAccepted, PacketTypes.ClientSyncedInventory, [1]), Is.False);
    }

    [TestCase(TerrariaConnectionState.PasswordChallenge, false)]
    [TestCase(TerrariaConnectionState.AwaitingHello, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, true)]
    [TestCase(TerrariaConnectionState.SendingWorld, true)]
    [TestCase(TerrariaConnectionState.FullyConnected, false)]
    public void InventoryMarkerMayOnlyBeDiscardedDuringJoin(TerrariaConnectionState state, bool expected) =>
        Assert.That(NativePlayerPacketSecurityHooks.IsInFlightGameplay(
            state, PacketTypes.ClientSyncedInventory, []), Is.EqualTo(expected));

    [TestCase(TerrariaConnectionState.PasswordChallenge, PacketTypes.Ping, 0, false)]
    [TestCase(TerrariaConnectionState.AwaitingHello, PacketTypes.Ping, 0, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.Ping, 0, true)]
    [TestCase(TerrariaConnectionState.WorldRequested, PacketTypes.Ping, 0, true)]
    [TestCase(TerrariaConnectionState.SendingWorld, PacketTypes.Ping, 0, true)]
    [TestCase(TerrariaConnectionState.FullyConnected, PacketTypes.Ping, 0, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.Ping, 1, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.Placeholder, 0, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.PlayerUpdate, 0, false)]
    public void OnlyEmptyHeartbeatsDuringWorldHandshakeAreDiscarded(
        TerrariaConnectionState state, PacketTypes type, int length, bool ignored) =>
        Assert.That(NativePlayerPacketSecurityHooks.IsJoiningPing(state, (byte)type, length), Is.EqualTo(ignored));

    [TestCase((int)TerrariaConnectionState.AwaitingHello, PacketTypes.PlayerHp, false)]
    [TestCase((int)TerrariaConnectionState.FullyConnected - 1, PacketTypes.PlayerMana, false)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PlayerHp, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.NpcStrike, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.NpcTalk, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.CatchNPC, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.RequestNPCBuffRemoval, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.UpdateNPCName, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.UpdateNPCHome, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.NpcAddBuff, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PlayerSlot, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.SyncLoadout, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.ItemDrop, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.SyncItemsWithShimmerDeprecated, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.SyncItemPosition, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.ProjectileDestroy, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.Tile, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.DoorUse, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PaintTile, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.SignNew, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.SyncChestSize, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.TELeashedEntityAnchorPlaceItem, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PlayerTeleportPortal, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.LiquidSet, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PlaceTileEntity, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.MassWireOperation, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.HitSwitch, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.WeaponsRackTryPlacing, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.FoodPlatterTryPlacing, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.TEDeadCellsDisplayJar, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected + 1, PacketTypes.ProjectileNew, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketTypes.PlayerSpawn, false)]
    public void GameplaySecurityStartsOnlyAfterVanillaConnectionCompletes(
        int connectionState,
        PacketTypes packetType,
        bool expected)
    {
        Assert.That(
            NativePlayerPacketSecurityHooks.ShouldApplySecurity(
                (TerrariaConnectionState)connectionState,
                (byte)packetType),
            Is.EqualTo(expected));
    }

    [TestCase(TerrariaConnectionState.AwaitingHello, PacketTypes.PlayerSlot, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.PlayerSlot, true)]
    [TestCase(TerrariaConnectionState.SendingWorld, PacketTypes.SyncLoadout, true)]
    [TestCase(TerrariaConnectionState.FullyConnected, PacketTypes.PlayerSlot, false)]
    [TestCase(TerrariaConnectionState.ProtocolAccepted, PacketTypes.ItemDrop, false)]
    public void InitialInventoryUsesOnlyItsStructuralPolicy(TerrariaConnectionState state, PacketTypes type, bool expected) =>
        Assert.That(NativePlayerPacketSecurityHooks.ShouldApplyPreWorldInventory(state, (byte)type), Is.EqualTo(expected));

    [TestCase((int)TerrariaConnectionState.PasswordChallenge, PacketDecisionKind.Reject, true)]
    [TestCase((int)TerrariaConnectionState.ProtocolAccepted, PacketDecisionKind.Reject, true)]
    [TestCase((int)TerrariaConnectionState.SendingWorld, PacketDecisionKind.Violation, true)]
    [TestCase((int)TerrariaConnectionState.FullyConnected, PacketDecisionKind.Reject, false)]
    [TestCase((int)TerrariaConnectionState.ProtocolAccepted, PacketDecisionKind.Allow, false)]
    public void RejectedHandshakePacketsTerminateOnlyPreLoginConnections(
        int connectionState,
        PacketDecisionKind decisionKind,
        bool expected)
    {
        Assert.That(
            NativePlayerPacketSecurityHooks.ShouldTerminateConnection(
                (TerrariaConnectionState)connectionState,
                decisionKind),
            Is.EqualTo(expected));
    }
}
