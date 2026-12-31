using Multiplicity.Packets;
using Terraria.DataStructures;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Game-thread ownership of player shots and server effects. Wire keys are local to the shooter.</summary>
internal sealed class NativeArenaCombat(ISceneVisibilityRuntime rooms, WorldId world)
{
    private long[]? admissions;
    private VisibilityLayerId?[]? serverOrigins;
    private NativeArenaEntities? entities;

    internal void OnAllocation(int slot, int spawner)
    {
        // Called for each native allocation, including secondary shots and slot reuse.
        // NewProjectileSetup has a key but does not yet have a reliable position or owner.
        if ((uint)slot >= Native.Main.maxProjectiles) return;
        long admission = rooms.HasArenas && (uint)spawner < Native.Main.maxPlayers
            ? rooms.GetArenaAdmission(world, new(spawner)) : 0;
        if (admission != 0) admissions ??= new long[Native.Main.maxProjectiles];
        if (admissions is not null) admissions[slot] = admission;
        if (rooms.HasArenas && (uint)spawner >= Native.Main.maxPlayers)
            serverOrigins ??= new VisibilityLayerId?[Native.Main.maxProjectiles];
        if (serverOrigins is not null) serverOrigins[slot] = null;
    }

    internal bool IsStale(int slot)
    {
        if ((admissions is null && serverOrigins is null && !rooms.HasArenas) || (uint)slot >= Native.Main.maxProjectiles ||
            Native.Main.projectile[slot] is not { active: true } shot) return false;
        int owner = shot.key.Spawner;
        if ((uint)owner < Native.Main.maxPlayers && shot.owner == owner)
            return (admissions?[slot] ?? 0) != rooms.GetArenaAdmission(world, new(owner));

        // NewProjectileSetup runs before the position is initialized. Bind at first
        // sync, damage or end of tick. A recycled native slot gets a fresh origin.
        if (!rooms.HasArenas) return serverOrigins?[slot] is { } old && old != default;
        var center = shot.Center;
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y)) return true;
        var current = rooms.GetArenaAt(world, (int)MathF.Floor(center.X / 16), (int)MathF.Floor(center.Y / 16));
        serverOrigins ??= new VisibilityLayerId?[Native.Main.maxProjectiles];
        return (serverOrigins[slot] ??= current) != current;
    }

    internal bool CanSeeServerShot(int observer, int slot)
    {
        if ((uint)slot >= Native.Main.maxProjectiles ||
            Native.Main.projectile[slot] is not { active: true } shot) return true;
        var center = shot.Center;
        return !IsStale(slot) && rooms.CanAccessArea(world, new(observer),
            new((int)MathF.Floor(center.X / 16), (int)MathF.Floor(center.Y / 16), 1, 1));
    }

    internal void Reconcile(bool membershipChanged)
    {
        if (rooms.HasArenas)
            (entities ??= new(rooms, world)).Reconcile();
        else entities = null;
        if (membershipChanged || serverOrigins is not null) RetireStaleShots(membershipChanged);
    }

    internal void RetireStaleShots(bool membershipChanged = true)
    {
        bool lastSweep = !rooms.HasArenas;
        if (admissions is null && serverOrigins is null && lastSweep) return;
        for (int slot = 0; slot < Native.Main.maxProjectiles; slot++)
        {
            if (!membershipChanged && (Native.Main.projectile[slot] is not { active: true } active ||
                active.key.Spawner < Native.Main.maxPlayers && active.owner == active.key.Spawner)) continue;
            if (!IsStale(slot)) continue;
            var shot = Native.Main.projectile[slot];
            int key = shot.key;
            // Despawn performs native cleanup without explosions or secondary spawns.
            // The server does not send packet 29 itself for a remote player's projectile.
            bool local = shot.owner == Native.Main.myPlayer || TerrariaRuntime.ServerPlayerActors.TryGetProjectileActor(shot, out _);
            shot.Despawn();
            if (!local) Native.NetMessage.SendData((int)PacketTypes.ProjectileDestroy, -1, -1, null, key, float.NaN, float.NaN);
        }
        if (lastSweep) { admissions = null; serverOrigins = null; }
    }

    internal double Hurt(On.Terraria.Player.orig_Hurt original, Native.Player victim, PlayerDeathReason reason,
        int damage, int direction, bool pvp, bool quiet, bool critical, int cooldown, bool dodgeable)
    {
        if ((rooms.HasArenas || admissions is not null || serverOrigins is not null) && !AllowsHit(victim.whoAmI, reason)) return 0;
        return original(victim, reason, damage, direction, pvp, quiet, critical, cooldown, dodgeable);
    }

    internal bool AllowsHit(int victim, PlayerDeathReason reason)
    {
        if ((uint)reason._sourcePlayerIndex < Native.Main.maxPlayers &&
            !rooms.CanInteract(world, new(reason._sourcePlayerIndex), new(victim))) return false;
        int slot = reason._sourceProjectileLocalIndex;
        if ((uint)slot < Native.Main.maxProjectiles && Native.Main.projectile[slot] is { active: true } shot &&
            shot.type == reason._sourceProjectileType)
        {
            if ((uint)shot.owner < Native.Main.maxPlayers && shot.key.Spawner == shot.owner)
                return !IsStale(slot) && rooms.CanInteract(world, new(shot.owner), new(victim));
            return CanSeeServerShot(victim, slot);
        }
        if (reason.TryGetCausingEntity(out var entity) && entity is Native.NPC { active: true } source)
            return entities?.Crossed(source) != true &&
                rooms.CanAccessArea(world, new(victim), new((int)(source.Center.X / 16), (int)(source.Center.Y / 16), 1, 1));
        return true;
    }
}
