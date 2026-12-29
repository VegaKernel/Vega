using System.Buffers.Binary;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Networking;
using Native = global::Terraria;

namespace Vega.Terraria.Players;

/// <summary>Native ghost state belongs to an SSC session. Other clients get only an
/// observer projection. Never toggle WorldInfo to force an update on a local character.</summary>
internal sealed class TerrariaGhostAppearance(IGameThreadDispatcher dispatcher, TerrariaPlayerDirectory players)
{
    private sealed record Effect(PlayerSnapshot Player, CancellationToken Lifetime, Guid? File, PlayerGhostMode Mode);
    private readonly Effect?[] effects = new Effect?[256];
    private int active;
    private int projected;

    internal bool HasNativeMode(PlayerSnapshot player) =>
        dispatcher.IsGameThread && (uint)player.Id.Slot < effects.Length &&
        effects[player.Id.Slot] is { Mode: PlayerGhostMode.Native } effect &&
        effect.Player.SessionId == player.SessionId && effect.Player.WorldId == player.WorldId && Current(effect);

    internal PlayerOperationResult Set(PlayerSnapshot player, bool? enabled, bool allowNative,
        CancellationToken lifetime, out PlayerGhostMode mode)
    {
        mode = PlayerGhostMode.Off;
        if (!lifetime.CanBeCanceled || lifetime.IsCancellationRequested) return PlayerOperationResult.Cancelled();
        if (!players.TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
        int slot = player.Id.Slot;
        if (Native.Netplay.Clients[slot].State != (int)TerrariaConnectionState.FullyConnected)
            return PlayerOperationResult.NotFound();
        if (effects[slot] is { } existing)
        {
            if (!Current(existing)) Drop(slot);
            else if (existing.Lifetime != lifetime) return PlayerOperationResult.Failed("player.ghost_owned");
        }

        bool next = enabled ?? effects[slot] is null;
        if (next && (live.dead || live.hostile || live.ghost && effects[slot] is null))
            return PlayerOperationResult.Failed("player.ghost_unavailable");
        mode = !next ? PlayerGhostMode.Off : allowNative && Native.Main.ServerSideCharacter
            ? PlayerGhostMode.Native : PlayerGhostMode.Appearance;
        var previous = effects[slot]?.Mode ?? PlayerGhostMode.Off;
        if (previous == mode) return PlayerOperationResult.Applied();
        if (previous != PlayerGhostMode.Off) Drop(slot);
        if (next)
        {
            effects[slot] = new(player, lifetime, Native.Main.ActiveWorldFileData?.UniqueId, mode);
            active++;
            if (mode == PlayerGhostMode.Native) live.ghost = true;
            else if (++projected == 1) Hooks.NetMessage.SendBytesReadOnly += Project;
        }
        Refresh(slot, mode == PlayerGhostMode.Native || previous == PlayerGhostMode.Native);
        return PlayerOperationResult.Applied();
    }

    private bool Current(Effect effect) => !effect.Lifetime.IsCancellationRequested &&
        effect.File == Native.Main.ActiveWorldFileData?.UniqueId &&
        players.TryGetSessionPlayer(effect.Player, out var live) && !live.hostile && !live.dead &&
        (effect.Mode == PlayerGhostMode.Native ? Native.Main.ServerSideCharacter && live.ghost : !live.ghost);

    internal void Tick()
    {
        if (active == 0) return;
        for (int i = 0; i < effects.Length; i++)
        {
            if (effects[i] is not { } effect || Current(effect)) continue;
            Drop(i);
            if (players.TryGetSessionPlayer(effect.Player, out _)) Refresh(i, effect.Mode == PlayerGhostMode.Native);
        }
    }

    internal void Remove(int slot, PlayerSessionId session)
    {
        if ((uint)slot < effects.Length && effects[slot]?.Player.SessionId == session) Drop(slot);
    }

    private void Drop(int slot)
    {
        if (effects[slot] is not { } effect) return;
        effects[slot] = null;
        active--;
        if (effect.Mode == PlayerGhostMode.Native)
        {
            if (players.TryGetSessionPlayer(effect.Player, out var live) && !live.dead) live.ghost = false;
        }
        else if (--projected == 0) Hooks.NetMessage.SendBytesReadOnly -= Project;
    }

    internal void Clear()
    {
        if (active == 0) return;
        for (int i = 0; i < effects.Length; i++) Drop(i);
    }

    private void Refresh(int slot, bool includeOwner)
    {
        // Only ordinary movement is subject to distant-player throttling. A stationary
        // viewer must also see the final off transition. Targeted sends retain scene filters.
        var online = players.SnapshotOnlinePlayers();
        for (int i = 0; i < online.Count; i++)
        {
            var viewer = online[i];
            int target = viewer.Id.Slot;
            if ((includeOwner || target != slot) && players.TryGetSessionPlayer(viewer, out _) &&
                Native.Netplay.Clients[target].State == (int)TerrariaConnectionState.FullyConnected)
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerUpdate, target, -1, null, slot);
        }
    }

    private void Project(ref Hooks.NetMessage.ReadOnlySendBytesContext frame)
    {
        if (frame.Cancelled || frame.Size is < 17 or > 64 || frame.Data[2] != (byte)PacketTypes.PlayerUpdate ||
            !dispatcher.IsGameThread) return;
        int slot = frame.Data[3];
        if (slot == frame.RemoteClient || effects[slot] is not { Mode: PlayerGhostMode.Appearance } effect || !Current(effect) ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame.Data) != frame.Size) return;

        // The same native buffer can be borrowed by several recipients. Change a bounded private copy.
        Span<byte> projected = stackalloc byte[frame.Size];
        frame.Data.CopyTo(projected);
        projected[5] |= (byte)UpdatePlayerMovementFlags.IsGhost;
        frame.Cancel();
        if (frame.Socket is IBorrowedPacketSocket socket)
            socket.SendBorrowed(projected, frame.Callback, frame.State);
        else
            frame.Socket.AsyncSend(projected.ToArray(), 0, projected.Length, frame.Callback, frame.State);
    }
}
