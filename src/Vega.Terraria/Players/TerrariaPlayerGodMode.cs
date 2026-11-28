using static Vega.Contracts.Localization.VegaText;
using Microsoft.Xna.Framework;
using Terraria.ID;
using Terraria.GameContent.Creative;
using Vega.Contracts.Threading;
using Terraria.Localization;
using Vega.Contracts.Players;
using Game = Terraria.Main;
using Player = Terraria.Player;
using Projectile = Terraria.Projectile;

namespace Vega.Terraria.Players;

internal sealed class TerrariaPlayerGodMode(IGameThreadDispatcher dispatcher, TerrariaPlayerDirectory players)
{
    private readonly Dictionary<int, GodModeGrant> adminGodMode = [];
    private static readonly string[] MissTexts = ["MISS", "NOPE", "NOT TODAY", "NICE TRY"];
    private static readonly int MissColor = unchecked((int)new Color(190, 220, 255).PackedValue);
    private bool observingGodModeProjectiles;

    private sealed class GodModeGrant(PlayerSessionId session)
    {
        public PlayerSessionId Session { get; } = session;
        public uint? LastTextTick { get; set; }
        public int NextText { get; set; } = (int)((uint)session.GetHashCode() % (uint)MissTexts.Length);
    }

    internal PlayerOperationResult Set(PlayerSnapshot player, bool? enabled, out bool next)
    {
        next = false;
        if (!players.TryGetSessionPlayer(player, out var live) || player.SessionId is not { } session) return PlayerOperationResult.NotFound();
        if (live.ghost) return PlayerOperationResult.Failed("godmode.ghost");
        var power = CreativePowerManager.Instance.GetPower<CreativePowers.GodmodePower>();
        next = enabled ?? !power.IsEnabledForPlayer(live.whoAmI);
        power.SetEnabledState(live.whoAmI, next);
        if (next)
        {
            if (!adminGodMode.TryGetValue(live.whoAmI, out var grant) || grant.Session != session)
                adminGodMode[live.whoAmI] = new GodModeGrant(session);
        }
        else adminGodMode.Remove(live.whoAmI);
        UpdateGodModeProjectileSubscription();
        return PlayerOperationResult.Applied();
    }

    // Native GodmodePower uses player indices. Retire only flags that these commands enabled;
    // never let an administrative grant survive the original connection.
    internal void Clear(int slot, PlayerSessionId session)
    {
        if (!adminGodMode.TryGetValue(slot, out var grant) || grant.Session != session) return;
        try { CreativePowerManager.Instance.GetPower<CreativePowers.GodmodePower>().SetEnabledState(slot, false); }
        catch (Exception ex) { Console.Error.WriteLine(ServerText($"Vega godmode cleanup failed: {ex}")); }
        finally { adminGodMode.Remove(slot); UpdateGodModeProjectileSubscription(); }
    }

    internal void ClearStale(int slot, PlayerSessionId session)
    {
        if (adminGodMode.TryGetValue(slot, out var grant) && grant.Session != session) Clear(slot, grant.Session);
    }

    internal void Detach()
    {
        adminGodMode.Clear();
        UpdateGodModeProjectileSubscription();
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
        catch (Exception ex) { Console.Error.WriteLine(ServerText($"Godmode projectile text failed: {ex.Message}")); }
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

    internal void ObserveNpcContacts()
    {
        if (adminGodMode.Count == 0 || !dispatcher.IsGameThread) return;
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
        catch (Exception ex) { Console.Error.WriteLine(ServerText($"Godmode contact text failed: {ex.Message}")); }
    }

    internal void ObserveBlockedHurt(Player victim)
    {
        if (dispatcher.IsGameThread && adminGodMode.TryGetValue(victim.whoAmI, out var grant) &&
            CanShowMiss(victim.whoAmI, grant, out var player) && ReferenceEquals(victim, player))
            ShowGodModeMiss(player, grant);
    }

    private bool CanShowMiss(int slot, GodModeGrant grant, out Player player)
    {
        player = null!;
        return (grant.LastTextTick is not { } last || unchecked(Game.GameUpdateCount - last) >= 40) &&
            players.TryGetSessionPlayer(new PlayerId(slot), grant.Session, out player) &&
            player is { creativeGodMode: true, dead: false, ghost: false, shimmering: false, immune: false };
    }

    private static void ShowGodModeMiss(Player player, GodModeGrant grant)
    {
        grant.LastTextTick = Game.GameUpdateCount;
        string message = MissTexts[grant.NextText];
        grant.NextText = (grant.NextText + 1) % MissTexts.Length;
        var center = player.Center;
        string shared = ForPlayer(new PlayerId(player.whoAmI), message);
        void Send(int recipient, string text) => global::Terraria.NetMessage.SendData(
            MessageID.CombatTextString, remoteClient: recipient, text: NetworkText.FromLiteral(text),
            number: MissColor, number2: center.X, number3: center.Y);

        // Preserve the native broadcast when all viewers receive the same text.
        for (int slot = 0; slot < Game.maxPlayers; slot++)
        {
            if (Game.player[slot] is not { active: true } || ForPlayer(new PlayerId(slot), message) == shared) continue;
            for (int viewer = 0; viewer < Game.maxPlayers; viewer++)
                if (Game.player[viewer] is { active: true }) Send(viewer, ForPlayer(new PlayerId(viewer), message));
            return;
        }
        Send(-1, shared);
    }
}
