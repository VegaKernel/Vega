using Multiplicity.Packets;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Accounts;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;
using Native = global::Terraria;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Terraria.Hooking;

// Game-thread only. The client echoes message 165 in order. This is a delivery
// barrier, not proof that a client is honest or that its HP values are valid.
internal sealed class SscDelivery(TerrariaPlayerBoundary players, IPlayerAccountSessionService accounts,
    IGameThreadDispatcher dispatcher, IOperationsLogger logger)
{
    internal sealed class Receipt
    {
        internal int Token { get; private set; }
        private long started;
        private bool repeated;

        internal void Issue(long now)
        {
            if (Token == 0) started = now;
            // Inventory previews use single-byte markers. Never reuse a retry token.
            int value;
            do value = Random.Shared.Next(128, int.MaxValue); while (value == Token);
            Token = value;
        }

        internal bool Matches(ReadOnlySpan<byte> bytes)
        {
            int n = Token;
            if (n == 0) return false;
            foreach (byte b in bytes)
            {
                if (n == 0 || (byte)((n & 127) | (n >= 128 ? 128 : 0)) != b) return false;
                n >>= 7;
            }
            return n == 0;
        }

        internal bool Expired(long now) => Token != 0 && now - started >= 10_000;
        internal bool NeedsRetry(long now)
        {
            if (Token == 0 || repeated || now - started < 5000 || Expired(now)) return false;
            return repeated = true;
        }
    }

    private sealed record Pending(PlayerSnapshot Player, PlayerAccountBinding? Binding, ISocket Socket)
    {
        internal readonly Receipt Marker = new();
        internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Pending?[] pending = new Pending[255];
    private int count;

    internal Task<bool> Begin(PlayerSnapshot player, PlayerAccountBinding? binding)
    {
        dispatcher.AssertGameThread();
        int slot = player.Id.Slot;
        if ((uint)slot >= pending.Length || Native.Netplay.Clients[slot]?.Socket is not { } socket ||
            player.SessionId is null) return Task.FromResult(false);
        Complete(slot, false);
        var entry = pending[slot] = new(player, binding, socket);
        count++;
        if (NativeGameplayReadinessHooks.IsFullyConnected(slot)) Send(slot, entry);
        return entry.Done.Task;
    }

    internal void Entered(int slot, ISocket socket)
    {
        if (pending[slot] is { } entry && ReferenceEquals(entry.Socket, socket) && Current(slot, entry)) Send(slot, entry);
    }

    private bool Current(int slot, Pending entry) =>
        ReferenceEquals(Native.Netplay.Clients[slot]?.Socket, entry.Socket) &&
        players.TryGet(entry.Player.Id, out var live) && live?.SessionId == entry.Player.SessionId &&
        (entry.Binding is not { } binding || accounts.TryGetBinding(live!, out var actual) && actual == binding);

    private void Send(int slot, Pending entry)
    {
        entry.Marker.Issue(Environment.TickCount64);
        Native.NetMessage.TrySendData((int)PacketTypes.CustomServerAck, slot, -1, null, entry.Marker.Token);
    }

    internal bool Receive(int slot, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        var buffer = args.Instance.readBuffer;
        int offset = args.ReadOffset, length = args.GetPayloadLength();
        if (length is < 2 or > 5 || (uint)offset > (uint)buffer.Length || length > buffer.Length - offset) return false;
        return Receive(slot, buffer.AsSpan(offset, length));
    }

    internal bool Receive(int slot, ReadOnlySpan<byte> payload)
    {
        if ((uint)slot >= pending.Length || pending[slot] is not { } entry || !entry.Marker.Matches(payload)) return false;
        if (Current(slot, entry) && NativeGameplayReadinessHooks.IsFullyConnected(slot))
        {
            Complete(slot, true);
            var player = Native.Main.player[slot];
            logger.Log(OperationsLogLevel.Information, "ssc", ServerText($"{entry.Player.Name} [{slot}] SSC confirmed, HP {player.statLife}/{player.statLifeMax}."));
        }
        return true;
    }

    internal void Tick(TimeSpan elapsed)
    {
        if (count == 0) return;
        long now = Environment.TickCount64;
        for (int slot = 0; slot < pending.Length; slot++)
        {
            if (pending[slot] is not { } entry) continue;
            if (!Current(slot, entry)) { Complete(slot, false); continue; }
            if (entry.Marker.Expired(now))
            {
                Complete(slot, false);
                logger.Log(OperationsLogLevel.Warning, "ssc", ServerText($"SSC acknowledgement timed out for slot {slot}."));
                Native.Netplay.Clients[slot].RequestTermination(GetText("Character synchronization timed out. Reconnect."));
            }
            else if (entry.Marker.NeedsRetry(now))
            {
                Networking.NetworkDeliveryMetrics.CharacterRetries.Add(1);
                TerrariaSandboxSscCharacterAdapter.SyncCharacter(Native.Main.player[slot], broadcast: false);
                Send(slot, entry);
            }
        }
    }

    private void Complete(int slot, bool ok)
    {
        if (pending[slot] is not { } current) return;
        pending[slot] = null;
        count--;
        current.Done.TrySetResult(ok);
    }

    internal void CancelAll()
    {
        for (int slot = 0; slot < pending.Length; slot++) Complete(slot, false);
    }
}
