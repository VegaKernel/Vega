using static Vega.Contracts.Localization.VegaText;
using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using NativePlayerHooks = On.Terraria.Player;
using NativeProjectileHooks = On.Terraria.Projectile;

namespace Vega.Terraria.Hooking;

internal sealed partial class NativeGameplayEventHooks
{
    // Game-thread-only call context, scoped to the native call and restored even when native code throws.
    private HurtOrigin hurtOrigin;
    private bool hurtAttached;
    private bool meleeAttached;
    private bool projectileAttached;
    internal bool PlayerHurtObservationAvailable => hurtAttached && meleeAttached && projectileAttached;
    private readonly record struct HurtOrigin(PlayerSnapshot? Melee, ProjectileEventSnapshot? Projectile, ServerPlayerActor? Bot = null,
        global::Terraria.Player? BotHumanTarget = null);

    private void AttachPlayerHurtHooks()
    {
        if (players is null) return;
        try
        {
            NativePlayerHooks.Hurt += HurtCompleted;
            hurtAttached = true;
            NativePlayerHooks.ItemCheck_MeleeHitPVP += ObserveMeleePvpCall;
            meleeAttached = true;
            NativeProjectileHooks.Damage_PVP += ObserveProjectilePvpCall;
            projectileAttached = true;
        }
        catch (Exception ex)
        {
            DetachPlayerHurtHooks();
            logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native player hurt observation is unavailable; native combat remains unchanged."), ex);
        }
    }

    private void DetachPlayerHurtHooks()
    {
        if (projectileAttached) RemoveNativeHook(() => NativeProjectileHooks.Damage_PVP -= ObserveProjectilePvpCall, ref projectileAttached);
        if (meleeAttached) RemoveNativeHook(() => NativePlayerHooks.ItemCheck_MeleeHitPVP -= ObserveMeleePvpCall, ref meleeAttached);
        if (hurtAttached) RemoveNativeHook(() => NativePlayerHooks.Hurt -= HurtCompleted, ref hurtAttached);
        hurtOrigin = default;
    }

    private void RemoveNativeHook(Action remove, ref bool installed)
    {
        try { remove(); installed = false; }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Unable to detach native gameplay hook."), ex); }
    }

    private bool IsHurtObserved() => Volatile.Read(ref attached) && (Observed<PlayerHurtCompletedEvent>() || Observed<WorldBotHurtCompletedEvent>());

    private PlayerSnapshot? ExactPlayer(global::Terraria.Player player) =>
        players is not null && players.TryGet(new PlayerId(player.whoAmI), out var snapshot) &&
        snapshot is { SessionId: not null } && snapshot.WorldId == world &&
        players.TryGetSessionPlayer(snapshot, out var live) && ReferenceEquals(live, player) ? snapshot : null;

    internal void ObserveMeleePvpCall(NativePlayerHooks.orig_ItemCheck_MeleeHitPVP orig, global::Terraria.Player player,
        global::Terraria.Item item, Rectangle hitbox, int damage, float knockback)
    {
        if (!IsHurtObserved()) { orig(player, item, hitbox, damage, knockback); return; }
        HurtOrigin prior = hurtOrigin;
        try
        {
            hurtOrigin = default;
            try { hurtOrigin = ServerPlayerActors.TryGetActor(player, out var bot) ? new(null, null, bot, bot.HumanDuelOpponent) : new(ExactPlayer(player), null); }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native melee context unavailable."), ex); }
            orig(player, item, hitbox, damage, knockback);
        }
        finally { hurtOrigin = prior; }
    }

    internal void ObserveProjectilePvpCall(NativeProjectileHooks.orig_Damage_PVP orig, global::Terraria.Projectile projectile,
        Rectangle hitbox, float knockback)
    {
        if (!IsHurtObserved()) { orig(projectile, hitbox, knockback); return; }
        HurtOrigin prior = hurtOrigin;
        try
        {
            hurtOrigin = default;
            try
            {
                int slot = projectile.whoAmI;
                if (projectile.active && (uint)slot < (uint)global::Terraria.Main.projectile.Length &&
                    ReferenceEquals(global::Terraria.Main.projectile[slot], projectile))
                {
                    ServerPlayerActors.TryGetProjectileActor(projectile, out var bot);
                    global::Terraria.Player? humanTarget = null;
                    if (bot is not null) ServerPlayerActors.TryGetHumanDuelProjectileTarget(projectile, out humanTarget);
                    hurtOrigin = new(null, Snapshot(projectile), bot, humanTarget);
                }
            }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native projectile context unavailable."), ex); }
            orig(projectile, hitbox, knockback);
        }
        finally { hurtOrigin = prior; }
    }

    internal double HurtCompleted(NativePlayerHooks.orig_Hurt orig, global::Terraria.Player victim,
        PlayerDeathReason reason, int damage, int direction, bool pvp, bool quiet, bool critical, int cooldown, bool dodgeable)
    {
        bool observeHurt = IsHurtObserved();
        bool observeMiss = damage > 0 && victim.creativeGodMode && dispatcher.IsGameThread;
        if (!observeHurt && !observeMiss) return orig(victim, reason, damage, direction, pvp, quiet, critical, cooldown, dodgeable);
        if (observeHurt && ServerPlayerActors.TryGetActor(victim, out var botVictim))
            return CompleteBotHurt(orig, botVictim, reason, damage, direction, pvp, quiet, critical, cooldown, dodgeable);
        PlayerSnapshot? before = null;
        try { before = ExactPlayer(victim); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native hurt victim unavailable."), ex); }
        HurtOrigin origin = hurtOrigin;
        int life = victim.statLife;
        double result = orig(victim, reason, damage, direction, pvp, quiet, critical, cooldown, dodgeable);
        if (before is not { SessionId: { } session }) return result;
        try
        {
            if (observeMiss && result == 0 && ExactPlayer(victim)?.SessionId == session) players?.GodMode.ObserveBlockedHurt(victim);
            if (!observeHurt || !double.IsFinite(result) || result <= 0) return result;
            // A native call may close or replace a slot; no stale victim/attacker session may be published.
            if (ExactPlayer(victim)?.SessionId != session || !IsHurtObserved()) return result;
            PlayerId? attacker = null;
            PlayerSessionId? attackerSession = null;
            Guid? botAttacker = null;
            ProjectileEventSnapshot? projectile = null;
            var kind = PlayerHurtSourceKind.Unverified;
            if (pvp && origin.Melee is { SessionId: { } sourceSession } melee && melee.Id != before.Id &&
                reason._sourcePlayerIndex == melee.Id.Slot && players!.TryGetSessionPlayer(melee, out _))
            {
                kind = PlayerHurtSourceKind.NativeMeleePlayer;
                attacker = melee.Id;
                attackerSession = sourceSession;
            }
            else if (pvp && origin.Bot is { IsCurrent: true } nativeBot &&
                ReferenceEquals(origin.BotHumanTarget, victim) && reason._sourcePlayerIndex == nativeBot.Slot)
            {
                if (origin.Projectile is not { } botShot)
                {
                    kind = PlayerHurtSourceKind.NativeMeleeBot;
                    botAttacker = nativeBot.Id;
                }
                else if (reason._sourceProjectileLocalIndex == botShot.Slot && reason._sourceProjectileType == botShot.Type)
                {
                    kind = PlayerHurtSourceKind.NativeProjectileBot;
                    botAttacker = nativeBot.Id;
                    projectile = botShot;
                }
            }
            else if (pvp && origin.Projectile is { } shot && reason._sourceProjectileLocalIndex == shot.Slot &&
                reason._sourceProjectileType == shot.Type)
            {
                kind = PlayerHurtSourceKind.NativeProjectile;
                // Hurt can replace a socket or recycle the projectile during its native call.
                if (shot.OwnerSessionId is { } sessionId &&
                    ((uint)shot.Slot >= (uint)global::Terraria.Main.projectile.Length ||
                     global::Terraria.Main.projectile[shot.Slot] is not { } current || current.whoAmI != shot.Slot ||
                     (int)current.key != shot.Key || current.type != shot.Type || CurrentProjectileOwner(current) != sessionId))
                    shot = shot with { OwnerSessionId = null };
                projectile = shot;
            }
            HurtOrigin prior = hurtOrigin;
            // A plugin may perform a separate hit while observing this one. Never lend it the native caller context.
            hurtOrigin = default;
            try
            {
                Publish(new PlayerHurtCompletedEvent(world, before.Id, session, pvp, critical, damage, result,
                    life, victim.statLife, kind, attacker, attackerSession, projectile,
                    reason._sourcePlayerIndex >= 0 ? reason._sourcePlayerIndex : null, botAttacker));
            }
            finally { hurtOrigin = prior; }
        }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "world-events", ServerText("Native player hurt observation failed."), ex); }
        return result;
    }
    private double CompleteBotHurt(NativePlayerHooks.orig_Hurt orig, ServerPlayerActor victim,
        PlayerDeathReason reason, int damage, int direction, bool pvp, bool quiet, bool critical, int cooldown, bool dodgeable)
    {
        var origin = hurtOrigin;
        int life = victim.Player.statLife;
        double result = orig(victim.Player, reason, damage, direction, pvp, quiet, critical, cooldown, dodgeable);
        if (!victim.IsCurrent || !double.IsFinite(result) || result <= 0 || !Observed<WorldBotHurtCompletedEvent>()) return result;
        var kind = PlayerHurtSourceKind.Unverified;
        Guid? attacker = null;
        PlayerId? playerAttacker = null;
        PlayerSessionId? playerAttackerSession = null;
        ProjectileEventSnapshot? projectile = null;
        if (pvp && origin.Bot is { IsCurrent: true } bot && ReferenceEquals(bot.DuelOpponent, victim) &&
            reason._sourcePlayerIndex == bot.Slot)
        {
            if (origin.Projectile is not { } shot)
            {
                kind = PlayerHurtSourceKind.NativeMeleeBot;
                attacker = bot.Id;
            }
            else if (reason._sourceProjectileLocalIndex == shot.Slot && reason._sourceProjectileType == shot.Type)
            {
                kind = PlayerHurtSourceKind.NativeProjectileBot;
                attacker = bot.Id;
                projectile = shot;
            }
        }
        else if (pvp && origin.Melee is { SessionId: { } sourceSession } melee &&
            reason._sourcePlayerIndex == melee.Id.Slot &&
            players!.TryGetSessionPlayer(melee, out var live) &&
            ServerPlayerActors.TryGetHumanDuelActor(live, out var pair) && ReferenceEquals(pair, victim))
        {
            kind = PlayerHurtSourceKind.NativeMeleePlayer;
            playerAttacker = melee.Id;
            playerAttackerSession = sourceSession;
        }
        HurtOrigin prior = hurtOrigin;
        hurtOrigin = default;
        try
        {
            Publish(new WorldBotHurtCompletedEvent(world, victim.Id, victim.Slot, pvp, critical, damage, result,
                life, victim.Player.statLife, kind, attacker, projectile, playerAttacker, playerAttackerSession));
        }
        finally { hurtOrigin = prior; }
        return result;
    }
}
