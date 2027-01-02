using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Terraria.ID;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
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
public sealed class NativeItemPickupTests
{
    [Test]
    public void VanillaClientThatAlreadyReleasedAnItemNeedsAnOwnerReminderBeforeItCanReplyAgain()
    {
        const int index = 399;
        var old = (Game.netMode, Game.myPlayer, Game.item[index], Native.Netplay.Clients[0]);
        int acks = 0;
        void Capture(object? sender, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.MsgType == (int)PacketTypes.RemoveItemOwner && args.Number == index && args.Number2 == 1) acks++;
            args.Result = HookResult.Cancel;
        }
        var buffer = new Native.MessageBuffer { whoAmI = 0 };
        void Receive(TerrariaPacket packet)
        {
            using var stream = new MemoryStream(buffer.readBuffer);
            packet.ToStream(stream);
            buffer.GetData(2, (int)stream.Position - 2, out _);
        }
        try
        {
            Game.netMode = 1;
            Game.myPlayer = 0;
            Native.Netplay.Clients[0] = new Native.RemoteClient { Id = 0 };
            var item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock))
            {
                whoAmI = index, playerIndexTheItemIsReservedFor = 0
            };
            Hooks.NetMessage.SendData += Capture;
            var request = new RemoveItemOwner { ItemIndex = index };
            Receive(request);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));
            Receive(request);
            Assert.That(acks, Is.EqualTo(1), "the client ignores a second request when no longer the owner");
            Receive(new ItemOwner { ItemId = index, PlayerId = 0 });
            Receive(request);
            Assert.That(acks, Is.EqualTo(2));
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));
        }
        finally
        {
            Hooks.NetMessage.SendData -= Capture;
            (Game.netMode, Game.myPlayer, Game.item[index], Native.Netplay.Clients[0]) = old;
        }
    }

    [Test]
    public void UnreadyCharactersCannotStrandWorldItemsOrConsumeThem()
    {
        const int index = 399;
        var old = (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter, Game.item[index], Game.timeItemSlotCannotBeReusedFor[index]);
        var players = Game.player.ToArray();
        var clients = Native.Netplay.Clients.ToArray();
        var buffers = Native.NetMessage.buffer.ToArray();
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        var logger = new StructuredOperationsLogger([]);
        var metrics = new NetworkMetricsCounter();
        var events = new WorldGameplayEventHub();
        var registry = new TerrariaConnectionMetadataRegistry();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, registry);
        using var rates = new TerrariaInboundPacketRates(events, metrics, dispatcher);
        bool ready = true;
        var rooms = new SceneVisibilityRuntime();
        using var gate = new NativeGameplayReadinessHooks(boundary, player => ready || player.Id.Slot == 1, logger, true,
            rooms, WorldId.Primary);
        using var security = new NativePlayerPacketSecurityHooks(
            new PacketProcessorPipeline<PacketView>([new WorldItemSyncSanityPolicy(ItemID.Count, PrefixID.Count),
                new SceneEntityInteractionAuthorityPolicy(rooms, WorldId.Primary, boundary)]),
            registry, logger, metrics, new BoundedSecuritySignalStore());

        int corrected = 0, releases = 0, pickups = 0;
        var requests = new List<PacketTypes>();
        bool explicitBlock = false;
        using var releaseFilter = events.SubscribeInboundPolicy((byte)PacketTypes.RemoveItemOwner, frame =>
        {
            if (frame.IsWorldItemAcknowledgement) releases++;
            return !explicitBlock;
        });
        using var pickupFilter = events.SubscribeInboundPolicy((byte)PacketTypes.SyncItemDespawn, frame =>
        {
            if (frame.IsWorldItemAcknowledgement) pickups++;
            return true;
        });
        void Capture(object? sender, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event == HookEvent.Before && args.RemoteClient == 0 && args.Number == index &&
                (PacketTypes)args.MsgType is PacketTypes.ItemOwner or PacketTypes.RemoveItemOwner)
                requests.Add((PacketTypes)args.MsgType);
            if (args.MsgType == (int)PacketTypes.ItemDrop && args.RemoteClient == 0 && args.Number == index) corrected++;
            args.Result = HookResult.Cancel;
        }
        static void Advance(int ticks)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < ticks; i++) Hooks.Main.NotifyDedicatedTickCompleted(timer);
        }
        static void Reply(int slot, PacketTypes type, params byte[] data)
        {
            var buffer = Native.NetMessage.buffer[slot];
            buffer.readBuffer[2] = (byte)type;
            data.CopyTo(buffer.readBuffer, 3);
            buffer.GetData(2, data.Length + 1, out _);
        }

        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = (2, 255, true, true);
            Game.timeItemSlotCannotBeReusedFor[index] = 0;
            dispatcher.RunTick();
            rates.Attach();
            boundary.Attach();
            gate.Attach();
            security.Attach();
            Hooks.NetMessage.SendData += Capture;
            Array.Clear(Game.player);
            for (int i = 0; i < 2; i++)
            {
                Game.player[i] = new Native.Player { name = $"player-{i}", whoAmI = i, active = true, position = new(500 + i * 40, 500) };
                Native.NetMessage.buffer[i] = new Native.MessageBuffer { whoAmI = i, broadcast = true };
                var client = Native.Netplay.Clients[i] = new Native.RemoteClient { Id = i };
                var socket = new TcpSocket();
                client.Activate(socket);
                Hooks.Netplay.NotifyServerConnectionActivated(client, socket);
                client.State = 10;
                Hooks.Netplay.NotifyServerPlayerEnteringWorld(i);
                Assert.That(boundary.TryGet(new(i), out _), Is.True);
            }
            var item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero);

            // The same player remains closest after logging out. Vanilla would keep
            // selecting them forever, even though only the second player may pick it up.
            ready = false;
            item.FindOwner();
            Assert.That(requests, Is.Empty);
            item.timeToKeepReservation = 10;
            Advance(100);
            Assert.That(requests, Is.Empty, "respect the original reservation delay");
            item.timeToKeepReservation = 0;
            Advance(100);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.RemoveItemOwner }));
            Assert.That(item.timeSinceTheItemHasBeenReservedForSomeone, Is.EqualTo(-1));
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 2);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "invalid force flag");
            Reply(1, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "another player cannot release the reservation");
            Assert.That(releases, Is.Zero);
            Advance(199);
            Assert.That(requests, Has.Count.EqualTo(1));
            Advance(1);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.RemoveItemOwner, PacketTypes.RemoveItemOwner }),
                "silence is not evidence of a release and must never trigger re-granting the item");
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero);
            requests.Clear();
            explicitBlock = true;
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Advance(200);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.ItemOwner, PacketTypes.RemoveItemOwner }),
                "a client that already relinquished ownership ignores a bare repeat request");
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "an explicit block must be respected");
            explicitBlock = false;
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(releases, Is.EqualTo(2));
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "do not assign the item back to the pending player");
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "no stale pickup allowed");
            Assert.That(corrected, Is.Zero);
            Reply(1, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.active, Is.False);
            requests.Clear();
            Advance(300);
            Assert.That(requests, Is.Empty, "a completed pickup must not be retried");

            // A reservation was issued while the old character was ready, then the
            // client predicted a pickup during logout. Keep the item and repair its view.
            ready = true;
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero);
            ready = false;
            Game.timeItemSlotCannotBeReusedFor[index] = 1;
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "ignore old acknowledgements during slot cooldown");
            Game.timeItemSlotCannotBeReusedFor[index] = 0;
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.active, Is.True);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));
            Assert.That(corrected, Is.EqualTo(1));
            Assert.That(pickups, Is.EqualTo(2));
            Game.player[1].dead = true;
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255), "no eligible players");
            Assert.That(item.timeToKeepReservation, Is.Positive);
            ready = true;
            item.timeToKeepReservation = 0;
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "eligible after login");

            using var room = rooms.CreateSandbox(WorldId.Primary, "loot", "test", Guid.NewGuid(), new(30, 30, 10, 10), 2, default);
            var join = new PlayerSessionOpened(PlayerSessionId.New(), new(1), "player-1", DateTimeOffset.UtcNow);
            rooms.OpenSession(WorldId.Primary, join);
            Assert.That(room.TryEnter(SceneSessionObserver.From(join)), Is.True);
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.active, Is.True, "a previously reserved item is now inside an arena");
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));
            Assert.That(corrected, Is.EqualTo(2));
            Game.player[1].dead = false;
            item.timeToKeepReservation = 0;
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "skip the closer non-member");
            Reply(1, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.active, Is.False);

            room.Dispose();
            // The nearest visible player must be able to run the client pickup code.
            Game.player[0].ghost = true;
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "ghost cannot collect loot");
            Game.player[0].ghost = false;
            Native.Netplay.Clients[0].State = 9;
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "joining client cannot answer a reservation");
            Native.Netplay.Clients[0].State = 10;

            // A voluntary release can be rejected before the server ever asks for it.
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            item.timeSinceTheItemHasBeenReservedForSomeone = 12;
            explicitBlock = true;
            requests.Clear();
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 0);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero);
            Advance(100);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.ItemOwner }), "correct only the existing reservation");
            requests.Clear();
            Advance(100);
            Assert.That(requests, Is.Empty, "do not continually grant ownership");

            item.FindOwner(forceAssignToServer: true);
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            requests.Clear();
            using (rooms.CreateSandbox(WorldId.Primary, "hidden", "test", Guid.NewGuid(), new(30, 30, 10, 10), 2, default))
            {
                Advance(200);
                Assert.That(requests, Does.Not.Contain(PacketTypes.ItemOwner), "respect scene visibility");
            }
            requests.Clear();
            Advance(200);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.ItemOwner, PacketTypes.RemoveItemOwner }),
                "restore a rejected release once the original owner can see the item again");

            // The client released locally, but the reply did not reach the server.
            explicitBlock = false;
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            Advance(300);
            item.FindOwner(forceAssignToServer: true);
            requests.Clear();
            Advance(200);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.ItemOwner, PacketTypes.RemoveItemOwner }));
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "no transfer until the current owner replies");
            Assert.That(corrected, Is.EqualTo(2), "never recreate the item on the client");
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255));

            // A matching stack arrived without its despawn. Do not re-grant this reservation.
            item.FindOwner();
            Game.player[0].inventory[1] = new Native.Item(ItemID.DirtBlock);
            item.FindOwner(forceAssignToServer: true);
            requests.Clear();
            Advance(200);
            Assert.That(requests, Is.EqualTo(new[] { PacketTypes.RemoveItemOwner }));
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero);
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Advance(300);
            Assert.That(item.active, Is.False);
            Assert.That(requests, Has.Count.EqualTo(1));

            // A different item in the same native slot must never inherit a retry.
            item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock)) { whoAmI = index, position = new(500, 500) };
            item.FindOwner();
            item.FindOwner(forceAssignToServer: true);
            Assert.That(item.timeSinceTheItemHasBeenReservedForSomeone, Is.EqualTo(-1));
            explicitBlock = true;
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            requests.Clear();
            Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.StoneBlock))
            {
                whoAmI = index, playerIndexTheItemIsReservedFor = 0, timeSinceTheItemHasBeenReservedForSomeone = -1
            };
            Advance(300);
            Assert.That(requests, Is.Empty);

            Game.item[index] = item;
            var client0 = Native.Netplay.Clients[0];
            Assert.That(boundary.TryGet(new(0), out var first), Is.True);
            Hooks.Netplay.NotifyServerConnectionClosed(client0, client0.Socket);
            var replacement = new TcpSocket();
            client0.Activate(replacement);
            Hooks.Netplay.NotifyServerConnectionActivated(client0, replacement);
            client0.State = 10;
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(0);
            Assert.That(boundary.TryGet(new(0), out var second), Is.True);
            Assert.That(second!.SessionId, Is.Not.EqualTo(first!.SessionId));
            Advance(300);
            Assert.That(requests, Is.Empty, "never repeat the previous session's request to a new connection");
        }
        finally
        {
            Hooks.NetMessage.SendData -= Capture;
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter, Game.item[index], Game.timeItemSlotCannotBeReusedFor[index]) = old;
            players.CopyTo(Game.player, 0);
            clients.CopyTo(Native.Netplay.Clients, 0);
            buffers.CopyTo(Native.NetMessage.buffer, 0);
        }
    }
}
