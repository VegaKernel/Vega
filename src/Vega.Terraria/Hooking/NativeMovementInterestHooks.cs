using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria.Net.Sockets;
using TerrariaRuntime;

namespace Vega.Terraria.Hooking;

internal sealed class NativeMovementInterestHooks(int updatesPerSecond, Func<bool> isGameThread) : IDisposable
{
    private const int Slots = 256;
    private const int MovementPacket = global::Terraria.ID.MessageID.PlayerControls;
    private const int AnimationPacket = global::Terraria.ID.MessageID.ItemRotationAndAnimation;
    private const int FullyConnected = (int)Networking.TerrariaConnectionState.FullyConnected;
    private const int NearRadius = 180 * 16;
    private const int DistantRadius = 220 * 16;
    private readonly long interval = Stopwatch.Frequency / updatesPerSecond;
    private readonly int[] generations = new int[Slots];
    private readonly MovementSample[]?[] samples = new MovementSample[Slots][];
    private readonly MovementSample[]?[] animations = new MovementSample[Slots][];
    private Hooks.NetMessage.SendDataEventArgs? relay;
    private long now;

    public void Attach()
    {
        Hooks.NetMessage.SendData += OnSendData;
        Hooks.NetMessage.SendBytesReadOnly += OnSendBytes;
        Hooks.Netplay.ServerConnectionActivated += OnActivated;
    }

    public void Dispose()
    {
        Hooks.NetMessage.SendData -= OnSendData;
        Hooks.NetMessage.SendBytesReadOnly -= OnSendBytes;
        Hooks.Netplay.ServerConnectionActivated -= OnActivated;
    }

    private void OnActivated(int slot, ISocket socket)
    {
        if ((uint)slot < Slots) Interlocked.Increment(ref generations[slot]);
    }

    private void OnSendData(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (!isGameThread()) return;
        relay = null;
        if (args.Event != HookEvent.Before || args.Result == HookResult.Cancel || args.MsgType is not (MovementPacket or AnimationPacket) ||
            args.RemoteClient >= 0 || args.IgnoreClient != args.Number || (uint)args.Number >= Slots ||
            global::Terraria.Netplay.Clients[args.Number]?.State != FullyConnected) return;
        relay = args;
        now = Stopwatch.GetTimestamp();
    }

    private void OnSendBytes(ref Hooks.NetMessage.ReadOnlySendBytesContext args)
    {
        if (relay is not { } current || !isGameThread()) return;

        int source = current.Number, target = args.RemoteClient;
        if ((uint)source >= Slots || (uint)target >= Slots) return;
        if (global::Terraria.Main.player[source] is not { active: true } origin ||
            global::Terraria.Main.player[target] is not { active: true } viewer) return;
        var history = current.MsgType == MovementPacket ? samples : animations;
        var row = history[source];
        bool near = viewer.netCameraTarget.HasValue || Vector2.DistanceSquared(origin.position, viewer.position) < NearRadius * NearRadius;
        // A nearby recipient with no distant history needs neither packet inspection nor a state change.
        if (near && (row is null || !row[target].Distant)) return;
        FilterTrackedMovement(ref args, current, origin, viewer, near, history);
    }

    private void FilterTrackedMovement(ref Hooks.NetMessage.ReadOnlySendBytesContext args,
        Hooks.NetMessage.SendDataEventArgs current, global::Terraria.Player origin, global::Terraria.Player viewer,
        bool near, MovementSample[]?[] history)
    {
        if (args.Cancelled || current.Result == HookResult.Cancel ||
            (current.MsgType == MovementPacket ? args.Size < 17 : args.Size != 12)) return;
        int source = current.Number, target = args.RemoteClient;
        var data = args.Data;
        if (data[2] != current.MsgType || data[3] != source ||
            global::Terraria.Netplay.Clients[target] is not { State: FullyConnected } remote ||
            !ReferenceEquals(args.Socket, remote.Socket)) return;
        if (near)
        {
            history[source]![target].MarkNear();
            return;
        }
        if (!ReferenceEquals(args.Callback.Target, remote) ||
            args.Callback.Method.Name != nameof(global::Terraria.RemoteClient.ServerWriteCallBack)) return;

        var row = history[source] ??= new MovementSample[Slots];
        ref var sample = ref row[target];
        long state;
        bool special;
        if (current.MsgType == AnimationPacket)
        {
            // Protocol 329: rotation, remaining ticks, total ticks. Preserve a new swing even
            // when it starts before the previous sampling interval has elapsed.
            short remaining = BinaryPrimitives.ReadInt16LittleEndian(data[8..]);
            short total = BinaryPrimitives.ReadInt16LittleEndian(data[10..]);
            state = ((long)total << 32) | (uint)origin.selectedItem;
            special = remaining <= 0 || remaining >= total || remaining > sample.LastAnimation;
            sample.LastAnimation = remaining;
        }
        else
        {
            // A direction change or a stop may be the last update we receive.
            state = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) | ((long)data[8] << 32);
            special = (data[6] & 0x40) != 0 || (data[7] & 0x38) != 0;
        }
        if (!sample.ShouldSend(origin.position, viewer.position, state, special,
                Volatile.Read(ref generations[source]), Volatile.Read(ref generations[target]), now, interval))
        {
            Networking.NetworkDeliveryMetrics.DistantCoalesced.Add(1);
            args.Cancel();
            args.Callback(args.State);
        }
    }

    internal struct MovementSample
    {
        private Vector2 lastPosition;
        private long lastStamp;
        private long lastState;
        private int sourceGeneration;
        private int targetGeneration;
        internal short LastAnimation;
        public bool Distant { get; private set; }

        public void MarkNear() => Distant = false;

        public bool ShouldSend(Vector2 origin, Vector2 viewer, long state, bool special,
            int sourceSession, int targetSession, long stamp, long intervalTicks)
        {
            bool sameSession = lastStamp != 0 && sourceSession == sourceGeneration && targetSession == targetGeneration;
            int radius = sameSession && Distant ? NearRadius : DistantRadius;
            bool far = Vector2.DistanceSquared(origin, viewer) >= radius * radius;
            bool send = !far || !sameSession || !Distant || special || state != lastState ||
                Vector2.DistanceSquared(lastPosition, origin) >= 640 * 640 || stamp - lastStamp >= intervalTicks;
            if (!send) return false;
            lastPosition = origin;
            lastStamp = stamp;
            lastState = state;
            sourceGeneration = sourceSession;
            targetGeneration = targetSession;
            Distant = far;
            return true;
        }
    }
}
