using System.Buffers.Binary;
using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Hooking;
using Vega.Terraria.Players;
using Game = global::Terraria.Main;

namespace Vega.Terraria.Networking;

public sealed class TerrariaInboundPacketRates(IWorldGameplayEvents events, INetworkMetricsRecorder metrics,
    IGameThreadDispatcher dispatcher, TimeProvider? timeProvider = null) : IInboundPacketRateReader, IDisposable
{
    private static readonly PacketProcessingDecision Dropped = PacketProcessingDecision.Reject("packet.plugin_rate_policy");
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Window?[] connections = new Window[256];
    private long nextGeneration;
    private InventoryPreviews? previews;
    private SscDelivery? delivery;
    private bool attached;

    public long TimestampFrequency => clock.TimestampFrequency;

    internal void Attach(InventoryPreviews? inventoryPreviews = null, SscDelivery? ssc = null)
    {
        if (attached) return;
        previews = inventoryPreviews;
        delivery = ssc;
        Hooks.Netplay.ServerConnectionActivated += OnActivated;
        Hooks.Netplay.ServerConnectionClosed += OnClosed;
        Hooks.MessageBuffer.GetData += OnReceive;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached) return;
        Hooks.MessageBuffer.GetData -= OnReceive;
        Hooks.Netplay.ServerConnectionActivated -= OnActivated;
        Hooks.Netplay.ServerConnectionClosed -= OnClosed;
        Array.Clear(connections);
        previews = null;
        delivery = null;
        attached = false;
    }

    public InboundPacketRate? Read(ConnectionId connection, byte packetId) =>
        Find(connection.Slot)?.Sample(connection, packetId, clock, receive: false);

    private Window? Find(int slot) => (uint)slot < connections.Length ? Volatile.Read(ref connections[slot]) : null;

    private void OnActivated(int slot, ISocket socket)
    {
        if ((uint)slot < connections.Length)
            Volatile.Write(ref connections[slot], new Window(socket, clock.GetTimestamp(), Interlocked.Increment(ref nextGeneration)));
    }

    private void OnClosed(int slot, ISocket socket)
    {
        if (Find(slot) is { } window && ReferenceEquals(window.Socket, socket))
            Interlocked.CompareExchange(ref connections[slot], null, window);
    }

    private void OnReceive(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        int slot = args.Instance.whoAmI;
        if (Find(slot) is not { } window) return;
        var sample = window.Sample(new(slot), args.PacketId, clock, receive: true);
        if (args.Result == HookResult.Cancel) return;
        if ((PacketTypes)args.PacketId == PacketTypes.CustomServerAck && delivery is not null &&
            dispatcher.IsGameThread && delivery.Receive(slot, args))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (previews is { Active: true } &&
            (PacketTypes)args.PacketId is PacketTypes.PlayerSlot or PacketTypes.SyncLoadout or PacketTypes.CustomServerAck &&
            dispatcher.IsGameThread && NativeGameplayReadinessHooks.IsFullyConnected(slot))
        {
            var buffer = args.Instance.readBuffer;
            int offset = args.ReadOffset, length = args.GetPayloadLength();
            if ((uint)offset > (uint)buffer.Length || (uint)length > (uint)(buffer.Length - offset) ||
                previews.ConsumeInput(slot, (PacketTypes)args.PacketId, buffer.AsSpan(offset, length)))
            {
                args.Result = HookResult.Cancel;
                return;
            }
        }
        if (!events.HasInboundPolicies(args.PacketId)) return;
        var frame = Describe(sample with { IsInWorld = NativeGameplayReadinessHooks.IsFullyConnected(slot) },
            args.Instance.readBuffer, args.ReadOffset, args.GetPayloadLength(),
            (PacketTypes)args.PacketId is PacketTypes.TileSendSquare or PacketTypes.RemoveItemOwner or PacketTypes.SyncItemDespawn
                && dispatcher.IsGameThread);
        if (events.AllowsInbound(frame)) return;
        args.Result = HookResult.Cancel;
        metrics.RecordSecurityDecision(Dropped);
    }

    internal static InboundPacketFrame Describe(InboundPacketRate rate, byte[] buffer, int offset, int length,
        bool onGameThread = false)
    {
        var frame = new InboundPacketFrame(rate, length);
        if ((uint)offset > (uint)buffer.Length || (uint)length > (uint)(buffer.Length - offset)) return frame;
        switch ((PacketTypes)rate.PacketId)
        {
            case PacketTypes.TileSendSquare when onGameThread && rate.IsInWorld:
                return frame with { IsPurification = PurificationUpdate.Matches(rate.Connection.Slot, buffer.AsSpan(offset, length)) };
            case PacketTypes.RemoveItemOwner or PacketTypes.SyncItemDespawn when onGameThread && rate.IsInWorld:
                return frame with
                {
                    IsWorldItemAcknowledgement = IsWorldItemAcknowledgement(rate.PacketId, rate.Connection.Slot, buffer.AsSpan(offset, length))
                };
            case PacketTypes.Teleport when length > 0:
                // Only the low two operation bits identify an acknowledgement.
                // Do not materialize a Teleport object. Native validation still applies.
                return frame with { IsTeleportAcknowledgement = (buffer[offset] & 3) == (int)TeleportOperation.Acknowledge };
            case PacketTypes.ItemDrop when MultiplicityPacketProcessing.TryParseInboundPayload(
                rate.PacketId, buffer, offset, length, out var packet):
                return frame with { ItemIndex = packet.AsItemDropView().ItemIndex };
            case PacketTypes.LoadNetModule when length >= sizeof(ushort):
                return frame with { IsChatModule = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset, length)) ==
                    (ushort)NetworkModuleTypes.NetTextModule };
            default:
                return frame;
        }
    }

    internal static bool IsWorldItemAcknowledgement(int packetId, int playerSlot, ReadOnlySpan<byte> payload)
    {
        if ((uint)playerSlot >= Game.maxPlayers || payload.Length < sizeof(short)) return false;
        int index = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (index >= Game.maxItems || Game.item[index] is not { active: true } item ||
            item.playerIndexTheItemIsReservedFor != playerSlot) return false;

        // The client relinquishes ownership before sending either kind of release. A voluntary
        // release can cross the server request. Reassigning the same owner resets the age to zero.
        return packetId switch
        {
            (int)PacketTypes.RemoveItemOwner when payload is [_, _, 0 or 1] =>
                item.timeSinceTheItemHasBeenReservedForSomeone == -1 ||
                payload[2] == 0 && item.timeSinceTheItemHasBeenReservedForSomeone > 0,
            (int)PacketTypes.SyncItemDespawn => payload.Length == sizeof(short) && Game.timeItemSlotCannotBeReusedFor[index] <= 0,
            _ => false
        };
    }

    private sealed class Window(ISocket socket, long start, long generation)
    {
        public ISocket Socket { get; } = socket;
        private readonly int[] counts = new int[byte.MaxValue + 1];
        private int total;

        public InboundPacketRate Sample(ConnectionId connection, byte id, TimeProvider clock, bool receive)
        {
            lock (counts)
            {
                long now = clock.GetTimestamp();
                if (now - start >= clock.TimestampFrequency)
                {
                    if (!receive) return new(connection, id, 0, 0) { ConnectionGeneration = generation, Timestamp = now };
                    Array.Clear(counts);
                    start = now;
                    total = 0;
                }
                if (receive)
                {
                    if (counts[id] < int.MaxValue) counts[id]++;
                    if (total < int.MaxValue) total++;
                }
                return new(connection, id, counts[id], total) { ConnectionGeneration = generation, Timestamp = now };
            }
        }
    }
}
