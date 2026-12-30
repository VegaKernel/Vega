using Multiplicity.Packets;
using Terraria.DataStructures;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Game-thread ownership of player shots. Wire key indices are local to the shooter.</summary>
internal sealed class NativeArenaCombat(ISceneVisibilityRuntime rooms, WorldId world)
{
    private long[]? admissions;

    internal void OnAllocation(int slot, int spawner)
    {
        // Called for each native allocation, including secondary shots and slot reuse.
        // NewProjectileSetup has a key but does not yet have a reliable position or owner.
        if ((uint)slot >= Native.Main.maxProjectiles) return;
        long admission = rooms.HasArenas && (uint)spawner < Native.Main.maxPlayers
            ? rooms.GetArenaAdmission(world, new(spawner)) : 0;
        if (admission != 0) admissions ??= new long[Native.Main.maxProjectiles];
        if (admissions is not null) admissions[slot] = admission;
    }

    internal bool IsStale(int slot)
    {
        if ((admissions is null && !rooms.HasArenas) || (uint)slot >= Native.Main.maxProjectiles ||
            Native.Main.projectile[slot] is not { active: true } shot) return false;
        int owner = shot.key.Spawner;
        return (uint)owner < Native.Main.maxPlayers && shot.owner == owner &&
            (admissions?[slot] ?? 0) != rooms.GetArenaAdmission(world, new(owner));
    }

    internal void RetireStaleShots()
    {
        bool lastSweep = !rooms.HasArenas;
        if (admissions is null && lastSweep) return;
        for (int slot = 0; slot < Native.Main.maxProjectiles; slot++)
        {
            if (!IsStale(slot)) continue;
            var shot = Native.Main.projectile[slot];
            int key = shot.key;
            // Despawn performs native cleanup without explosions or secondary spawns.
            // The server does not send packet 29 itself for a remote player's projectile.
            bool local = shot.owner == Native.Main.myPlayer || TerrariaRuntime.ServerPlayerActors.TryGetProjectileActor(shot, out _);
            shot.Despawn();
            if (!local) Native.NetMessage.SendData((int)PacketTypes.ProjectileDestroy, -1, -1, null, key, float.NaN, float.NaN);
        }
        if (lastSweep) admissions = null;
    }

    internal double Hurt(On.Terraria.Player.orig_Hurt original, Native.Player victim, PlayerDeathReason reason,
        int damage, int direction, bool pvp, bool quiet, bool critical, int cooldown, bool dodgeable)
    {
        if ((rooms.HasArenas || admissions is not null) && !AllowsHit(victim.whoAmI, reason)) return 0;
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
            if (IsStale(slot)) return false;
            if ((uint)shot.owner < Native.Main.maxPlayers)
                return rooms.CanInteract(world, new(shot.owner), new(victim));
        }
        if (reason.TryGetCausingEntity(out var entity) && entity is Native.NPC { active: true } source)
            return rooms.CanAccessArea(world, new(victim), new((int)(source.Center.X / 16), (int)(source.Center.Y / 16), 1, 1));
        return true;
    }
}
