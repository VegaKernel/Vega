using Microsoft.Xna.Framework;
using Terraria.ID;
using TerrariaRuntime;
using Vega.Contracts.Items;
using Native = global::Terraria;

namespace Vega.Terraria.Players;

/// <summary>Bounded recovery to this world's spawn, with an equipped mirror and native teleport.
/// Never changes worlds, teleports to the followed player, or bypasses a blocked route automatically without a mirror.</summary>
internal sealed class BotRecall(ServerPlayerActor actor, Func<RestrictedContentKind, int, bool> banned)
{
    private uint blockedAt, startedAt, lastAttempt;
    private bool waiting, casting, attempted;
    private int slot;
    private Vector2 origin;
    private Native.Item? mirror;

    internal void Reset() { waiting = casting = false; mirror = null; }

    internal bool Step(bool blocked, Vector2 goal, uint tick)
    {
        if (!blocked && !waiting && !casting) return false;
        var player = actor.Player;
        float distance = Vector2.DistanceSquared(player.Center, goal);
        if (!actor.IsCurrent || player.dead || distance < 160 * 160) { Reset(); return false; }
        var spawn = new Vector2(Native.Main.spawnTileX * 16 + 8 - player.width * .5f,
            Native.Main.spawnTileY * 16 - player.height);
        var center = spawn + player.Size * .5f;
        if (!ImprovesRoute(player.Center, center, goal) ||
            !Native.WorldGen.InWorld(Native.Main.spawnTileX, Native.Main.spawnTileY, 40) ||
            Native.Collision.SolidCollision(spawn, player.width, player.height) ||
            !Native.Collision.SolidCollision(spawn + new Vector2(1, player.height), player.width - 2, 4, true))
        { Reset(); return false; }

        if (!casting)
        {
            if (!blocked && (!waiting || Vector2.DistanceSquared(origin, player.Center) > 32 * 32))
            { Reset(); return false; }
            if (!waiting)
            {
                waiting = true;
                blockedAt = tick;
                origin = player.Center;
                return false;
            }
            if (unchecked(tick - blockedAt) < 240 || attempted && unchecked(tick - lastAttempt) < 600) return false;
            slot = -1;
            for (int i = 0; i < 10; i++)
            {
                var item = player.inventory[i];
                if (!item.IsAir && item.type is ItemID.MagicMirror or ItemID.IceMirror &&
                    !banned(RestrictedContentKind.Item, item.type)) { slot = i; mirror = item; break; }
            }
            if (slot < 0 || player.itemAnimation != 0 || player.itemTime != 0) return false;
            casting = attempted = true;
            startedAt = lastAttempt = tick;
            actor.StopWeaponUse();
            player.selectedItemState.Select(slot);
        }
        if (mirror is null || !ReferenceEquals(player.inventory[slot], mirror) || mirror.IsAir || mirror.type is not (ItemID.MagicMirror or ItemID.IceMirror) ||
            banned(RestrictedContentKind.Item, mirror.type))
        { Reset(); return false; }
        actor.StopWeaponUse();
        actor.SetMovement(false, false, false);
        if (unchecked(tick - startedAt) < Math.Max(1, mirror.useTime)) return true;

        player.Teleport(spawn, 1);
        if (Vector2.DistanceSquared(player.position, spawn) > 4) { Reset(); return false; }
        player.velocity = Vector2.Zero;
        Native.NetMessage.TrySendData(MessageID.TeleportEntity, -1, -1, null, 0, actor.Slot, spawn.X, spawn.Y, 1);
        player.ApplyItemTime(mirror);
        Reset();
        return true;
    }

    internal static bool ImprovesRoute(Vector2 from, Vector2 spawn, Vector2 goal) =>
        Vector2.Distance(from, goal) - Vector2.Distance(spawn, goal) >= 160;
}
