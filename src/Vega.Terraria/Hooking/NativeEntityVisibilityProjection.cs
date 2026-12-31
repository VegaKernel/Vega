using Multiplicity.Packets;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;
using Terraria.Net.Sockets;
using NativeNpc = global::Terraria.NPC;
using NativeProjectile = global::Terraria.Projectile;
using NativeProjectileKey = global::Terraria.DataStructures.ProjectileKey;
using NativeMain = global::Terraria.Main;
using NativeNetplay = global::Terraria.Netplay;

namespace Vega.Terraria.Hooking;

/// <summary>
/// Owns the native NPC/projectile lifetime and presentation boundary. Scene
/// assignments remain separate from the authoritative entity simulation.
/// </summary>
internal sealed class NativeEntityVisibilityProjection(
    ISceneVisibilityRuntime visibility, IPlayerDirectory players, WorldId world, NativeArenaCombat combat) : IDisposable
{
    private readonly NativeEntityVisibilityReconciler reconciler = new();
    private readonly long[] projectileEpochs = new long[1000];
    private RemovalFrame[]? removalFrames;
    private bool npcAttached;
    private bool projectileAttached;
    private bool reportedFailure;

    internal bool HasHistory => reconciler.HasHistory;
    internal bool HasPending => reconciler.HasPending;
    internal bool NeedsPlan(long revision) => reconciler.NeedsPlan(revision);

    internal void Attach()
    {
        if (players is not TerrariaPlayerBoundary || npcAttached || projectileAttached) return;
        try
        {
            On.Terraria.NPC.NewNPCInstanceInSlot += AllocateNpc;
            npcAttached = true;
            On.Terraria.Projectile.NewProjectileSetup += AllocateProjectile;
            projectileAttached = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (projectileAttached)
        {
            On.Terraria.Projectile.NewProjectileSetup -= AllocateProjectile;
            projectileAttached = false;
        }
        if (npcAttached)
        {
            On.Terraria.NPC.NewNPCInstanceInSlot -= AllocateNpc;
            npcAttached = false;
        }
    }

    internal NativeNpc AllocateNpc(On.Terraria.NPC.orig_NewNPCInstanceInSlot original, int slot, byte generation)
    {
        // Vanilla may send one final old-generation packet inside allocation.
        // Keep that generation's policy until the replacement has been created.
        var npc = original(slot, generation);
        if (visibility.HasAssignments) visibility.RetireEntity(world, new(SceneEntityKind.Npc, slot));
        return npc;
    }

    internal NativeProjectile AllocateProjectile(On.Terraria.Projectile.orig_NewProjectileSetup original, NativeProjectileKey key)
    {
        var projectile = original(key);
        int slot = projectile.whoAmI;
        combat.OnAllocation(slot, projectile.key.Spawner);
        bool hasAssignments = visibility.HasAssignments;
        // No delivery state can retain a lifetime while both are empty.
        // Do not increment an epoch on every ordinary unlayered shot.
        if ((hasAssignments || reconciler.HasHistory) && (uint)slot < (uint)projectileEpochs.Length)
        {
            Interlocked.Increment(ref projectileEpochs[slot]);
            if (hasAssignments) visibility.RetireEntity(world, new(SceneEntityKind.Projectile, slot));
        }
        return projectile;
    }

    internal void ResetUnrestricted(long revision) => reconciler.ResetUnrestricted(revision);
    internal void Plan(long revision, IReadOnlyList<PlayerSnapshot> online, IReadOnlyList<VisibilityLayerSnapshot> layers) =>
        reconciler.Plan(revision, world, online, layers, Capture);
    internal void Drain() => reconciler.Drain(IsCurrent, Apply);

    private static int PlayerOwner(SceneEntity entity)
    {
        if (entity.Kind == SceneEntityKind.Projectile &&
            (uint)entity.Id < (uint)NativeMain.projectile.Length &&
            NativeMain.projectile[entity.Id] is { } shot && (int)shot.key != 0 &&
            shot.key.Spawner < 255 && shot.owner == shot.key.Spawner) return shot.key.Spawner;
        return -1;
    }

    internal bool MayRestrict(SceneEntity entity)
    {
        if (visibility.MayRestrictObservers(world, entity)) return true;
        int owner = PlayerOwner(entity);
        return owner >= 0
            ? visibility.MayRestrictObservers(world, new(SceneEntityKind.Player, owner))
            : entity.Kind == SceneEntityKind.Projectile && visibility.HasArenas;
    }

    internal bool CanObserve(PlayerId observer, SceneEntity entity)
    {
        // The spawner already owns/simulates its projectile locally. Never
        // hide it from that connection and never send a duplicate own-key sync.
        int owner = PlayerOwner(entity);
        if (owner == observer.Slot) return true;
        if (owner < 0 && entity.Kind == SceneEntityKind.Projectile && !combat.CanSeeServerShot(observer.Slot, entity.Id)) return false;
        if (owner >= 0 && !visibility.CanObserve(world, observer, new(SceneEntityKind.Player, owner))) return false;
        return visibility.CanObserve(world, observer, entity);
    }

    // A long-lived pet or minion may not send another update after its owner vanishes.
    // Follow the session transition without claiming its independently managed projectile slots.
    internal void HidePlayerProjectiles(PlayerVisibilityTransition transition)
    {
        if (!TryGetSocket(transition.Observer, out var socket)) return;
        int owner = transition.Subject.Player.Slot;
        for (int slot = 0; slot < projectileEpochs.Length && slot < NativeMain.projectile.Length; slot++)
        {
            if (NativeMain.projectile[slot] is not { active: true } shot || shot.owner != owner) continue;
            var entity = new SceneEntity(SceneEntityKind.Projectile, slot);
            if (PlayerOwner(entity) != owner) continue;
            SendMinimalRemoval(socket, entity, (int)shot.key);
        }
    }

    internal static bool TryResolveProjectile(int packedKey, out SceneEntity entity)
    {
        // Packet 29 carries a full wire key, whose Index is the spawner's
        // slot, not necessarily the server's pooled native projectile slot.
        var key = (NativeProjectileKey)packedKey;
        if (packedKey != 0 && (uint)key.Index < 1000 &&
            NativeProjectile.TryLookup(key, out var projectile) &&
            (uint)projectile.whoAmI < (uint)NativeMain.projectile.Length &&
            ReferenceEquals(NativeMain.projectile[projectile.whoAmI], projectile))
        {
            entity = new(SceneEntityKind.Projectile, projectile.whoAmI);
            return true;
        }
        entity = default;
        return false;
    }

    internal static bool IsNpcRemoval(SceneEntity entity) =>
        entity.Kind == SceneEntityKind.Npc && (uint)entity.Id < (uint)NativeMain.npc.Length &&
        NativeMain.npc[entity.Id] is { generation: not 0 } npc && (!npc.active || npc.life <= 0);

    internal void TrySendNpcRemoval(PlayerSnapshot recipient, SceneEntity entity)
    {
        if (recipient.SessionId is null || !IsNpcRemoval(entity)) return;
        try
        {
            // This authoritative deactivation can follow an undelivered hide.
            // Send a neutral removal rather than the hidden NPC's real type,
            // position, name or damage state.
            if (TryGetSocket(SceneSessionObserver.From(recipient), out var socket))
                SendMinimalRemoval(socket, entity, NativeMain.npc[entity.Id].generation);
        }
        catch (Exception ex) { ReportFailure(ex); }
    }

    private NativeEntityLifetime? Capture(SceneEntity entity)
    {
        if (entity.Kind == SceneEntityKind.Npc && (uint)entity.Id < (uint)NativeMain.npc.Length &&
            NativeMain.npc[entity.Id] is { active: true, generation: not 0 } npc && npc.life > 0)
            return new(entity, npc, npc.generation, 0);
        if (entity.Kind == SceneEntityKind.Projectile && (uint)entity.Id < (uint)projectileEpochs.Length &&
            (uint)entity.Id < (uint)NativeMain.projectile.Length && NativeMain.projectile[entity.Id] is { active: true } projectile &&
            (int)projectile.key != 0 && projectile.owner == projectile.key.Spawner && (uint)projectile.key.Index < 1000)
            return new(entity, projectile, (int)projectile.key, Volatile.Read(ref projectileEpochs[entity.Id]), projectile.key.Spawner);
        return null;
    }

    private bool IsCurrent(NativeEntityLifetime lifetime) => Capture(lifetime.Entity) is { } current && lifetime.Matches(current);

    private bool Apply(NativeEntityVisibilityTransition transition)
    {
        var subject = transition.Subject;
        var observer = transition.Observer;
        // A masked owner will synchronize its projectiles on reveal. Retire an independent
        // reveal now instead of retrying it every frame until the player becomes visible.
        if (transition.Visible && subject.Owner is >= 0 and < 255 &&
            !visibility.CanObserve(world, observer.Player, new(SceneEntityKind.Player, subject.Owner))) return true;
        if (CanObserve(observer.Player, subject.Entity) != transition.Visible ||
            observer.Player.Slot == subject.Owner ||
            !IsCurrent(subject) || !TryGetSocket(observer, out var socket)) return false;
        try
        {
            if (!transition.Visible)
            {
                SendMinimalRemoval(socket, subject.Entity, subject.WireIdentity);
                return true;
            }
            int target = observer.Player.Slot, slot = subject.Entity.Id;
            if (subject.Entity.Kind == SceneEntityKind.Projectile)
            {
                // Native packet 27 reactivates an inactive exact key on a
                // different client; it must never be sent back to its owner.
                global::Terraria.NetMessage.SendData((int)PacketTypes.ProjectileNew, target, -1, null, slot);
            }
            else
            {
                var npc = (NativeNpc)subject.Instance;
                global::Terraria.NetMessage.SendData((int)PacketTypes.NpcUpdate, target, -1, null, slot);
                global::Terraria.NetMessage.SendData((int)PacketTypes.NpcUpdateBuff, target, -1, null, slot);
                if (npc.townNPC)
                {
                    global::Terraria.NetMessage.SendData((int)PacketTypes.UpdateNPCName, target, -1, null, slot);
                    global::Terraria.NetMessage.SendData((int)PacketTypes.UpdateNPCHome, target, -1, null, slot,
                        npc.homeTileX, npc.homeTileY, (int)global::Terraria.WorldGen.TownManager.GetHouseholdStatus(npc));
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
            return false;
        }
    }

    private bool TryGetSocket(SceneSessionObserver observer, out ISocket socket)
    {
        socket = null!;
        if (players is not TerrariaPlayerBoundary { IsGameThread: true } boundary ||
            !players.TryGet(observer.Player, out var snapshot) || snapshot is not { } player ||
            player.WorldId != world || player.SessionId != observer.Session ||
            !boundary.TryGetSessionPlayer(player, out _) ||
            (uint)observer.Player.Slot >= (uint)NativeNetplay.Clients.Length ||
            NativeNetplay.Clients[observer.Player.Slot] is not { State: 10, Socket: { } current }) return false;
        socket = current;
        return true;
    }

    private void SendMinimalRemoval(ISocket socket, SceneEntity entity, int wireIdentity)
    {
        // All observers receive exactly the same neutral frame for one wire
        // identity. Cache immutable bytes once per native slot; a generation
        // change regenerates the frame, while actual lifetime validation
        // remains the caller's responsibility.
        int row = entity.Kind == SceneEntityKind.Npc ? entity.Id : 200 + entity.Id;
        removalFrames ??= new RemovalFrame[1200];
        ref var frame = ref removalFrames[row];
        byte[] bytes;
        if (frame.Bytes is { } cached && frame.WireIdentity == wireIdentity)
            bytes = cached;
        else
        {
            bytes = EncodeMinimalRemoval(entity, wireIdentity);
            frame = new(wireIdentity, bytes);
        }
        socket.AsyncSend(bytes, 0, bytes.Length, static _ => { });
    }

    private readonly record struct RemovalFrame(int WireIdentity, byte[]? Bytes);

    internal static byte[] EncodeMinimalRemoval(SceneEntity entity, int wireIdentity)
    {
        using var frames = new MemoryStream(32);
        if (entity.Kind == SceneEntityKind.Npc)
        {
            // Packet 23: same native generation, neutral net id, no position,
            // life zero. The vanilla client deactivates rather than mutating
            // the authoritative server NPC.
            new NpcUpdate { NpcSlot = checked((byte)entity.Id), Generation = checked((byte)wireIdentity),
                NpcNetId = 0, Life = 0 }.ToStream(frames);
        }
        else if (entity.Kind == SceneEntityKind.Projectile)
        {
            // Exactly the native Projectile.Despawn wire convention, not a
            // gameplay Kill: the receiving client silently marks it inactive.
            new ProjectileDestroy { Key = Multiplicity.Packets.Models.ProjectileKey.FromPacked(wireIdentity),
                PositionX = float.NaN, PositionY = float.NaN }.ToStream(frames);
        }
        else throw new ArgumentOutOfRangeException(nameof(entity));
        return frames.ToArray();
    }

    private void ReportFailure(Exception ex)
    {
        if (reportedFailure) return;
        reportedFailure = true;
        Console.Error.WriteLine($"Native scene entity visibility reconciliation failed ({ex.GetType().Name}).");
    }
}
