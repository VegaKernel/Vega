using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Terraria.ID;
using Vega.Contracts.Items;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;
using Game = global::Terraria.Main;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

// One accepted ice tile + one owned projectile at that tile. Neither packet alone can fire a trap.
internal sealed class NativeIceRod(TerrariaPlayerBoundary players, IWorldGameplayEvents events)
{
    private readonly record struct Trigger(PlayerSessionId Session, WorldTilePosition Position, uint Started);
    private readonly Trigger?[] pending = new Trigger?[Game.maxPlayers];
    private readonly uint?[] fired = new uint?[Game.maxPlayers];
    private readonly int[] consumed = new int[Game.maxProjectiles];
    private uint? lastArm;
    internal bool HasPending => lastArm is { } last && unchecked(Game.GameUpdateCount - last) <= 4;
    private readonly List<Shot> shots = [];
    private sealed class Shot(Native.Projectile projectile, PlayerSnapshot player, IceRodEffect mode)
    {
        public readonly Native.Projectile Projectile = projectile;
        public readonly PlayerSnapshot Player = player;
        public readonly IceRodEffect Mode = mode;
        public readonly int Key = (int)projectile.key;
        public readonly int Type = projectile.type;
        public int Age;
        public bool Current => Projectile.active && Projectile.extraUpdates == -1 && Projectile.type == Type && Projectile.owner == 255 &&
            (int)Projectile.key == Key && ReferenceEquals(Game.projectile[Projectile.whoAmI], Projectile);
    }

    internal void Arm(in PlayerTileInteractionEvent intent)
    {
        int slot = intent.PlayerId.Slot;
        var pos = intent.Start;
        if ((uint)slot >= pending.Length || !Native.WorldGen.InWorld(pos.X, pos.Y, 10) ||
            Game.tile[pos.X, pos.Y].active() && Game.tile[pos.X, pos.Y].type != TileID.MagicalIceBlock ||
            !players.TryGetSelectedItemType(intent.PlayerId, out int item) ||
            item != ItemID.IceRod) return;
        pending[slot] = new(intent.SessionId, pos, Game.GameUpdateCount);
        lastArm = Game.GameUpdateCount;
    }

    internal void Impact(int slot, PlayerSessionId session, Native.Projectile ice)
    {
        if ((uint)slot >= pending.Length || pending[slot] is not { } cast || cast.Session != session ||
            ice.ai[0] >= 0 || ice.velocity != Vector2.Zero || consumed[ice.whoAmI] == (int)ice.key ||
            ice.position != new Vector2(cast.Position.X * 16, cast.Position.Y * 16)) return;
        pending[slot] = null;
        consumed[ice.whoAmI] = (int)ice.key;
        int x = cast.Position.X, y = cast.Position.Y;
        if (shots.Count >= 24 || unchecked(Game.GameUpdateCount - cast.Started) > 4 ||
            fired[slot] is { } last && unchecked(Game.GameUpdateCount - last) < 30 ||
            !Native.WorldGen.InWorld(x, y, 10) ||
            !Game.tile[x, y].active() || Game.tile[x, y].type != TileID.MagicalIceBlock ||
            !players.TryGet(new(slot), out var player) || player?.SessionId != session ||
            !players.TryGetSessionPlayer(player, out var live) || live.dead || live.ghost ||
            !players.TryGetSelectedItemType(player.Id, out int held) || held != ItemID.IceRod ||
            Vector2.DistanceSquared(live.Center, ice.Center) > 960 * 960 ||
            events.IceRodPolicy is not { } policy) return;
        var area = new SceneBounds(x - 5, y - 5, 11, 11);
        var mode = policy(player, area);
        if (!Allowed(player.Id, mode, out int type)) return;
        if (events.HasPolicies<PlayerTileInteractionEvent>() && !events.Allows(new PlayerTileInteractionEvent(
            player.WorldId, player.Id, session, TileInteractionKind.Other, TileInteractionAccess.Build,
            new(area.X, area.Y), new(area.Right - 1, area.Bottom - 1)) { Details = new("IceRod") })) return;
        bool explosion = mode == IceRodEffect.Explosion;
        var center = explosion ? new Vector2(x * 16 + 8, y * 16 + 8) : new Vector2(x * 16 + 16, y * 16 - 16);
        if (!explosion && Native.Collision.SolidCollision(center - new Vector2(15), 31, 31)) return;
        int free = 0;
        for (int i = 0; i < Game.maxProjectiles && free < 12; i++)
            if (Game.projectile[i] is { active: false }) free++;
        if (free < 12) return;
        fired[slot] = Game.GameUpdateCount;
        var velocity = explosion ? Vector2.Zero : new Vector2(live.direction < 0 ? -4 : 4, -2);
        Native.Projectile.NewProjectile(new EntitySource_DebugCommand(), center, velocity,
            type, 0, 0f, 255, modifier: effect => Track(effect, player, mode));
    }

    private void Track(Native.Projectile effect, PlayerSnapshot player, IceRodEffect mode)
    {
        // Vanilla boulders trip switches and spawn secondary projectiles. Suppress their automatic
        // update loop and step only collision + PvE here. The wire damage stays zero for all clients.
        effect.extraUpdates = -1;
        effect.hostile = false;
        effect.friendly = true;
        effect.npcProj = true;
        effect.usesLocalNPCImmunity = true;
        effect.localNPCHitCooldown = -1;
        shots.Add(new(effect, player, mode));
    }

    private bool Allowed(PlayerId player, IceRodEffect mode, out int type)
    {
        var (item, tile, projectile) = mode switch
        {
            IceRodEffect.Boulder => (ItemID.Boulder, TileID.Boulder, ProjectileID.Boulder),
            IceRodEffect.BouncyBoulder => (ItemID.BouncyBoulder, TileID.BouncyBoulder, ProjectileID.BouncyBoulder),
            IceRodEffect.RollingCactus => (ItemID.RollingCactus, TileID.RollingCactus, ProjectileID.RollingCactus),
            IceRodEffect.Explosion => (ItemID.Explosives, TileID.Explosives, ProjectileID.DD2ExplosiveTrapT3Explosion),
            _ => (0, 0, 0)
        };
        type = projectile;
        return type > 0 && players.CanGiveItem(player, ItemID.IceRod) && players.CanGiveItem(player, item) &&
            players.CanUseContent(player, RestrictedContentKind.Tile, TileID.MagicalIceBlock) &&
            players.CanUseContent(player, RestrictedContentKind.Tile, tile) &&
            players.CanUseContent(player, RestrictedContentKind.Projectile, ProjectileID.IceBlock) &&
            players.CanUseContent(player, RestrictedContentKind.Projectile, type) &&
            (mode != IceRodEffect.Explosion || players.CanUseContent(player, RestrictedContentKind.Projectile, ProjectileID.Explosives));
    }

    internal bool Tick()
    {
        if (events.IceRodPolicy is not { } policy) { Clear(); return false; }
        for (int i = shots.Count - 1; i >= 0; i--)
        {
            var shot = shots[i];
            bool keep = false;
            try { keep = shot.Current && Step(shot, policy); }
            finally
            {
                if (!keep)
                {
                    shots.RemoveAt(i);
                    if (shot.Current) shot.Projectile.Despawn();
                }
            }
        }
        return true;
    }

    private bool Step(Shot shot, Func<PlayerSnapshot, SceneBounds, IceRodEffect> policy)
    {
        var p = shot.Projectile;
        bool explosion = shot.Mode == IceRodEffect.Explosion;
        if (++shot.Age > (explosion ? 15 : 90) || !players.TryGetSessionPlayer(shot.Player, out var live) ||
            live.dead || live.ghost || !Allowed(shot.Player.Id, shot.Mode, out _)) return false;
        int x = (int)(p.Center.X / 16), y = (int)(p.Center.Y / 16), radius = explosion ? 5 : 2;
        if (!Native.WorldGen.InWorld(x, y, 8) ||
            policy(shot.Player, new(x - radius, y - radius, 2 * radius + 1, 2 * radius + 1)) != shot.Mode) return false;
        if (!explosion)
        {
            p.localAI[2] = shot.Age; // Vanilla boulders cannot deal damage during their first seven frames.
            var velocity = new Vector2(p.velocity.X, Math.Min(10f, p.velocity.Y + 0.3f));
            var move = Native.Collision.TileCollision(p.position, velocity, p.width, p.height);
            p.position += move;
            if (move.X != velocity.X) velocity.X = -velocity.X;
            if (move.Y != velocity.Y) velocity.Y = shot.Mode == IceRodEffect.BouncyBoulder ? -velocity.Y * .8f : 0;
            p.velocity = velocity;
            if (shot.Age % 10 == 0 || move != velocity)
                Native.NetMessage.TrySendData(MessageID.SyncProjectile, -1, -1, null, p.whoAmI);
        }
        if (!explosion || shot.Age == 1)
        {
            p.damage = explosion ? 100 : 40;
            try { p.Damage(); }
            finally { if (shot.Current) p.damage = 0; }
        }
        return true;
    }

    internal void Clear()
    {
        foreach (var shot in shots)
            if (shot.Current) shot.Projectile.Despawn();
        shots.Clear();
        Array.Clear(pending);
    }
}
