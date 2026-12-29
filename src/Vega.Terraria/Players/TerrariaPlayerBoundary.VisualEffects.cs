using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Terraria.Networking;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerBoundary : IPlayerVisualOperations, IPlayerGodModeOperations, IPlayerGhostAppearance
{
    public bool HasNativeGhostMode(PlayerSnapshot player) => ghosts.HasNativeMode(player);

    public async ValueTask<(PlayerOperationResult Result, PlayerGhostMode Mode)> SetGhostModeAsync(PlayerSnapshot player,
        bool? enabled, bool allowNative, CancellationToken ownerLifetime, CancellationToken cancellationToken)
    {
        var next = PlayerGhostMode.Off;
        var result = await DispatchAsync("player.ghost", () => ghosts.Set(player, enabled, allowNative, ownerLifetime, out next),
            "player.ghost_failed", cancellationToken).ConfigureAwait(false);
        return (result, next);
    }

    public ValueTask<PlayerOperationResult> ShowCombatTextAsync(PlayerSnapshot recipient, string text, PlayerSnapshot subject,
        ChatColor color, ISceneVisibilityRuntime visibility, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(visibility);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 256 || string.IsNullOrWhiteSpace(text))
            return ValueTask.FromResult(PlayerOperationResult.Failed("player.invalid_combat_text"));
        foreach (char c in text)
            if (char.IsControl(c) || c is '\u2028' or '\u2029')
                return ValueTask.FromResult(PlayerOperationResult.Failed("player.invalid_combat_text"));

        return DispatchAsync("player.combat-text", () =>
        {
            if (!TryGetSessionPlayer(recipient, out _) || !TryGetSessionPlayer(subject, out var live) ||
                global::Terraria.Netplay.Clients[recipient.Id.Slot].State != (int)TerrariaConnectionState.FullyConnected ||
                global::Terraria.Netplay.Clients[subject.Id.Slot].State != (int)TerrariaConnectionState.FullyConnected ||
                !visibility.CanObserve(worldId, recipient.Id, new(SceneEntityKind.Player, subject.Id.Slot)))
                return PlayerOperationResult.NotFound();
            var position = live.position;
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
                return PlayerOperationResult.Failed("player.invalid_combat_text_position");
            global::Terraria.NetMessage.SendData(MessageID.CombatTextString, recipient.Id.Slot,
                text: NetworkText.FromLiteral(text), number: color.Red | (color.Green << 8) | (color.Blue << 16),
                number2: position.X, number3: position.Y + 32f);
            return PlayerOperationResult.Applied();
        }, "player.combat_text_failed", cancellationToken);
    }

    public async ValueTask<(PlayerOperationResult Result, bool Enabled)> SetGodModeAsync(PlayerSnapshot player, bool? enabled,
        CancellationToken cancellationToken = default)
    {
        bool next = false;
        var result = await DispatchAsync("player.godmode", () => GodMode.Set(player, enabled, out next),
            "godmode.failed", cancellationToken).ConfigureAwait(false);
        return (result, next);
    }

    public ValueTask<PlayerOperationResult> RocketAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
        CancellationToken cancellationToken = default) => DispatchAsync("player.rocket", () =>
        {
            if (!TryGetSessionPlayer(player, out var live) || live.dead || live.ghost) return PlayerOperationResult.NotFound();
            if (!global::Terraria.Main.ServerSideCharacter) return PlayerOperationResult.Failed("rocket.native_ssc_required");
            if (!accounts.TryGetBinding(player, out var binding)) return PlayerOperationResult.Failed("rocket.authentication_required");
            return accounts.TryRunWithBinding(binding, () =>
            {
                if (!TryGetSessionPlayer(player, out var current) || current.dead || current.ghost) return PlayerOperationResult.NotFound();
                current.velocity.Y = -50f;
                global::Terraria.NetMessage.SendData(MessageID.PlayerControls, number: current.whoAmI);
                return PlayerOperationResult.Applied();
            }, out PlayerOperationResult result) ? result : PlayerOperationResult.Failed("rocket.authentication_changed");
        }, "rocket.failed", cancellationToken);

    public ValueTask<PlayerOperationResult> AnnoyAsync(PlayerSnapshot player, int seconds, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.annoy", () => soundEffects.Start(player, seconds), "annoy.failed", cancellationToken);

    private static readonly int[] MentionFireworks = [ProjectileID.RocketFireworkRed, ProjectileID.RocketFireworkGreen, ProjectileID.RocketFireworkBlue,
                ProjectileID.RocketFireworkYellow, ProjectileID.RocketFireworksBoxRed, ProjectileID.RocketFireworksBoxGreen,
                ProjectileID.RocketFireworksBoxBlue, ProjectileID.RocketFireworksBoxYellow];

    public ValueTask<PlayerOperationResult> MentionEffectAsync(PlayerSnapshot player) =>
        DispatchAsync("player.mention", () =>
        {
            if (!TryGetSessionPlayer(player, out var live) || live.dead || live.ghost || live.hostile)
                return PlayerOperationResult.NotFound();
            if (live.statLife > 1)
                global::Terraria.NetMessage.SendPlayerHurt(live.whoAmI, PlayerDeathReason.LegacyDefault(), 1, 0,
                    critical: false, pvp: false, hitContext: 0, dodgeable: true, remoteClient: live.whoAmI);
            if (!global::Terraria.Main.projectile.Take(global::Terraria.Main.maxProjectiles).Any(p => !p.active))
                return PlayerOperationResult.Failed("firework.no_free_slot");
            int slot = global::Terraria.Projectile.NewProjectile(new EntitySource_DebugCommand(), live.position - new Vector2(0, 64),
                new Vector2(0, -8), MentionFireworks[Random.Shared.Next(MentionFireworks.Length)], 0, 0);
            if ((uint)slot < (uint)global::Terraria.Main.maxProjectiles) global::Terraria.Main.projectile[slot].Kill();
            return PlayerOperationResult.Applied();
        }, "firework.failed", default);

    public ValueTask<PlayerOperationResult> FireworkAsync(PlayerSnapshot player, FireworkStyle style, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.firework", () =>
        {
            if (!TryGetSessionPlayer(player, out var live) || live.dead || live.ghost) return PlayerOperationResult.NotFound();
            int type = style switch
            {
                FireworkStyle.Red => ProjectileID.RocketFireworkRed, FireworkStyle.Green => ProjectileID.RocketFireworkGreen,
                FireworkStyle.Blue => ProjectileID.RocketFireworkBlue, FireworkStyle.Yellow => ProjectileID.RocketFireworkYellow,
                FireworkStyle.Star => ProjectileID.RocketFireworksBoxRed, FireworkStyle.Spiral => ProjectileID.RocketFireworksBoxGreen,
                FireworkStyle.Rings => ProjectileID.RocketFireworksBoxBlue, FireworkStyle.Flower => ProjectileID.RocketFireworksBoxYellow,
                _ => -1
            };
            if (type < 0) return PlayerOperationResult.Failed("firework.invalid_style");
            bool free = false;
            for (int i = 0; i < global::Terraria.Main.maxProjectiles; i++)
                if (!global::Terraria.Main.projectile[i].active) { free = true; break; }
            if (!free) return PlayerOperationResult.Failed("firework.no_free_slot");
            // Use the vanilla cosmetic projectile AI (zero damage) and normal lifetime/synchronization.
            int slot = global::Terraria.Projectile.NewProjectile(new EntitySource_DebugCommand(), live.Center - new Vector2(0f, 64f),
                new Vector2(0f, -8f), type, 0, 0f);
            return (uint)slot < (uint)global::Terraria.Main.maxProjectiles && global::Terraria.Main.projectile[slot].active
                ? PlayerOperationResult.Applied() : PlayerOperationResult.Failed("firework.no_free_slot");
        }, "firework.failed", cancellationToken);
}
