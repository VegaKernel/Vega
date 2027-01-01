using Microsoft.Xna.Framework;
using NUnit.Framework;
using Terraria.ID;
using Terraria.Net;
using Terraria.Net.Sockets;
using Native = global::Terraria;
using TerrariaRuntime;
using Vega.Terraria.Hooking;

namespace Vega.Runtime.Tests;

public sealed class NativeMovementInterestHooksTests
{
    [Test, NonParallelizable]
    public void OnlyValidNearbyRelaysResetDistantHistory()
    {
        const int source = 1, target = 2;
        var players = global::Terraria.Main.player;
        var clients = global::Terraria.Netplay.Clients;
        var oldSource = players[source];
        var oldTarget = players[target];
        var oldSender = clients[source];
        var oldRemote = clients[target];
        var oldBuffer = global::Terraria.NetMessage.buffer[target];
        using var filter = new NativeMovementInterestHooks(1, () => true);
        bool suppressed = false;
        void Observe(ref Hooks.NetMessage.ReadOnlySendBytesContext bytes)
        {
            suppressed = bytes.Cancelled;
            bytes.Cancel();
        }
        try
        {
            players[source] = new() { active = true };
            players[target] = new() { active = true };
            clients[source] = new() { State = 10 };
            var remote = clients[target] = new() { Id = target, State = 10 };
            var buffer = global::Terraria.NetMessage.buffer[target] = new();
            filter.Attach();
            Hooks.NetMessage.SendBytesReadOnly += Observe;
            Hooks.NetMessage.InvokeSendData(new() { Event = HookEvent.Before, MsgType = MessageID.PlayerControls,
                RemoteClient = -1, IgnoreClient = source, Number = source });

            bool Suppressed(int distance, byte packet = MessageID.PlayerControls, byte controls = 0, byte velocity = 0,
                byte remaining = 0)
            {
                players[target].position.X = distance;
                byte[] bytes = new byte[packet == MessageID.ItemRotationAndAnimation ? 12 : 17];
                bytes[2] = packet;
                bytes[3] = source;
                bytes[4] = controls;
                bytes[5] = velocity;
                if (packet == MessageID.ItemRotationAndAnimation)
                {
                    bytes[8] = remaining;
                    bytes[10] = 30;
                }
                Hooks.NetMessage.InvokeSendBytes(remote.Socket, bytes, 0, bytes.Length, remote.ServerWriteCallBack, null, target);
                return suppressed;
            }
            for (int i = 0; i < 120; i++)
                Assert.That(Suppressed(i * 16), Is.False, "A nearby player must receive every movement update, even within one rate window.");
            Assert.That(Suppressed(4000), Is.False);
            Assert.That(Suppressed(4000), Is.True);
            Assert.That(buffer.spamCount, Is.EqualTo(-1));
            Assert.That(Suppressed(0, MessageID.SyncPlayer), Is.False);
            Assert.That(Suppressed(3200), Is.True);
            Assert.That(Suppressed(0), Is.False);
            Assert.That(Suppressed(3200), Is.False);
            Assert.That(Suppressed(4000), Is.False);
            Assert.That(Suppressed(4000), Is.True);
            Assert.That(Suppressed(4000, controls: 4, velocity: 4), Is.False);
            Assert.That(Suppressed(4000, controls: 4, velocity: 4), Is.True);
            Assert.That(Suppressed(4000, velocity: 4), Is.False);
            Assert.That(Suppressed(4000), Is.False, "Do not lose the stop transition.");

            const byte animation = MessageID.ItemRotationAndAnimation;
            Hooks.NetMessage.InvokeSendData(new() { Event = HookEvent.Before, MsgType = animation,
                RemoteClient = -1, IgnoreClient = source, Number = source });
            Assert.That(Suppressed(4000, animation, remaining: 29), Is.False);
            Assert.That(Suppressed(4000, animation, remaining: 23), Is.True);
            Assert.That(Suppressed(4000, animation, remaining: 27), Is.False, "New swing");
            players[source].selectedItemState.Select(1);
            Assert.That(Suppressed(4000, animation, remaining: 24), Is.False);
            Assert.That(Suppressed(4000, animation, remaining: 13), Is.True);
            Assert.That(Suppressed(4000, animation, remaining: 0), Is.False);
            Assert.That(Suppressed(0, animation, remaining: 20), Is.False);
            Assert.That(Suppressed(0, animation, remaining: 19), Is.False);
            Assert.That(Suppressed(4000, animation, remaining: 18), Is.False);
        }
        finally
        {
            Hooks.NetMessage.SendBytesReadOnly -= Observe;
            players[source] = oldSource;
            players[target] = oldTarget;
            clients[source] = oldSender;
            clients[target] = oldRemote;
            global::Terraria.NetMessage.buffer[target] = oldBuffer;
        }
    }

    [Test, NonParallelizable]
    public void NativeMovementBroadcastPreservesBorrowedBytesAndRecipientHookScopes()
    {
        const int source = 1, first = 2, second = 3;
        var oldBuffers = Native.NetMessage.buffer;
        var previousPlayer = Native.Main.player[source];
        var previousFirst = Native.Netplay.Clients[first];
        var previousSecond = Native.Netplay.Clients[second];
        int oldMode = Native.Main.netMode, oldLocal = Native.Main.myPlayer;
        bool oldDedicated = Native.Main.dedServ;
        var a = new MovementSocket();
        var b = new MovementSocket();
        bool nested = false, cancelFirst = false;
        int writerCalls = 0;
        void ObserveWriter(object? _, Hooks.NetMessage.CreatePacketWriterEventArgs args) => writerCalls++;
        void Observe(ref Hooks.NetMessage.ReadOnlySendBytesContext packet)
        {
            if (packet.RemoteClient != first || packet.Data[2] != MessageID.PlayerControls) return;
            if (cancelFirst) { packet.Cancel(); return; }
            if (nested) return;
            nested = true;
            Native.NetMessage.SendData(MessageID.PlayerControls, second, -1, null, source);
        }
        void Mutate(object? _, Hooks.NetMessage.SendBytesEventArgs packet)
        {
            if (packet.RemoteClient == first)
                packet.Data[packet.Offset + packet.Size - 1] ^= 0x7f;
        }
        void MutateGenerated(object? _, global::HookEvents.Terraria.NetMessage.SendPacketEventArgs packet)
        {
            if (packet.remoteClient == first)
                packet.data[^1] ^= 0x7f;
        }

        try
        {
            Native.Main.netMode = 2;
            Native.Main.myPlayer = 255;
            Native.Main.dedServ = true;
            Native.Main.player[source] = new Native.Player { whoAmI = source, active = true, position = new(100, 200) };
            Native.NetMessage.buffer = Enumerable.Range(0, 257).Select(i => new Native.MessageBuffer { whoAmI = i }).ToArray();
            foreach (var (slot, socket) in new[] { (first, a), (second, b) })
            {
                var client = new Native.RemoteClient { Id = slot };
                client.Activate(socket);
                client.State = 10;
                Native.Netplay.Clients[slot] = client;
                Native.NetMessage.buffer[slot].broadcast = true;
            }
            void Broadcast() => Native.NetMessage.SendData(MessageID.PlayerControls, -1, source, null, source);
            Hooks.NetMessage.SendBytesReadOnly += Observe;
            Broadcast();
            Assert.That(a.Packets, Has.Count.EqualTo(1));
            Assert.That(b.Packets, Has.Count.EqualTo(2), "Nested targeted send and outer broadcast both arrive.");
            Assert.That(a.Borrowed, Is.EqualTo(1));
            Assert.That(b.Borrowed, Is.EqualTo(2), "Nested scope must restore the outer borrowed buffer.");
            Assert.That(b.Packets.All(packet => packet.SequenceEqual(a.Packets[0])), Is.True);
            var expected = a.Packets[0];

            cancelFirst = true;
            Broadcast();
            Assert.That(a.Packets, Has.Count.EqualTo(1));
            Assert.That(b.Packets, Has.Count.EqualTo(3), "Cancellation is recipient-local.");

            cancelFirst = false;
            Hooks.NetMessage.SendBytes += Mutate;
            Broadcast();
            Assert.That(a.Packets[^1], Is.Not.EqualTo(expected));
            Assert.That(b.Packets[^1], Is.EqualTo(expected), "Mutable hooks see independently owned recipient bytes.");

            Hooks.NetMessage.SendBytes -= Mutate;
            global::HookEvents.Terraria.NetMessage.SendPacket += MutateGenerated;
            Broadcast();
            Assert.That(a.Packets[^1], Is.Not.EqualTo(expected));
            Assert.That(b.Packets[^1], Is.EqualTo(expected), "Generated mutable hooks are also recipient-local.");
            global::HookEvents.Terraria.NetMessage.SendPacket -= MutateGenerated;

            Hooks.NetMessage.CreatePacketWriter += ObserveWriter;
            Broadcast();
            Assert.That(writerCalls, Is.EqualTo(1));
            Assert.That(a.Packets[^1], Is.EqualTo(expected));
            Assert.That(b.Packets[^1], Is.EqualTo(expected), "Custom-writer subscribers keep the existing per-recipient fallback.");
        }
        finally
        {
            Hooks.NetMessage.SendBytesReadOnly -= Observe;
            Hooks.NetMessage.SendBytes -= Mutate;
            Hooks.NetMessage.CreatePacketWriter -= ObserveWriter;
            global::HookEvents.Terraria.NetMessage.SendPacket -= MutateGenerated;
            Native.Main.player[source] = previousPlayer;
            Native.Netplay.Clients[first] = previousFirst;
            Native.Netplay.Clients[second] = previousSecond;
            Native.NetMessage.buffer = oldBuffers;
            Native.Main.netMode = oldMode;
            Native.Main.myPlayer = oldLocal;
            Native.Main.dedServ = oldDedicated;
        }
    }

    private sealed class MovementSocket : ISocket, IBorrowedPacketSocket
    {
        public List<byte[]> Packets { get; } = [];
        public int Borrowed { get; private set; }
        public void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object? state)
        { Borrowed++; Packets.Add(packet.ToArray()); callback(state); }
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        { Packets.Add(data.AsSpan(offset, size).ToArray()); callback(state); }
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => throw new NotSupportedException();
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() { }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
    }

    [Test]
    public void DistantSamplesPreserveTransitionsAndResetWhenSlotsAreReused()
    {
        var sample = new NativeMovementInterestHooks.MovementSample();
        var distant = new Vector2(4000, 0);
        var boundary = new Vector2(3200, 0);
        Assert.That(sample.ShouldSend(default, distant, 0, false, 1, 1, 1, 20), Is.True);
        Assert.That(sample.ShouldSend(default, boundary, 0, false, 1, 1, 2, 20), Is.False);
        Assert.That(sample.ShouldSend(default, distant, 0, false, 1, 1, 21, 20), Is.True);
        Assert.That(sample.ShouldSend(default, distant, 1, false, 1, 1, 22, 20), Is.True);
        Assert.That(sample.ShouldSend(default, distant, 1, true, 1, 1, 23, 20), Is.True);
        Assert.That(sample.ShouldSend(new Vector2(0, 700), distant, 1, false, 1, 1, 24, 20), Is.True);
        Assert.That(sample.ShouldSend(default, distant, 1, false, 1, 2, 25, 20), Is.True);
        Assert.That(sample.ShouldSend(default, distant, 1, false, 2, 2, 26, 20), Is.True);
        Assert.That(sample.ShouldSend(default, default, 1, false, 2, 2, 27, 20), Is.True);
        Assert.That(sample.ShouldSend(default, boundary, 1, false, 2, 2, 28, 20), Is.True);
    }
}
