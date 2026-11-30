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
    Func<string, ConnectionMetadataSnapshot, CancellationToken, ValueTask<bool>>? verify,
    Func<string, ConnectionMetadataSnapshot, CancellationToken, ValueTask<PacketProcessingDecision>>? admission, IOperationsLogger logger) : IDisposable
{
    private readonly SemaphoreSlim reads = new(8, 8);
    private readonly Dictionary<int, Lookup> pending = [];
    private readonly Native.MessageBuffer replay = new();
    private Lookup? approved;
    private sealed record Lookup(ISocket Socket, string Name, ConnectionMetadataSnapshot Identity,
        bool CheckedReservation, CancellationTokenSource Timeout, Task<PacketProcessingDecision> Result)
    {
        public bool Rejected { get; set; }
    }

    public void Attach()
    {
        replay.readBuffer[0] = MessageID.RequestWorldData;
        Hooks.MessageBuffer.GetData += OnPacket;
        Hooks.Main.DedicatedTickCompleted += OnTick;
        Native.Main.OnTickForThirdPartySoftwareOnly += OnIdle;
    }

    public void Dispose()
    {
        Hooks.MessageBuffer.GetData -= OnPacket;
        Hooks.Main.DedicatedTickCompleted -= OnTick;
        Native.Main.OnTickForThirdPartySoftwareOnly -= OnIdle;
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
        bool needsReservation = occupied >= Native.Main.maxNetPlayers - reserved;
        if (approved is { } completed && ReferenceEquals(client.Socket, completed.Socket) &&
            (!needsReservation || completed.CheckedReservation)) return;
        if (!needsReservation && admission is null) return;
        args.Result = HookResult.Cancel;
        if (args.GetPayloadLength() != 0)
        {
            Reject(slot);
            return;
        }
        var socket = client.Socket;
        string name = Native.Main.player[slot].name;
        var identity = Snapshot(slot, socket);
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        pending.Add(slot, new(socket, name, identity, needsReservation, timeout,
            Task.Run(() => CheckAsync(name, identity, needsReservation, timeout.Token))));
    }

    private async Task<PacketProcessingDecision> CheckAsync(string name, ConnectionMetadataSnapshot identity, bool needsReservation, CancellationToken token)
    {
        await reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var decision = admission is null ? PacketProcessingDecision.Allow : await admission(name, identity, token).ConfigureAwait(false);
            if (decision.Kind != PacketDecisionKind.Allow) return decision;
            return !needsReservation || verify is not null && await verify(name, identity, token).ConfigureAwait(false)
                ? PacketProcessingDecision.Allow : PacketProcessingDecision.Reject("admission.reserved");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Log(OperationsLogLevel.Warning, "admission", ServerText("World admission lookup failed."), ex);
            return PacketProcessingDecision.Reject("admission.unavailable");
        }
        finally { reads.Release(); }
    }

    private ConnectionMetadataSnapshot Snapshot(int slot, ISocket socket) =>
        metadata.Snapshot(slot, NativePlayerPacketSecurityHooks.GetRemoteEndpoint(socket), TerrariaConnectionState.ProtocolAccepted);

    private void OnIdle()
    {
        if (!Native.Netplay.HasFullyConnectedClients) OnTick(default);
    }

    private void OnTick(TimeSpan duration)
    {
        if (pending.Count == 0) return;
        foreach (var (slot, item) in pending.ToArray())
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
            if (expired || !item.Result.IsCompletedSuccessfully || item.Result.Result.Kind != PacketDecisionKind.Allow ||
                Native.Main.player[slot].name != item.Name || Snapshot(slot, item.Socket) != item.Identity)
            {
                item.Rejected = true;
                Reject(slot, item.Result.IsCompletedSuccessfully ? item.Result.Result : null);
                continue;
            }
            // Replay only the verified socket and identity. Terraria still owns the transition into the world.
            approved = item;
            replay.whoAmI = slot;
            try { replay.GetData(0, 1, out _); }
            finally { approved = null; }
        }
    }

    private static void Reject(int slot, PacketProcessingDecision? decision = null) => Native.NetMessage.BootPlayer(slot,
        Native.Localization.NetworkText.FromLiteral(decision?.DisconnectMessage ?? (decision?.Reason switch
        {
            "admission.reserved" => GetText("Only reserved slots are available."),
            "admission.whitelist" => GetText("This server requires a whitelisted IP address."),
            "admission.whitelist_unavailable" => GetText("The shared whitelist is temporarily unavailable. Contact the server operator."),
            _ => GetText("World admission could not be verified. Please reconnect.")
        })));
}
