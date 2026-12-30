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
            if (args.MsgType == (int)PacketTypes.ItemDrop && args.RemoteClient == 0 && args.Number == index) corrected++;
            args.Result = HookResult.Cancel;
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

            // The owner logs out while a different, ready player moves next to the item.
            ready = false;
            Game.player[0].position.X = 900;
            item.FindOwner();
            Assert.That(item.timeSinceTheItemHasBeenReservedForSomeone, Is.EqualTo(-1));
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 2);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "invalid force flag");
            Reply(1, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "another player cannot release the reservation");
            Assert.That(releases, Is.Zero);
            explicitBlock = true;
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.Zero, "an explicit block must be respected");
            explicitBlock = false;
            Reply(0, PacketTypes.RemoveItemOwner, 0x8f, 1, 1);
            Assert.That(releases, Is.EqualTo(2));
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(255), "the server only requests release once");
            Game.player[0].position.X = 500;
            item.FindOwner();
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "do not assign the item back to the pending player");
            Reply(0, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.playerIndexTheItemIsReservedFor, Is.EqualTo(1), "no stale pickup allowed");
            Assert.That(corrected, Is.Zero);
            Reply(1, PacketTypes.SyncItemDespawn, 0x8f, 1);
            Assert.That(item.active, Is.False);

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
