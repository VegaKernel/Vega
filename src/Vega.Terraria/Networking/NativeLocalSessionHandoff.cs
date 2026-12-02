using System.Net.Sockets;
using Multiplicity.Packets;
using Terraria.ID;
using TerrariaRuntime;
using Vega.Contracts.Accounts;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;
using Native = global::Terraria;

namespace Vega.Terraria.Networking;

/// <summary>Game-thread owned source/target slot lifecycle for direct local handoff.
/// Neither IPC nor socket worker can touch authoritative Terraria state.</summary>
internal sealed class NativeLocalSessionHandoff(IGameThreadDispatcher dispatcher, TerrariaPlayerBoundary players,
    TerrariaConnectionMetadataRegistry metadata, IPlayerAccountSessionService accounts,
    ISandboxSscCharacterAdapter characters) : IDisposable
{
    private NativeTcpTransportHost? host;
    private readonly Dictionary<int, Target> targets = [];
    private readonly Native.MessageBuffer replay = new();
    private bool attached;

    internal sealed record Source(PlayerSnapshot Player, NativeTcpConnection Connection, PlayerAccountBinding? Binding,
        string Uuid, ClientPlatformInfo Platform, int Width, int Height);
    internal sealed record Released(Socket Socket, byte[] WorldReset);
    internal sealed class Target(int slot, NativeTcpConnection connection, string name, string uuid, string accountId)
    {
        public int Slot { get; } = slot;
        public NativeTcpConnection Connection { get; } = connection;
        public string Name { get; } = name;
        public string Uuid { get; } = uuid;
        public string AccountId { get; } = accountId;
        public bool Committed { get; set; }
        public bool PlayerInfo { get; set; }
        public bool SentSpawn { get; set; }
        public long Started { get; } = Environment.TickCount64;
    }

    internal void Attach(NativeTcpTransportHost transport)
    {
        host = transport;
        Hooks.MessageBuffer.GetData += FilterHandoffInput;
        Hooks.Main.DedicatedTickCompleted += Tick;
        Native.Main.OnTickForThirdPartySoftwareOnly += Idle;
        attached = true;
    }

    internal bool CanTransfer(PlayerSnapshot player)
    {
        dispatcher.AssertGameThread();
        return host is not null && players.TryGetSessionPlayer(player, out var live) &&
            string.Equals(live.name, player.Name, StringComparison.Ordinal) &&
            Native.Netplay.Clients[player.Id.Slot] is { State: 10, Socket: NativeTcpConnection connection } &&
            connection.CanStartReceive &&
            metadata.Snapshot(player.Id.Slot, player.RemoteEndpoint, TerrariaConnectionState.FullyConnected) is
            { ForwardingProvenance: ConnectionForwardingProvenance.Direct, ClientUuid: { } uuid } && ClientUuidToken.IsValid(uuid);
    }

    internal Source? Pause(PlayerSnapshot player, SandboxTransferTicket ticket)
    {
        if (!CanTransfer(player) || player.WorldId != ticket.OriginWorldId ||
            Native.Main.player[player.Id.Slot] is not { dead: false, chest: < 0 })
            return null;
        PlayerAccountBinding? binding = CurrentBinding(player);
        if (!MatchesIdentity(player.Name, binding, ticket.AccountId))
            return null;
        int slot = player.Id.Slot;
        var connection = (NativeTcpConnection)Native.Netplay.Clients[slot].Socket;
        var identity = metadata.Snapshot(slot, player.RemoteEndpoint, TerrariaConnectionState.FullyConnected);
        return connection.TryPauseForHandoff()
            ? new(player, connection, binding, identity.ClientUuid!, identity.Platform, Native.Main.maxTilesX, Native.Main.maxTilesY)
            : null;
    }

    private bool Current(Source source) => players.TryGetSessionPlayer(source.Player, out var live) &&
        live is { dead: false, chest: < 0 } &&
        Native.Netplay.Clients[source.Player.Id.Slot] is { State: 10 } client && ReferenceEquals(client.Socket, source.Connection) &&
        string.Equals(live.name, source.Player.Name, StringComparison.Ordinal) &&
        CurrentBinding(source.Player) == source.Binding &&
        metadata.Snapshot(source.Player.Id.Slot, source.Player.RemoteEndpoint, TerrariaConnectionState.FullyConnected) is
        { ForwardingProvenance: ConnectionForwardingProvenance.Direct, ClientUuid: { } uuid } &&
        string.Equals(uuid, source.Uuid, StringComparison.Ordinal);

    private PlayerAccountBinding? CurrentBinding(PlayerSnapshot player) =>
        accounts.TryGetBinding(player, out var binding) ? binding : null;

    private static bool MatchesIdentity(string name, PlayerAccountBinding? binding, string identity) =>
        string.Equals(binding?.AccountId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? $"guest:{name}",
            identity, StringComparison.Ordinal);

    internal Socket? ReadySocket(Source source)
    {
        dispatcher.AssertGameThread();
        if (!Current(source) || !source.Connection.ReadQuiescent) return null;
        int slot = source.Player.Id.Slot;
        Native.Netplay.Clients[slot]._isReading = false;
        // Do not move half of a TCP frame. The existing native packet pass may
        // retire complete buffered frames while receives are suspended.
        return Native.NetMessage.buffer[slot].totalData == 0 ? source.Connection.GetPausedSocket() : null;
    }

    internal string? Capture(Source source)
    {
        dispatcher.AssertGameThread();
        if (ReadySocket(source) is null) return null;
        var captured = characters.CaptureAsync(source.Player);
        return captured.IsCompletedSuccessfully && captured.Result is { Succeeded: true, Payload: { } payload } ? payload : null;
    }

    internal Released? Release(Source source, string? staged, Action markRetired)
    {
        dispatcher.AssertGameThread();
        if (ReadySocket(source) is null || source.Connection.OutboundSnapshot.OutstandingRequests != 0) return null;
        if (staged is not null)
        {
            var captured = characters.CaptureAsync(source.Player);
            if (!captured.IsCompletedSuccessfully || captured.Result is not { Succeeded: true, Payload: { } payload } ||
                !string.Equals(staged, payload, StringComparison.Ordinal)) return null;
        }
        byte[] reset = NativeClientWorldReset.Capture(source.Player.Id.Slot);
        Socket? detached = source.Connection.TryCommitHandoff();
        if (detached is null) return null;
        // From now on no source socket operation can reach the client. Native
        // termination owns leave events, session revocation and world cleanup.
        markRetired();
        Native.Netplay.Clients[source.Player.Id.Slot].RequestTermination("Transferred to another local world");
        return new(detached, reset);
    }

    internal bool IsRetired(Source source)
    {
        dispatcher.AssertGameThread();
        return !ReferenceEquals(Native.Netplay.Clients[source.Player.Id.Slot].Socket, source.Connection);
    }

    internal bool Resume(Source source)
    {
        dispatcher.AssertGameThread();
        if (!ReferenceEquals(Native.Netplay.Clients[source.Player.Id.Slot].Socket, source.Connection)) return true;
        if (!source.Connection.ReadQuiescent) return source.Connection.IsClosed;
        Native.Netplay.Clients[source.Player.Id.Slot]._isReading = false;
        return source.Connection.ResumeAfterHandoffAbort();
    }

    internal Target? Reserve(Socket socket, byte preferred, string name, string uuid, string accountId,
        int width, int height)
    {
        dispatcher.AssertGameThread();
        if (host is null || !Native.Main.dedServ || Native.Netplay.Clients is not { Length: > 0 } ||
            width != Native.Main.maxTilesX || height != Native.Main.maxTilesY || !ClientUuidToken.IsValid(uuid) ||
            string.IsNullOrWhiteSpace(name) || targets.Count >= 2) return null;
        // Prefer the original slot but allow the native packet-3 slot change.
        // A reserved Active slot cannot be reused by the normal native listener.
        int capacity = Math.Min(Native.Main.maxNetPlayers, Native.Main.maxPlayers);
        int slot = preferred < capacity && Native.Netplay.Clients[preferred].Status == Native.RemoteClient.ConnStatus.Free ? preferred : -1;
        if (slot < 0)
            for (int i = 0; i < capacity; i++)
                if (Native.Netplay.Clients[i].Status == Native.RemoteClient.ConnStatus.Free) { slot = i; break; }
        if (slot < 0 || targets.Values.Any(t => t.AccountId == accountId || string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) return null;
        foreach (var live in players.SnapshotOnlinePlayers())
        {
            if (string.Equals(live.Name, name, StringComparison.OrdinalIgnoreCase) ||
                accounts.TryGetBinding(live, out var bound) &&
                bound.AccountId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) == accountId) return null;
        }
        NativeTcpConnection? connection = host.CreateAccepted(socket);
        if (connection is null) return null;
        if (!connection.TryPauseForHandoff()) { connection.Close(); return null; }
        var target = new Target(slot, connection, name, uuid, accountId);
        var native = Native.Netplay.Clients[slot];
        native.Reset();
        native.Activate(connection);
        Hooks.Netplay.NotifyServerConnectionActivated(native, connection);
        targets.Add(slot, target);
        return target;
    }

    internal bool Activate(Target target, ClientPlatformInfo platform)
    {
        dispatcher.AssertGameThread();
        if (!targets.TryGetValue(target.Slot, out var current) || !ReferenceEquals(current, target) ||
            Native.Netplay.Clients[target.Slot] is not { State: 0 } native ||
            !ReferenceEquals(native.Socket, target.Connection) || !target.Connection.ReadQuiescent) return false;

        metadata.BeginDirectHandoff(target.Slot, target.Uuid, target.AccountId, platform);
        target.Committed = true;
        native.State = 1;
        native._isReading = false;
        // Vanilla's packet 3 makes an already-connected client publish fresh
        // character sync (including UUID and RequestWorldData). Normal join
        // hooks still verify whitelist, bans and authoritative SSC readiness.
        Native.NetMessage.TrySendData((int)PacketTypes.ContinueConnecting, target.Slot);
        return target.Connection.ResumeAfterHandoffAbort();
    }

    internal PlayerSnapshot? JoinedPlayer(Target target)
    {
        dispatcher.AssertGameThread();
        if (Native.Netplay.Clients[target.Slot] is not { State: 10 } native ||
            !ReferenceEquals(native.Socket, target.Connection) || !players.TryGet(new PlayerId(target.Slot), out var player) ||
            player is null || !players.TryGetSessionPlayer(player, out var live) ||
            !string.Equals(live.name, target.Name, StringComparison.Ordinal) ||
            !metadata.DirectIdentityConfirmed(target.Slot) ||
            !MatchesIdentity(target.Name, CurrentBinding(player), target.AccountId)) return null;
        return player;
    }
    internal void Abort(Target target)
    {
        dispatcher.AssertGameThread();
        if (!targets.TryGetValue(target.Slot, out var current) || !ReferenceEquals(current, target)) return;
        targets.Remove(target.Slot);
        if (ReferenceEquals(Native.Netplay.Clients[target.Slot].Socket, target.Connection))
        {
            Native.Netplay.Clients[target.Slot]._isReading = false;
            Native.Netplay.Clients[target.Slot].RequestTermination("Local world transfer ended");
        }
        target.Connection.Close();
    }

    private void FilterHandoffInput(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        if (targets.Count == 0 || !targets.TryGetValue(args.Instance.whoAmI, out var target)) return;
        if (args.Result == HookResult.Cancel) return;
        int state = Native.Netplay.Clients[target.Slot].State;
        var type = (PacketTypes)args.PacketId;
        // Old-world gameplay queued in the kernel must not execute during a new join.
        // Only exact native character sync packets are permitted until the spawn
        // acknowledgment; the ordinary join/security hooks still process them.
        if (!target.Committed) { args.Result = HookResult.Cancel; return; }
        if (!target.PlayerInfo)
        {
            if (type == PacketTypes.PlayerInfo) target.PlayerInfo = true;
            else { args.Result = HookResult.Cancel; return; }
        }
        if (state == 1)
        {
            if (type is not (PacketTypes.PlayerInfo or PacketTypes.PlayerSlot or PacketTypes.ClientUUID or
                PacketTypes.PlayerHp or PacketTypes.PlayerMana or PacketTypes.PlayerBuff or PacketTypes.SyncLoadout or
                PacketTypes.PlayerPlatformInfo or PacketTypes.ContinueConnecting2))
                args.Result = HookResult.Cancel;
            if (type == PacketTypes.ContinueConnecting2 &&
                (!metadata.DirectIdentityConfirmed(target.Slot) || !string.Equals(Native.Main.player[target.Slot].name, target.Name, StringComparison.Ordinal)))
            {
                args.Result = HookResult.Cancel;
                Abort(target);
            }
        }
        else if (state == 3 && target.SentSpawn && type == PacketTypes.PlayerSpawn) { }
        else if (state < 10) args.Result = HookResult.Cancel;
    }

    private void Idle() => Tick(default);
    private void Tick(TimeSpan elapsed)
    {
        if (!dispatcher.IsGameThread || targets.Count == 0) return;
        foreach (Target target in targets.Values.ToArray())
        {
            var native = Native.Netplay.Clients[target.Slot];
            if (!ReferenceEquals(native.Socket, target.Connection) || target.Connection.IsClosed)
            { targets.Remove(target.Slot); continue; }
            if (Environment.TickCount64 - target.Started > 18_000) { Abort(target); continue; }
            if (!target.Committed) continue;
            if (native.State == 10) { targets.Remove(target.Slot); continue; }
            if (native.State != 2 || target.SentSpawn) continue;
            // An already in-game client does not request section data on WorldInfo.
            // Invoke the native join section routine on the game thread, then send
            // a real spawn update. The client answers with its normal spawn ack.
            replay.whoAmI = target.Slot;
            replay.readBuffer[0] = (byte)PacketTypes.TileGetSection;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(replay.readBuffer.AsSpan(1, 4), -1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(replay.readBuffer.AsSpan(5, 4), -1);
            replay.readBuffer[9] = 0;
            // Internal replay must bypass OUR old-world filter, not any other policy.
            targets.Remove(target.Slot);
            try { replay.GetData(0, 10, out _); }
            finally { targets[target.Slot] = target; }
            if (native.State != 3) { Abort(target); continue; }
            var player = Native.Main.player[target.Slot];
            player.SpawnX = player.SpawnY = -1;
            target.SentSpawn = true;
            Native.NetMessage.TrySendData(MessageID.PlayerSpawn, target.Slot, -1, null, target.Slot,
                (int)Native.PlayerSpawnContext.SpawningIntoWorld);
        }
    }

    public void Dispose()
    {
        if (!attached) return;
        Hooks.MessageBuffer.GetData -= FilterHandoffInput;
        Hooks.Main.DedicatedTickCompleted -= Tick;
        Native.Main.OnTickForThirdPartySoftwareOnly -= Idle;
        foreach (var target in targets.Values) target.Connection.Close();
        targets.Clear();
        host = null;
        attached = false;
    }
}
