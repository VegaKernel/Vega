using Microsoft.Xna.Framework;
using Terraria.ID;
using Terraria.Localization;
using Vega.Contracts.Players;
using Game = Terraria.Main;
using Player = Terraria.Player;
using Projectile = Terraria.Projectile;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerBoundary
{
    private static readonly string[] MissTexts = ["MISS", "NOPE", "NOT TODAY", "NICE TRY"];
    private static readonly int MissColor = unchecked((int)new Color(190, 220, 255).PackedValue);
    private bool observingGodModeProjectiles;

    private sealed class GodModeGrant(PlayerSessionId session)
    {
        public PlayerSessionId Session { get; } = session;
        public uint? LastTextTick { get; set; }
        public int NextText { get; set; } = (int)((uint)session.GetHashCode() % (uint)MissTexts.Length);
    }

    private void UpdateGodModeProjectileSubscription()
    {
        bool enabled = adminGodMode.Count > 0;
        if (enabled == observingGodModeProjectiles) return;
        if (enabled) HookEvents.Terraria.Projectile.Damage_TryUsingPowders += ObserveGodModeProjectile;
        else HookEvents.Terraria.Projectile.Damage_TryUsingPowders -= ObserveGodModeProjectile;
        observingGodModeProjectiles = enabled;
    }

    // Dedicated Damage skips the local-client Damage_EVP branch. All damage-eligible projectiles first
    // pass their native damage rectangle here, including each extra update. Recomputing Damage_GetHitbox
    // can mutate projectile AI. Observe the supplied rectangle without invoking any damage routine.
    private void ObserveGodModeProjectile(Projectile shot, HookEvents.Terraria.Projectile.Damage_TryUsingPowdersEventArgs args)
    {
        if (!dispatcher.IsGameThread || !shot.active || shot.damage <= 0 || !(shot.hostile || shot.friendly)) return;
        try
        {
            foreach (var (slot, grant) in adminGodMode)
            {
                if (!CanShowMiss(slot, grant, out var player) || !CanHitGodModePlayer(shot, player)) continue;
                if (shot.Colliding(args.projRectangle, player.getRect())) ShowGodModeMiss(player, grant);
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"Godmode projectile text failed: {ex.Message}"); }
    }

    private static bool CanHitGodModePlayer(Projectile shot, Player target)
    {
        if (shot.hostile && !ProjectileID.Sets.SkipDamage_EVP[shot.type])
        {
            return shot.type switch
            {
                ProjectileID.ExplosiveBunny => Game.getGoodWorld || shot.ai[1] - 1 == target.whoAmI,
                ProjectileID.PoisonDartShotFromSlimes => !target.npcTypeNoAggro[NPCID.BlueSlime],
                ProjectileID.MeteorOre => !target.spaceGun,
                _ => true
            };
        }
        return shot.friendly && target.hostile && shot.owner != target.whoAmI && (uint)shot.owner < Game.maxPlayers &&
            Game.player[shot.owner] is { active: true, hostile: true } owner && (owner.team == 0 || owner.team != target.team) &&
            shot.playerImmune[target.whoAmI] <= 0 && (!shot.ownerHitCheck || shot.CanHitWithMeleeWeapon(target));
    }

    internal void ObserveGodModeNpcContacts()
    {
        if (!dispatcher.IsGameThread) return;
        try
        {
            foreach (var (slot, grant) in adminGodMode)
            {
                if (!CanShowMiss(slot, grant, out var player)) continue;
                var target = player.getRect();
                for (int i = 0; i < Game.maxNPCs; i++)
                {
                    var npc = Game.npc[i];
                    if (npc is not { active: true, friendly: false, damage: > 0 } || player.npcTypeNoAggro[npc.type] ||
                        npc.type == NPCID.HallowBoss && npc.ai[0] is 0 or 10 ||
                        npc.type == NPCID.BlueSlime && npc.ai[1] == 1125 ||
                        player.dash == 2 && player.eocHit == i && player.eocDash > 0) continue;
                    int cooldown = ImmunityCooldownID.General;
                    float multiplier = 1;
                    var hitbox = npc.Hitbox;
                    global::Terraria.NPC.GetMeleeCollisionData(target, i, ref cooldown, ref multiplier, ref hitbox);
                    if (multiplier <= 0 || !target.Intersects(hitbox)) continue;
                    ShowGodModeMiss(player, grant);
                    break;
                }
            }
        }
        catch (Exception ex) { Console.Error.WriteLine($"Godmode contact text failed: {ex.Message}"); }
    }

    internal void ObserveBlockedGodModeHurt(Player victim)
    {
        if (dispatcher.IsGameThread && adminGodMode.TryGetValue(victim.whoAmI, out var grant) &&
            CanShowMiss(victim.whoAmI, grant, out var player) && ReferenceEquals(victim, player))
            ShowGodModeMiss(player, grant);
    }

    private bool CanShowMiss(int slot, GodModeGrant grant, out Player player)
    {
        player = null!;
        return (grant.LastTextTick is not { } last || unchecked(Game.GameUpdateCount - last) >= 40) &&
            TryGetSessionPlayer(new PlayerId(slot), grant.Session, out player) &&
            player is { creativeGodMode: true, dead: false, ghost: false, shimmering: false, immune: false };
    }

    private static void ShowGodModeMiss(Player player, GodModeGrant grant)
    {
        grant.LastTextTick = Game.GameUpdateCount;
        string message = MissTexts[grant.NextText];
        grant.NextText = (grant.NextText + 1) % MissTexts.Length;
        var center = player.Center;
        global::Terraria.NetMessage.SendData(MessageID.CombatTextString, text: NetworkText.FromLiteral(message),
            number: MissColor, number2: center.X, number3: center.Y);
    }
}
