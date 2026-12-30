using NUnit.Framework;
using Multiplicity.Packets;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Networking;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Operations.Logging;
using Vega.Operations.Metrics;
using Vega.Terraria.Networking;
using Vega.Terraria.Hooking;
using Vega.Terraria.Threading;
using Game = global::Terraria.Main;
using Native = global::Terraria;
using Terraria.ID;

namespace Vega.Runtime.Tests;

[NonParallelizable]
public sealed class InboundPacketRateTests
{
    [Test]
    public void PurificationIsClassifiedOnTheGameThreadAndPersistsAsNativeWorldData()
    {
        const int slot = 4;
        var old = (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY, Game.statusText, Game.rand);
        var oldWorld = Game.tile;
        var oldPlayer = Game.player[slot];
        var clients = Native.Netplay.Clients;
        var oldClients = clients.ToArray();
        var buffers = Native.NetMessage.buffer;
        var oldBuffers = buffers.ToArray();
        var events = new WorldGameplayEventHub();
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        using var rates = new TerrariaInboundPacketRates(events, new NetworkMetricsCounter(), dispatcher);
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY) = (2, 255, true, 192, 64);
            Game.rand = new Native.Utilities.UnifiedRandom(3);
            Native.Framing.Initialize();
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(192, 64));
            for (int i = 0; i < clients.Length; i++) clients[i] = new Native.RemoteClient { Id = i };
            Array.Fill(buffers, new Native.MessageBuffer());
            var buffer = buffers[slot] = new Native.MessageBuffer { whoAmI = slot, broadcast = true };
            var player = Game.player[slot] = new Native.Player { active = true, whoAmI = slot, position = new(160, 160) };
            player.inventory[0] = new Native.Item { type = ItemID.Clentaminator };
            clients[slot].State = 10;
            rates.Attach();
            Hooks.Netplay.NotifyServerConnectionActivated(clients[slot], new TcpSocket());
            dispatcher.RunTick();
            int accepted = 0;
            const byte message = (byte)PacketTypes.TileSendSquare;
            using var hook = events.SubscribeInboundPolicy(message, frame =>
            {
                if (!frame.IsPurification) return false;
                accepted++;
                return true;
            });
            var rate = new InboundPacketRate(new(slot), message, 1, 1) { IsInWorld = true };
            byte[] square = [10, 0, 10, 0, 1, 1, 0, 1, 0, 0, 1, 0];
            bool Classified(byte[] data) => TerrariaInboundPacketRates.Describe(rate, data, 0, data.Length, true).IsPurification;
            var tile = Game.tile[10, 10];
            tile.active(true);
            tile.type = TileID.Crimstone;
            Assert.That(Classified(square), Is.True);
            Assert.That(TerrariaInboundPacketRates.Describe(rate, square, 0, square.Length).IsPurification, Is.False);
            Assert.That(Classified(square[..^1]) || Classified([.. square, 0]), Is.False);
            foreach (var (index, value) in new (int, byte)[] { (4, 2), (5, 2), (7, 17), (8, 1), (9, 1), (10, 7) })
            {
                byte[] changed = [.. square];
                changed[index] = value;
                Assert.That(Classified(changed), Is.False, $"unexpected field at {index}");
            }
            player.inventory[0].type = ItemID.CopperPickaxe;
            Assert.That(Classified(square), Is.False);
            player.inventory[0].type = ItemID.Clentaminator2;
            player.position.X = 170 * 16;
            Assert.That(Classified(square), Is.False);
            player.position.X = 160;
            tile.wall = 81;
            Assert.That(Classified([10, 0, 10, 0, 1, 1, 0, 5, 0, 0, 203, 0, 64, 0]), Is.True);
            Assert.That(Classified([10, 0, 10, 0, 1, 1, 0, 5, 0, 0, 1, 0, 64, 0]), Is.False);
            buffer.readBuffer[2] = message;
            byte[] wall = [10, 0, 10, 0, 1, 1, 0, 5, 0, 0, 203, 0, 64, 0];
            wall.CopyTo(buffer.readBuffer, 3);
            buffer.GetData(2, 1 + wall.Length, out _);
            Assert.That((int)tile.wall, Is.EqualTo(64));
            wall[10] = 1;
            wall.CopyTo(buffer.readBuffer, 3);
            buffer.GetData(2, 1 + wall.Length, out _);
            Assert.That((int)tile.type, Is.EqualTo(TileID.Stone));
            for (int x = 11; x < 40; x++)
            {
                var target = Game.tile[x, 10];
                target.active(true);
                target.type = x % 2 == 0 ? TileID.Crimstone : TileID.Ebonstone;
                square[0] = (byte)x;
                square.CopyTo(buffer.readBuffer, 3);
                buffer.GetData(2, 1 + square.Length, out _);
                Assert.That((int)target.type, Is.EqualTo(TileID.Stone));
            }
            Assert.That(accepted, Is.EqualTo(31));
            using var stream = new MemoryStream();
            Native.IO.WorldFile.SaveWorldTiles(new BinaryWriter(stream));
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(192, 64));
            stream.Position = 0;
            Native.IO.WorldFile.LoadWorldTiles(new BinaryReader(stream), Game.tileFrameImportant);
            Assert.That((int)Game.tile[10, 10].wall, Is.EqualTo(64));
            for (int x = 10; x < 40; x++)
                Assert.That(Game.tile[x, 10].active() && Game.tile[x, 10].type == TileID.Stone, Is.True);
        }
        finally
        {
            NativeTileTestGrid.Set(oldWorld);
            Game.player[slot] = oldPlayer;
            oldClients.CopyTo(clients, 0);
            oldBuffers.CopyTo(buffers, 0);
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY, Game.statusText, Game.rand) = old;
        }
    }

    [TestCase(PacketTypes.RemoveItemOwner)]
    [TestCase(PacketTypes.SyncItemDespawn)]
    public void OnlyTheLiveOwnersOneShotReplyQualifiesForRateRelief(PacketTypes type)
    {
        const int slot = 4, index = 399;
        var original = Game.item[index];
        var timer = Game.timeItemSlotCannotBeReusedFor[index];
        try
        {
            var item = Game.item[index] = new Native.WorldItem(new Native.Item(ItemID.DirtBlock))
            {
                whoAmI = index, playerIndexTheItemIsReservedFor = slot, timeSinceTheItemHasBeenReservedForSomeone = -1
            };
            Game.timeItemSlotCannotBeReusedFor[index] = 0;
            var rate = new InboundPacketRate(new(slot), (byte)type, 1, 1) { IsInWorld = true };
            byte[] buffer = [9, 0x8f, 1, 1, 9];
            int length = type == PacketTypes.RemoveItemOwner ? 3 : 2;
            bool Matches() => TerrariaInboundPacketRates.Describe(rate, buffer, 1, length, true).IsWorldItemAcknowledgement;
            Assert.That(Matches(), Is.True);
            Assert.That(TerrariaInboundPacketRates.Describe(rate, buffer, 1, length).IsWorldItemAcknowledgement, Is.False);
            Assert.That(TerrariaInboundPacketRates.Describe(rate with { IsInWorld = false }, buffer, 1, length, true)
                .IsWorldItemAcknowledgement, Is.False);
            Assert.That(TerrariaInboundPacketRates.Describe(rate, buffer, 1, length - 1, true).IsWorldItemAcknowledgement, Is.False);
            Assert.That(TerrariaInboundPacketRates.Describe(rate, buffer, 1, length + 1, true).IsWorldItemAcknowledgement, Is.False);
            buffer[1]++;
            Assert.That(Matches(), Is.False, "drop sentinel");
            buffer[1]--;
            item.playerIndexTheItemIsReservedFor = slot + 1;
            Assert.That(Matches(), Is.False, "foreign owner");
            item.playerIndexTheItemIsReservedFor = slot;
            if (type == PacketTypes.RemoveItemOwner)
            {
                buffer[3] = 2;
                Assert.That(Matches(), Is.False, "noncanonical flag");
                buffer[3] = 0;
                Assert.That(Matches(), Is.True, "voluntary release crossed a server request");
                item.timeSinceTheItemHasBeenReservedForSomeone = 0;
                Assert.That(Matches(), Is.False, "duplicate after immediate reassignment");
                item.timeSinceTheItemHasBeenReservedForSomeone = 15;
                Assert.That(Matches(), Is.True, "client released before the server requested it");
                buffer[3] = 1;
                Assert.That(Matches(), Is.False, "no pending release");
                item.timeSinceTheItemHasBeenReservedForSomeone = -1;
            }
            else
            {
                Game.timeItemSlotCannotBeReusedFor[index] = 1;
                Assert.That(Matches(), Is.False, "slot reuse cooldown");
                Game.timeItemSlotCannotBeReusedFor[index] = 0;
            }
            item.TurnToAir();
            Assert.That(Matches(), Is.False, "already removed");
        }
        finally
        {
            Game.item[index] = original;
            Game.timeItemSlotCannotBeReusedFor[index] = timer;
        }
    }

    [Test]
    public void InboundDetailsAreBoundedAndDoNotExposeUnrelatedPayloads()
    {
        var bytes = new byte[32];
        var rate = new InboundPacketRate(new(3), (byte)PacketTypes.Teleport, 1, 1) { IsInWorld = true };
        bytes[1] = (byte)TeleportOperation.Acknowledge;
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 12).IsTeleportAcknowledgement, Is.True);
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 0).IsTeleportAcknowledgement, Is.False);
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 32).IsTeleportAcknowledgement, Is.False);
        bytes[1] = 2;
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 12).IsTeleportAcknowledgement, Is.False);
        bytes[1] = (byte)NetworkModuleTypes.NetTextModule;
        rate = rate with { PacketId = (byte)PacketTypes.LoadNetModule };
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 2).IsChatModule, Is.True);
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 1).IsChatModule, Is.False);
        rate = rate with { PacketId = (byte)PacketTypes.ItemDrop };
        bytes[1] = 144;
        bytes[2] = 1;
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 24).ItemIndex, Is.EqualTo(400));
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 2).ItemIndex, Is.Null);
        rate = rate with { PacketId = (byte)PacketTypes.PlayerUpdate };
        Assert.That(TerrariaInboundPacketRates.Describe(rate, bytes, 1, 24), Is.EqualTo(new InboundPacketFrame(rate, 24)));
    }

    [Test]
    public async Task BroadcastRestrictionsPreserveDirectSendsTeleportAndConsoleAndRetireOnUnload()
    {
        var events = new WorldGameplayEventHub();
        var logger = new StructuredOperationsLogger([]);
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        using var hooks = new NativeGameplayEventHooks(new("test"), events, dispatcher, logger);
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), logger) { World = new(Events: events) },
            new("Fixture.Broadcast", Path.GetTempPath()));
        static HookResult? Send(PacketTypes packet, int target) =>
            Hooks.NetMessage.InvokeSendData(new Hooks.NetMessage.SendDataEventArgs
            {
                Event = HookEvent.Before, MsgType = (int)packet, RemoteClient = target, IgnoreClient = -1
            });
        hooks.Attach();
        Assert.That(Send(PacketTypes.PlayerUpdate, -1), Is.Not.EqualTo(HookResult.Cancel));
        Assert.That(events.SharedChestLootEnabled, Is.False);
        scope.World.Chests.EnableSharedLoot();
        Assert.That(events.SharedChestLootEnabled, Is.True);
        var seen = new List<WorldBroadcast>();
        scope.Packets.AllowBroadcast(message => { seen.Add(message); return false; });
        Assert.That(Send(PacketTypes.PlayerUpdate, -1), Is.EqualTo(HookResult.Cancel));
        Assert.That(Send(PacketTypes.PlayerUpdate, 4), Is.Not.EqualTo(HookResult.Cancel));
        Assert.That(Send(PacketTypes.Teleport, -1), Is.Not.EqualTo(HookResult.Cancel));
        Assert.That(Hooks.NetMessage.InvokePlayerAnnounce(global::Terraria.Localization.NetworkText.FromLiteral("join"),
            default, -1, 3, -1, -1), Is.True);
        Assert.That(seen, Is.EqualTo(new WorldBroadcast[] { new((byte)PacketTypes.PlayerUpdate), new(null) }));
        await scope.DisposeAsync();
        Assert.That(events.SharedChestLootEnabled, Is.False);
        Assert.That(Send(PacketTypes.PlayerUpdate, -1), Is.Not.EqualTo(HookResult.Cancel));
    }

    [Test]
    public async Task FaultyBroadcastFilterCannotInterruptDeliveryOrSurviveUnload()
    {
        var events = new WorldGameplayEventHub();
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new StructuredOperationsLogger([])) { World = new(Events: events) },
            new("Fixture.BroadcastFault", Path.GetTempPath()));
        int calls = 0;
        scope.Packets.AllowBroadcast(_ =>
        {
            calls++;
            throw new InvalidOperationException("Test broadcast fault");
        });
        var update = new WorldBroadcast((byte)PacketTypes.PlayerUpdate);
        Assert.That(events.AllowsBroadcast(update), Is.True);
        Assert.That(calls, Is.EqualTo(1));
        await scope.DisposeAsync();
        Assert.That(events.AllowsBroadcast(update), Is.True);
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task PacketConfigKeysResolveOnlySingleNamesForTheActivePlugin()
    {
        await using var plugin = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new StructuredOperationsLogger([])),
            new("Fixture.PacketNames", Path.GetTempPath()));
        var packets = plugin.Packets;
        Assert.That(packets.TryGetId(" playerUPDATE ", out byte movement), Is.True);
        Assert.That(movement, Is.EqualTo(global::Terraria.ID.MessageID.PlayerControls));
        Assert.That(packets.GetName(movement), Is.EqualTo("PlayerUpdate"));
        Assert.That(packets.TryGetId("PlayerSlot", out byte slot), Is.True);
        Assert.That(slot, Is.EqualTo(5));
        foreach (string? key in new[] { null, "", "Missing", "13", "PlayerInfo,PlayerSlot", "PlayerSlot\0" })
            Assert.That(packets.TryGetId(key, out _), Is.False);
        Assert.That(packets.GetName(255), Is.Null);
        await plugin.DisposeAsync();
        Assert.That(packets.GetName(movement), Is.Null);
        Assert.That(packets.TryGetId("PlayerUpdate", out _), Is.False);
    }

    [Test]
    public void MessageIdFiltersAreWorldLocalAndCanOnlyRestrict()
    {
        var world = new WorldGameplayEventHub();
        var otherWorld = new WorldGameplayEventHub();
        var rate = new InboundPacketRate(new(9), 13, 1, 1);
        int calls = 0;
        using var filter = world.SubscribeInboundPolicy(13, _ => { calls++; return true; });
        using (world.SubscribePolicy<InboundPacketRate>(_ => false))
            Assert.That(world.AllowsInbound(new(rate, 12)), Is.False);
        Assert.That(otherWorld.AllowsInbound(new(rate, 12)), Is.True);
        Assert.That(world.AllowsInbound(new(rate with { PacketId = 14 }, 12)), Is.True);
        Assert.That(calls, Is.Zero);
        Assert.That(world.AllowsInbound(new(rate, 12)), Is.True);
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task NativeIngressCountsEveryIdAndScopesDropsToTheCurrentConnectionAndPlugin()
    {
        var clock = new Clock();
        var events = new WorldGameplayEventHub();
        var metrics = new NetworkMetricsCounter();
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        using var rates = new TerrariaInboundPacketRates(events, metrics, dispatcher, clock);
        await using var plugin = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new StructuredOperationsLogger([]))
            {
                World = new(Events: events),
                PacketRates = rates
            },
            new("Fixture.PacketPolicy", Path.GetTempPath()));
        const byte movement = global::Terraria.ID.MessageID.PlayerControls;
        var client = new global::Terraria.RemoteClient { Id = 3 };
        var other = new global::Terraria.RemoteClient { Id = 4 };
        var oldSocket = new TcpSocket();
        var newSocket = new TcpSocket();
        var buffer = new global::Terraria.MessageBuffer();
        bool Receive(int slot, byte id, int payloadLength = 0)
        {
            buffer.whoAmI = slot;
            int start = 0, readOffset = 1, length = 1 + payloadLength, type = id;
            return Hooks.MessageBuffer.InvokeGetData(buffer, ref id, ref readOffset, ref start, ref length, ref type,
                global::Terraria.ID.MessageID.Count);
        }

        bool wasDedicated = global::Terraria.Main.dedServ;
        try
        {
            global::Terraria.Main.dedServ = true;
            rates.Attach();
            Hooks.Netplay.NotifyServerConnectionActivated(client, oldSocket);
            Hooks.Netplay.NotifyServerConnectionActivated(other, new TcpSocket());
            for (int i = 0; i <= byte.MaxValue; i++) Receive(3, (byte)i);
            long originalGeneration = plugin.Packets.Read(new(3), movement)!.Value.ConnectionGeneration;
            Assert.That(originalGeneration, Is.Positive);
            Assert.That(plugin.Packets.TimestampFrequency, Is.EqualTo(1000));
            for (int i = 0; i <= byte.MaxValue; i++)
                Assert.That(plugin.Packets.Read(new(3), (byte)i), Is.EqualTo(new InboundPacketRate(new(3), (byte)i, 1, 256) { ConnectionGeneration = originalGeneration }));
            Assert.That(Receive(3, 255), Is.False, "Unknown IDs still follow the native rejection path.");
            plugin.Packets.AllowInbound(p => p.PacketId != movement || p.TypeCount <= 1);
            Assert.That(Receive(3, movement), Is.False, "Installing a policy must preserve earlier traffic.");
            Assert.That(Receive(3, movement), Is.False);
            Assert.That(plugin.Packets.Read(new(3), movement)!.Value.TypeCount, Is.EqualTo(3));
            Assert.That(Receive(4, movement), Is.True);
            Assert.That(metrics.Read().RejectedInboundPackets, Is.EqualTo(2));
            const byte chest = global::Terraria.ID.MessageID.RequestChestOpen;
            var frames = new List<InboundPacketFrame>();
            plugin.Packets.AllowInbound(chest, frame => { frames.Add(frame); return frame.PayloadLength == 4; });
            Assert.That(Receive(4, movement), Is.False);
            Assert.That(Receive(4, chest, 4), Is.True);
            Assert.That(Receive(4, chest, 5), Is.False);
            Assert.That(frames.Select(f => (f.Rate.Connection, f.Rate.PacketId, f.Rate.TypeCount, f.PayloadLength)),
                Is.EqualTo(new[] { (new ConnectionId(4), chest, 1, 4), (new ConnectionId(4), chest, 2, 5) }));
            clock.Milliseconds = 999;
            Assert.That(Receive(3, movement), Is.False);
            clock.Milliseconds = 1000;
            Assert.That(plugin.Packets.Read(new(3), movement)!.Value.TotalCount, Is.Zero);
            Assert.That(plugin.Packets.Read(new(3), movement)!.Value.Timestamp, Is.EqualTo(1000));
            Assert.That(Receive(3, movement), Is.True);
            Assert.That(Receive(3, movement), Is.False);

            Hooks.Netplay.NotifyServerConnectionActivated(client, newSocket);
            Hooks.Netplay.NotifyServerConnectionClosed(client, oldSocket);
            Assert.That(plugin.Packets.Read(new(3), movement)!.Value.ConnectionGeneration, Is.Not.EqualTo(originalGeneration));
            Assert.That(Receive(3, movement), Is.True);
            Assert.That(Receive(3, movement), Is.False);
            await plugin.DisposeAsync();
            Assert.That(Receive(4, chest, 5), Is.True);
            Assert.That(frames, Has.Count.EqualTo(2));
            Assert.That(Receive(3, movement), Is.True);
            Assert.That(rates.Read(new(3), movement)!.Value.TypeCount, Is.EqualTo(3));
            Hooks.Netplay.NotifyServerConnectionClosed(client, newSocket);
            Assert.That(rates.Read(new(3), movement), Is.Null);
        }
        finally { global::Terraria.Main.dedServ = wasDedicated; }
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
}
