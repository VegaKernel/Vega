using Terraria.ID;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using ISocket = Terraria.Net.Sockets.ISocket;
using TerrariaRuntime;

namespace Vega.Terraria.Players;

/// <summary>Tracks native connections on the game thread and publishes immutable player snapshots.</summary>
internal sealed class TerrariaPlayerDirectory(TerrariaConnectionMetadataRegistry connectionMetadata, WorldId worldId)
    : IPlayerDirectory, IPlayerCombatDirectory, IPlayerSessionLifecycle
{
    private sealed class Session(ISocket socket, global::Terraria.Player player, DateTimeOffset startedAt)
    {
        public PlayerSessionId Id { get; } = PlayerSessionId.New();
        public ISocket Socket { get; } = socket;
        public string Name { get; } = player.name;
        public global::Terraria.Player Character { get; } = player;
        public bool ClosingIssued { get; set; }
        public DateTimeOffset StartedAt { get; } = startedAt;
        public string? TransportEndpoint { get; set; }

        public PlayerSessionClosed Close(int slot, DateTimeOffset at) => new(Id, new PlayerId(slot), Name, at);
    }

    private Session?[] sessions = [];
    private Session? capturing;
    // Only the game thread reads the backing array. SDK readers receive a read-only wrapper.
    private PlayerSnapshot[] projectedPlayers = [];
    private IReadOnlyList<PlayerSnapshot> onlinePlayers = Array.Empty<PlayerSnapshot>();
    private PlayerCombatSnapshot?[] combatSnapshots = [];

    internal int SlotCount => sessions.Length;

    public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Volatile.Read(ref onlinePlayers);

    public bool TryGetCombatSnapshot(PlayerId playerId, out PlayerCombatSnapshot? snapshot)
    {
        var current = Volatile.Read(ref combatSnapshots);
        snapshot = (uint)playerId.Slot < (uint)current.Length ? current[playerId.Slot] : null;
        return snapshot is not null;
    }

    public event Action<PlayerSessionOpened>? Opened;

    public event Action<PlayerSessionClosed>? Closed;

    public bool TryGet(PlayerId id, out PlayerSnapshot? player)
    {
        var current = SnapshotOnlinePlayers();
        // Refresh publishes players in ascending native slot order.
        int lo = 0, hi = current.Count - 1;
        while (lo <= hi)
        {
            int middle = lo + (hi - lo) / 2;
            var candidate = current[middle];
            if (candidate.Id == id)
            {
                player = candidate;
                return true;
            }
            if (candidate.Id.Slot < id.Slot) lo = middle + 1;
            else hi = middle - 1;
        }

        player = null;
        return false;
    }

    public bool TryFindExact(string name, out PlayerSnapshot? player)
    {
        ArgumentNullException.ThrowIfNull(name);

        foreach (var candidate in SnapshotOnlinePlayers())
        {
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                player = candidate;
                return true;
            }
        }

        player = null;
        return false;
    }

    internal bool TryGetSessionPlayer(PlayerSnapshot expected, out global::Terraria.Player player)
    {
        if (expected.WorldId == worldId && expected.SessionId is { } session && TryGetSessionPlayer(expected.Id, session, out player)) return true;
        player = null!;
        return false;
    }

    internal bool TryGetSessionPlayer(PlayerId id, PlayerSessionId session, out global::Terraria.Player player)
    {
        int slot = id.Slot;
        if ((uint)slot < (uint)sessions.Length && sessions[slot] is { } current && current.Id == session &&
            TryGetActivePlayer(id, out player) && ReferenceEquals(current.Socket, GetSocket(slot)))
            return true;
        player = null!;
        return false;
    }

    internal event Action<PlayerSessionClosed>? Closing;

    internal void BeginClosing(int slot, ISocket? socket)
    {
        if ((uint)slot < (uint)sessions.Length && sessions[slot] is { } current && ReferenceEquals(current.Socket, socket))
            NotifyClosing(current, current.Close(slot, DateTimeOffset.UtcNow));
    }

    private void NotifyClosing(Session session, PlayerSessionClosed closed)
    {
        if (session.ClosingIssued) return;
        session.ClosingIssued = true;
        var previous = capturing;
        capturing = session;
        try { Closing?.Invoke(closed); }
        finally { capturing = previous; }
    }

    // RemoteClient.Reset can replace Main.player[slot] on a network worker.
    // Only a synchronous final SSC capture may see the retiring object.
    internal bool TryGetCharacterForCapture(PlayerSnapshot expected, out global::Terraria.Player player)
    {
        if (capturing is { } retiring && retiring.Id == expected.SessionId && expected.WorldId == worldId &&
            (uint)expected.Id.Slot < (uint)sessions.Length && ReferenceEquals(sessions[expected.Id.Slot], retiring))
        {
            player = retiring.Character;
            return true;
        }
        return TryGetSessionPlayer(expected, out player);
    }

    private void Retire(Session session, int slot, DateTimeOffset timestamp)
    {
        var closed = session.Close(slot, timestamp);
        if (!session.Character.active) NotifyClosing(session, closed);
        Closed?.Invoke(closed);
    }

    internal void Clear()
    {
        var timestamp = DateTimeOffset.UtcNow;
        for (int slot = 0; slot < sessions.Length; slot++)
            if (sessions[slot] is { } current) Closed?.Invoke(current.Close(slot, timestamp));
        projectedPlayers = [];
        Volatile.Write(ref onlinePlayers, Array.Empty<PlayerSnapshot>());
        Volatile.Write(ref combatSnapshots, Array.Empty<PlayerCombatSnapshot?>());
        sessions = [];
    }

    internal void RefreshIdle()
    {
        var players = global::Terraria.Main.player;
        if (onlinePlayers.Count != 0 || sessions.Length != players.Length)
        {
            Refresh();
            return;
        }

        for (int slot = 0; slot < players.Length; slot++)
        {
            if (players[slot] is not { active: true } && sessions[slot] is null) continue;
            Refresh();
            return;
        }
    }

    internal void Refresh()
    {
        var players = global::Terraria.Main.player;
        int count = RefreshSessions(players);

        if (count == 0)
        {
            projectedPlayers = [];
            Volatile.Write(ref onlinePlayers, Array.Empty<PlayerSnapshot>());
            Volatile.Write(ref combatSnapshots, Array.Empty<PlayerCombatSnapshot?>());
            return;
        }

        var previousOnline = projectedPlayers;
        PlayerSnapshot[]? snapshots = count == previousOnline.Length ? null : new PlayerSnapshot[count];
        var previousCombat = Volatile.Read(ref combatSnapshots);
        PlayerCombatSnapshot?[]? nextCombat = previousCombat.Length == players.Length ? null : new PlayerCombatSnapshot?[players.Length];
        var index = 0;

        for (var slot = 0; slot < players.Length; slot++)
        {
            var player = players[slot];
            if (player is not { active: true } || ServerPlayerActors.IsActorSlot(slot))
            {
                UpdateCombatSnapshot(previousCombat, ref nextCombat, slot, null);
                continue;
            }

            var playerId = new PlayerId(slot);
            var session = sessions[slot];
            string? remoteEndpoint = session is null
                ? TryGetRemoteEndpoint(slot)
                : session.TransportEndpoint ??= TryGetRemoteEndpoint(slot);
            var connection = connectionMetadata.Snapshot(
                slot,
                remoteEndpoint,
                GetConnectionState(slot));
            var previous = index < previousOnline.Length ? previousOnline[index] : null;
            bool unchanged = previous is not null && previous.Id == playerId &&
                previous.Position.X == player.position.X && previous.Position.Y == player.position.Y &&
                HasSamePlayerState(player, session, connection, previous);
            var snapshot = unchanged ? previous! : CreatePlayerSnapshot(player, playerId, session, connection);
            if (snapshots is null && !ReferenceEquals(previous, snapshot))
            {
                snapshots = new PlayerSnapshot[count];
                if (index > 0) Array.Copy(previousOnline, snapshots, index);
            }
            if (snapshots is not null) snapshots[index] = snapshot;
            index++;

            global::Terraria.Item heldItem = player.HeldItem;
            UpdateCombatSnapshot(previousCombat, ref nextCombat, slot, checked((short)heldItem.type),
                heldItem.prefix, heldItem.useAmmo == AmmoID.Arrow);
        }

        if (snapshots is not null)
        {
            projectedPlayers = snapshots;
            Volatile.Write(ref onlinePlayers, Array.AsReadOnly(snapshots));
        }
        if (nextCombat is not null)
            Volatile.Write(ref combatSnapshots, nextCombat);
    }

    private static bool HasSamePlayerState(global::Terraria.Player player, Session? session,
        ConnectionMetadataSnapshot connection, PlayerSnapshot previous) =>
        ReferenceEquals(previous.Connection, connection) && previous.SessionId == session?.Id &&
        previous.Life == player.statLife && previous.MaxLife == player.statLifeMax2 &&
        previous.Mana == player.statMana && previous.MaxMana == player.statManaMax2 &&
        previous.IsDead == player.dead && previous.IsHostile == player.hostile && previous.Team == player.team &&
        previous.DeathsPve == player.numberOfDeathsPVE && previous.DeathsPvp == player.numberOfDeathsPVP &&
        previous.Name == player.name;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private PlayerSnapshot CreatePlayerSnapshot(global::Terraria.Player player, PlayerId playerId, Session? session,
        ConnectionMetadataSnapshot connection)
    {
        return new PlayerSnapshot(
            playerId,
            player.name,
            player.dead,
            player.statLife,
            player.statLifeMax2,
            player.statMana,
            player.statManaMax2,
            new PlayerPosition(player.position.X, player.position.Y),
            player.hostile,
            player.team)
        {
            WorldId = worldId,
            SessionId = session?.Id,
            ConnectedAt = session?.StartedAt,
            RemoteEndpoint = connection.EffectiveEndpoint,
            Platform = connection.Platform,
            Connection = connection,
            DeathsPve = player.numberOfDeathsPVE,
            DeathsPvp = player.numberOfDeathsPVP
        };
    }

    // Readers may retain snapshots from earlier ticks. Clone the slot array only on the
    // first changed item/active state; unchanged entries remain immutable and reusable.
    internal static void UpdateCombatSnapshot(PlayerCombatSnapshot?[] previous, ref PlayerCombatSnapshot?[]? next,
        int slot, short? heldItemType, byte prefix = 0, bool arrowAmmo = false)
    {
        var current = (next ?? previous)[slot];
        if (heldItemType is null ? current is null :
            current is not null && current.HeldItemType == heldItemType.Value &&
            current.HeldItemPrefix == prefix && current.UsesArrowAmmo == arrowAmmo)
            return;
        next ??= (PlayerCombatSnapshot?[])previous.Clone();
        next[slot] = heldItemType is short type ? new PlayerCombatSnapshot(new PlayerId(slot), type, prefix, arrowAmmo) : null;
    }

    private int RefreshSessions(global::Terraria.Player[] players)
    {
        var timestamp = DateTimeOffset.UtcNow;
        if (sessions.Length != players.Length)
        {
            for (int slot = players.Length; slot < sessions.Length; slot++)
                if (sessions[slot] is { } removed) Retire(removed, slot, timestamp);
            Array.Resize(ref sessions, players.Length);
        }

        int activeCount = 0;
        bool sessionsChanged = false;
        for (int slot = 0; slot < players.Length; slot++)
        {
            var player = players[slot];
            var current = sessions[slot];
            bool active = player is { active: true } && !ServerPlayerActors.IsActorSlot(slot);
            if (active) activeCount++;
            else if (current is null) continue;
            var socket = GetSocket(slot);
            if (current is not null)
            {
                if (active && ReferenceEquals(current.Socket, socket)) continue;
                sessionsChanged = true;
                Retire(current, slot, timestamp);
                sessions[slot] = null;
            }

            if (active && socket is not null)
            {
                var next = new Session(socket, player, timestamp);
                sessions[slot] = next;
                sessionsChanged = true;
                Opened?.Invoke(new PlayerSessionOpened(next.Id, new PlayerId(slot), player.name, timestamp));
            }
        }
        // Synchronous session observers can change a slot already counted during this pass.
        if (sessionsChanged)
        {
            activeCount = 0;
            for (int slot = 0; slot < players.Length; slot++)
                if (players[slot] is { active: true } && !ServerPlayerActors.IsActorSlot(slot)) activeCount++;
        }
        return activeCount;
    }

    internal static ISocket? GetSocket(int slot) =>
        (uint)slot < (uint)global::Terraria.Netplay.Clients.Length ? global::Terraria.Netplay.Clients[slot]?.Socket : null;

    private static TerrariaConnectionState GetConnectionState(int slot)
    {
        var clients = global::Terraria.Netplay.Clients;
        return (uint)slot < (uint)clients.Length && clients[slot] is { } client
            ? (TerrariaConnectionState)client.State : TerrariaConnectionState.PasswordChallenge;
    }

    private static string? TryGetRemoteEndpoint(int slot)
    {
        try
        {
            return GetSocket(slot)?.GetRemoteAddress().GetIdentifier();
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static bool TryGetActivePlayer(PlayerId id, out global::Terraria.Player player)
    {
        var players = global::Terraria.Main.player;
        if ((uint)id.Slot >= (uint)global::Terraria.Main.maxPlayers || (uint)id.Slot >= (uint)players.Length)
        {
            player = null!;
            return false;
        }

        var candidate = players[id.Slot];
        if (candidate is not { active: true } || ServerPlayerActors.IsActorSlot(id.Slot))
        {
            player = null!;
            return false;
        }

        player = candidate;
        return true;
    }
}
