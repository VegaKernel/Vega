using System.Buffers.Binary;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Networking;
using Native = global::Terraria;

namespace Vega.Terraria.Players;

/// <summary>Projects only the movement flag on already authorized outgoing packets.
/// The owner still sees their real character. Never send temporary SSC WorldInfo packets:
/// a vanilla client permanently marks that character file server-side for the session.</summary>
internal sealed class TerrariaGhostAppearance(IGameThreadDispatcher dispatcher, TerrariaPlayerDirectory players)
{
    private sealed record Effect(PlayerSnapshot Player, CancellationToken Lifetime, Guid? File);
    private readonly Effect?[] effects = new Effect?[256];
    private int active;

    internal PlayerOperationResult Set(PlayerSnapshot player, bool? enabled, CancellationToken lifetime, out bool next)
    {
        next = false;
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

        next = enabled ?? (effects[slot] is null);
        if (next && (live.dead || live.ghost || live.hostile))
        {
            next = false;
            return PlayerOperationResult.Failed("player.ghost_unavailable");
        }
        if (next == (effects[slot] is not null)) return PlayerOperationResult.Applied();
        if (next)
        {
            effects[slot] = new(player, lifetime, Native.Main.ActiveWorldFileData?.UniqueId);
            if (++active == 1) Hooks.NetMessage.SendBytesReadOnly += Project;
        }
        else Drop(slot);
        Refresh(slot);
        return PlayerOperationResult.Applied();
    }

    private bool Current(Effect effect) => !effect.Lifetime.IsCancellationRequested &&
        effect.File == Native.Main.ActiveWorldFileData?.UniqueId &&
        players.TryGetSessionPlayer(effect.Player, out var live) && !live.hostile && !live.dead && !live.ghost;

    internal void Tick()
    {
        if (active == 0) return;
        for (int i = 0; i < effects.Length; i++)
        {
            if (effects[i] is not { } effect || Current(effect)) continue;
            Drop(i);
            if (players.TryGetSessionPlayer(effect.Player, out _)) Refresh(i);
        }
    }

    internal void Remove(int slot, PlayerSessionId session)
    {
        if ((uint)slot < effects.Length && effects[slot]?.Player.SessionId == session) Drop(slot);
    }

    private void Drop(int slot)
    {
        effects[slot] = null;
        if (--active == 0) Hooks.NetMessage.SendBytesReadOnly -= Project;
    }

    internal void Clear()
    {
        if (active == 0) return;
        Hooks.NetMessage.SendBytesReadOnly -= Project;
        active = 0;
        Array.Clear(effects);
    }

    private void Refresh(int slot)
    {
        // Only ordinary movement is subject to distant-player throttling. A stationary
        // viewer must also see the final off transition. Targeted sends retain scene filters.
        var online = players.SnapshotOnlinePlayers();
        for (int i = 0; i < online.Count; i++)
        {
            var viewer = online[i];
            int target = viewer.Id.Slot;
            if (target != slot && players.TryGetSessionPlayer(viewer, out _) &&
                Native.Netplay.Clients[target].State == (int)TerrariaConnectionState.FullyConnected)
                Native.NetMessage.TrySendData((int)PacketTypes.PlayerUpdate, target, -1, null, slot);
        }
    }

    private void Project(ref Hooks.NetMessage.ReadOnlySendBytesContext frame)
    {
        if (frame.Cancelled || frame.Size is < 17 or > 64 || frame.Data[2] != (byte)PacketTypes.PlayerUpdate ||
            !dispatcher.IsGameThread) return;
        int slot = frame.Data[3];
        if (slot == frame.RemoteClient || effects[slot] is not { } effect || !Current(effect) ||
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
