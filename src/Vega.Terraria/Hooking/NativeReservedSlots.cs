using Terraria.ID;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Terraria.Networking;
using static Vega.Contracts.Localization.VegaText;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

// World requests and tick callbacks are serialized by Terraria's game loop. Workers only see immutable identity data.
internal sealed class NativeReservedSlots(int reserved, TerrariaConnectionMetadataRegistry metadata,
    Func<string, ConnectionMetadataSnapshot, CancellationToken, ValueTask<bool>> verify, IOperationsLogger logger) : IDisposable
{
    private const int MaxPending = 8;
    private readonly Dictionary<int, Lookup> pending = [];
    private readonly Native.MessageBuffer replay = new();
    private ISocket? approved;
    private sealed record Lookup(ISocket Socket, string Name, ConnectionMetadataSnapshot Identity,
        CancellationTokenSource Timeout, Task<bool> Result)
    {
        public bool Rejected { get; set; }
    }

    public void Attach()
    {
        replay.readBuffer[0] = MessageID.RequestWorldData;
        Hooks.MessageBuffer.GetData += OnPacket;
        Hooks.Main.DedicatedTickCompleted += OnTick;
    }

    public void Dispose()
    {
        Hooks.MessageBuffer.GetData -= OnPacket;
        Hooks.Main.DedicatedTickCompleted -= OnTick;
        foreach (var item in pending.Values)
        {
            item.Timeout.Cancel();
            _ = item.Result.ContinueWith(_ => item.Timeout.Dispose(), TaskScheduler.Default);
        }
        pending.Clear();
    }

    private void OnPacket(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (args.Result == HookResult.Cancel || args.PacketId is not (MessageID.RequestWorldData or
            (byte)Multiplicity.Packets.PacketTypes.TileGetSection or MessageID.PlayerSpawn)) return;
        int slot = args.Instance.whoAmI;
        if ((uint)slot >= Native.Main.maxPlayers || Native.Netplay.Clients[slot] is not { State: < 2 } client) return;
        if (args.PacketId is (byte)Multiplicity.Packets.PacketTypes.TileGetSection or MessageID.PlayerSpawn)
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (client.State != 1 || client.Status != Native.RemoteClient.ConnStatus.Active)
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (pending.TryGetValue(slot, out var previous))
        {
            args.Result = HookResult.Cancel;
            if (!ReferenceEquals(client.Socket, previous.Socket)) Reject(slot);
            return;
        }
        int occupied = 0;
        foreach (var other in Native.Netplay.Clients)
            if (other is { State: >= 2 } && other.IsConnected()) occupied++;
        if (occupied >= Native.Main.maxNetPlayers)
        {
            args.Result = HookResult.Cancel;
            Native.NetMessage.BootPlayer(slot, Native.Localization.NetworkText.FromLiteral(GetText("Server is full.")));
            return;
        }
        if (ReferenceEquals(client.Socket, approved) || occupied < Native.Main.maxNetPlayers - reserved) return;
        args.Result = HookResult.Cancel;
        if (pending.Count >= MaxPending || args.GetPayloadLength() != 0)
        {
            Reject(slot);
            return;
        }
        var socket = client.Socket;
        string name = Native.Main.player[slot].name;
        var identity = Snapshot(slot, socket);
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        pending.Add(slot, new(socket, name, identity, timeout, Task.Run(async () =>
        {
            try { return await verify(name, identity, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return false; }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Warning, "admission", ServerText("Reserved slot lookup failed."), ex);
                return false;
            }
        })));
    }

    private ConnectionMetadataSnapshot Snapshot(int slot, ISocket socket) =>
        metadata.Snapshot(slot, NativePlayerPacketSecurityHooks.GetRemoteEndpoint(socket), TerrariaConnectionState.ProtocolAccepted);

    private void OnTick(TimeSpan duration)
    {
        if (pending.Count == 0) return;
        foreach (var (slot, item) in pending)
        {
            if (!item.Result.IsCompleted && !item.Timeout.IsCancellationRequested) continue;
            var client = Native.Netplay.Clients[slot];
            bool current = client is { State: 1, Status: Native.RemoteClient.ConnStatus.Active } && ReferenceEquals(client.Socket, item.Socket) && client.IsConnected();
            bool expired = item.Timeout.IsCancellationRequested;
            if (item.Result.IsCompleted)
            {
                pending.Remove(slot);
                item.Timeout.Dispose();
            }
            if (!current || item.Rejected) continue;
            if (expired || !item.Result.IsCompletedSuccessfully || !item.Result.Result ||
                Native.Main.player[slot].name != item.Name || Snapshot(slot, item.Socket) != item.Identity)
            {
                item.Rejected = true;
                Reject(slot);
                continue;
            }
            // Re-enter the normal packet path, including whitelist and transfer admission checks.
            approved = item.Socket;
            replay.whoAmI = slot;
            try { replay.GetData(0, 1, out _); }
            finally { approved = null; }
        }
    }

    private static void Reject(int slot) => Native.NetMessage.BootPlayer(slot,
        Native.Localization.NetworkText.FromLiteral(GetText("Only reserved slots are available.")));
}
