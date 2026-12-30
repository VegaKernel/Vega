using System.Diagnostics;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Networking;
using Vega.Core.Scenes;
using Vega.Operations.Logging;
using Vega.Operations.Metrics;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Threading;
using Game = global::Terraria.Main;
using Native = global::Terraria;

namespace Vega.Runtime.Tests;

[NonParallelizable]
public sealed class NativeArenaMovementTests
{
    private const int Slot = 1;
    private const int NpcSlot = 5;

    [Test]
    public void NativeMovementChecksWholeBodyAndAllowsOnlyOneOutstandingCorrection()
    {
        WithPlayer((player, room, observer) =>
        {
            PlayerUpdate Move(float x) => new() { PlayerId = Slot, PositionX = x, PositionY = 400 };
            Assert.That(Accept(Move(400)), Is.True);
            Assert.That(Accept(Move(640 - player.width)), Is.True);
            Assert.That(Accept(Move(640 - player.width + 0.5f)), Is.False);
            Assert.That(player.unacknowledgedTeleports, Is.EqualTo(1));
            Assert.That(Accept(new PlayerTeleportPortal { PlayerId = Slot, NewPositionX = 800, NewPositionY = 400 }), Is.False);
            Assert.That(Accept(new Teleport { TargetId = Slot, X = 800, Y = 400 }), Is.False);
            Assert.That(player.unacknowledgedTeleports, Is.EqualTo(1));
            var ack = new Teleport { Operation = TeleportOperation.Acknowledge, TargetId = Slot };
            Assert.That(Accept(ack), Is.True);
            var buffer = Native.NetMessage.buffer[Slot];
            buffer.GetData(2, ack.GetLength() + 1, out _);
            Assert.That(player.unacknowledgedTeleports, Is.Zero);
            Assert.That(Accept(new Teleport { TargetId = Slot, X = 430, Y = 410 }), Is.True);
            Assert.That(room.Leave(observer), Is.True);
            player.position.X = 800;
            Assert.That(Accept(Move(400)), Is.False, "The reservation also excludes non-members");
            Assert.That(Accept(Move(800)), Is.True);
            room.Dispose();
            Assert.That(Accept(Move(400)), Is.True);
        });
    }

    [Test]
    public void ServerMovementUsesOnlyAPositionFromTheCurrentStay()
    {
        WithPlayer((player, room, observer) =>
        {
            static void Tick() => Hooks.Main.NotifyDedicatedTickCompleted(Stopwatch.StartNew());
            Tick();
            player.position.X = 760;
            player.velocity.X = 4;
            Tick();
            Assert.That(player.position.X, Is.EqualTo(400));
            Assert.That(player.velocity.X, Is.Zero);
            Assert.That(room.Leave(observer), Is.True);
            Assert.That(room.TryEnter(observer), Is.True);
            player.position.X = 790;
            Tick();
            Assert.That(player.position.X, Is.EqualTo(790), "No old anchor after re-entry");
            player.position.X = 440;
            Tick();
            player.dead = true;
            Tick();
            player.dead = false;
            player.position.X = 780;
            Tick();
            Assert.That(player.position.X, Is.EqualTo(780), "No old anchor after death");
        });
    }

    [Test]
    public void NativeNpcRequestsCheckBothTheNpcAndTheDestination()
    {
        WithPlayer((player, room, observer) =>
        {
            var npc = Game.npc[NpcSlot] = new() { whoAmI = NpcSlot, active = true, position = new(800, 400) };
            Assert.That(Accept(new NpcTalk { PlayerId = Slot, NpcTalkTarget = NpcSlot }), Is.False);
            Assert.That(Accept(new NpcTalk { PlayerId = Slot, NpcTalkTarget = -1 }), Is.True);
            Assert.That(Accept(new CatchNPC { NpcId = NpcSlot }), Is.False);
            Assert.That(Accept(new UpdateNPCName { NpcId = NpcSlot }), Is.False);
            npc.position.X = 400;
            Assert.That(Accept(new NpcTalk { PlayerId = Slot, NpcTalkTarget = NpcSlot }), Is.True);
            Assert.That(Accept(new CatchNPC { NpcId = NpcSlot }), Is.True);
            Assert.That(Accept(new UpdateNPCName { NpcId = NpcSlot }), Is.True);
            Assert.That(Accept(new UpdateNPCHome { NpcId = NpcSlot, HomeTileX = 50, HomeTileY = 25 }), Is.False);
            Assert.That(Accept(new UpdateNPCHome { NpcId = NpcSlot, HomeTileX = 25, HomeTileY = 25 }), Is.True);
            Assert.That(Accept(new UpdateNPCHome { NpcId = NpcSlot, Homeless = 1 }), Is.True);
        });
    }

    private static bool Accept(TerrariaPacket packet)
    {
        var buffer = Native.NetMessage.buffer[Slot];
        using var wire = new MemoryStream(buffer.readBuffer);
        packet.ToStream(wire);
        byte id = buffer.readBuffer[2];
        int start = 2, offset = 3, length = (int)wire.Position - 2, type = id;
        return Hooks.MessageBuffer.InvokeGetData(buffer, ref id, ref offset, ref start, ref length, ref type,
            Native.ID.MessageID.Count);
    }

    private static void WithPlayer(Action<Native.Player, ISandboxScene, SceneSessionObserver> check)
    {
        var old = (Game.netMode, Game.dedServ, Game.myPlayer, Game.rightWorld, Game.bottomWorld,
            Game.player[Slot], Game.npc[NpcSlot], Native.Netplay.Clients[Slot], Native.NetMessage.buffer[Slot]);
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        var registry = new TerrariaConnectionMetadataRegistry();
        using var players = new TerrariaPlayerBoundary(dispatcher, registry);
        var rooms = new SceneVisibilityRuntime();
        using var security = new NativePlayerPacketSecurityHooks(
            new PacketProcessorPipeline<PacketView>([new SceneEntityInteractionAuthorityPolicy(rooms, WorldId.Primary, players)]),
            registry, new StructuredOperationsLogger([]), new NetworkMetricsCounter(), new BoundedSecuritySignalStore());
        using var movement = new NativeArenaMovement(rooms, players, WorldId.Primary);
        try
        {
            (Game.netMode, Game.dedServ, Game.myPlayer, Game.rightWorld, Game.bottomWorld) = (2, true, 255, 10000, 10000);
            dispatcher.RunTick();
            players.Opened += opened => rooms.OpenSession(WorldId.Primary, opened);
            players.Attach();
            security.Attach();
            movement.Attach();
            var player = Game.player[Slot] = new() { name = "arena", whoAmI = Slot, active = true, position = new(400, 400) };
            Native.NetMessage.buffer[Slot] = new() { whoAmI = Slot, broadcast = true };
            var client = Native.Netplay.Clients[Slot] = new Native.RemoteClient { Id = Slot };
            var socket = new TcpSocket();
            client.Activate(socket);
            Hooks.Netplay.NotifyServerConnectionActivated(client, socket);
            client.State = 10;
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(Slot);
            Assert.That(players.TryGet(new(Slot), out var snapshot), Is.True);
            var observer = new SceneSessionObserver(snapshot!.Id, snapshot.SessionId!.Value);
            using var room = rooms.CreateSandbox(WorldId.Primary, "room", "test", Guid.NewGuid(), new(20, 20, 20, 20), 1, default);
            Assert.That(room.TryEnter(observer), Is.True);
            check(player, room, observer);
        }
        finally
        {
            (Game.netMode, Game.dedServ, Game.myPlayer, Game.rightWorld, Game.bottomWorld,
                Game.player[Slot], Game.npc[NpcSlot], Native.Netplay.Clients[Slot], Native.NetMessage.buffer[Slot]) = old;
        }
    }
}
