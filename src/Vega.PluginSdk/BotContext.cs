using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Server-owned player actors in the current native world.</summary>
public interface IPluginWorldBots
{
    /// <summary>Creates a bot at a pixel position (or world spawn when omitted), or returns null when the world capacity or per-tick creation budget is exhausted.</summary>
    ValueTask<IPluginBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default);
}

/// <summary>A bot owned by the current plugin activation. Dispose to remove it.</summary>
public interface IPluginBot : IDisposable
{
    /// <summary>Unique identity of this actor, never reused when a native slot is recycled.</summary>
    Guid Id { get; }
    /// <summary>Returns a detached snapshot, or null if the actor has retired.</summary>
    ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default);
    /// <summary>Steers toward a pixel position using native player movement.</summary>
    ValueTask<bool> MoveAsync(PlayerPosition position, CancellationToken cancellationToken = default);
    /// <summary>Follows this exact connected player session; stops if it leaves.</summary>
    ValueTask<bool> FollowAsync(PluginPlayer player, CancellationToken cancellationToken = default);
    /// <summary>Defends the specified player session, or patrols the current position when omitted. Summon policy allows one supported contact minion.</summary>
    ValueTask<bool> GuardAsync(PluginPlayer? player = null, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default);
    /// <summary>Collects nearby available items into the actor inventory.</summary>
    ValueTask<bool> CollectAsync(CancellationToken cancellationToken = default);
    /// <summary>Mines accessible ore inside the specified bounded tile rectangle.</summary>
    ValueTask<bool> MineAsync(BotMiningArea area, CancellationToken cancellationToken = default);
    /// <summary>Returns to the exact player session using native movement.</summary>
    ValueTask<bool> ReturnAsync(PluginPlayer player, CancellationToken cancellationToken = default);
    /// <summary>Returns detached inventory slots.</summary>
    ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default);
    /// <summary>Starts a reciprocal native duel between two bots owned by this activation. Neither becomes a network PvP participant.</summary>
    ValueTask<bool> DuelAsync(IPluginBot opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default);
    /// <summary>Starts experimental sparring with an exact, currently PvP-enabled player session. The weapon policy applies to the bot.
    /// The server computes native bot melee/projectile hits and native player melee hits; player projectile hits and client damage claims are not used.</summary>
    ValueTask<bool> DuelAsync(PluginPlayer opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default);
    /// <summary>Sets native invulnerability for this actor only, cleared when it retires.</summary>
    ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default);
    /// <summary>Assigns an item to a bot slot. Zero type and stack clear the slot.</summary>
    ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default);
    /// <summary>Clears the movement intention and returns the bot to idle.</summary>
    ValueTask<bool> StopAsync(CancellationToken cancellationToken = default);
}

internal static partial class VegaPluginRuntime
{
    private sealed class PluginBots(IPluginWorldContext context) : IPluginWorldBots, IDisposable
    {
        private readonly object gate = new();
        private readonly HashSet<IWorldBot> owned = [];
        private bool tracked, disposed;

        public async ValueTask<IPluginBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default)
        {
            if (context.WorldServices.Bots is not { } service) return null;
            var bot = await context.RunWorldOperation((service, name, position),
                static (s, token) => s.service.CreateAsync(s.name, s.position, token), cancellationToken).ConfigureAwait(false);
            if (bot is null) return null;
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed || !context.IsActive, this);
                    if (!tracked) { context.Track(this); tracked = true; }
                    owned.RemoveWhere(static actor => actor.IsRetired);
                    owned.Add(bot);
                    return new PluginBot(context, bot);
                }
            }
            catch { bot.Dispose(); throw; }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                foreach (var bot in owned) bot.Dispose();
                owned.Clear();
            }
        }
    }

    private sealed class PluginBot(IPluginWorldContext context, IWorldBot bot) : IPluginBot
    {
        private IPluginWorldContext Context => context;
        public Guid Id => bot.Id;
        public void Dispose() => bot.Dispose();
        public ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation(bot, static (actor, token) => actor.CaptureAsync(token), cancellationToken)
                : ValueTask.FromResult<WorldBotSnapshot?>(null);
        public ValueTask<bool> MoveAsync(PlayerPosition position, CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation((bot, position), static (s, token) => s.bot.MoveAsync(s.position, token), cancellationToken)
                : ValueTask.FromResult(false);
        public ValueTask<bool> FollowAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation((bot, player.Snapshot), static (s, token) => s.bot.FollowAsync(s.Snapshot, token), cancellationToken)
                : ValueTask.FromResult(false);
        public ValueTask<bool> GuardAsync(PluginPlayer? player = null, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) =>
            Configure(WorldBotMode.Guard, player?.Snapshot, null, cancellationToken, weapon);
        public ValueTask<bool> CollectAsync(CancellationToken cancellationToken = default) =>
            Configure(WorldBotMode.Collect, null, null, cancellationToken);
        public ValueTask<bool> MineAsync(BotMiningArea area, CancellationToken cancellationToken = default) =>
            Configure(WorldBotMode.Mine, null, area, cancellationToken);
        public ValueTask<bool> ReturnAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
            Configure(WorldBotMode.Return, player.Snapshot, null, cancellationToken);
        public ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation(bot, static (actor, token) => actor.InventoryAsync(token), cancellationToken)
                : ValueTask.FromResult<IReadOnlyList<BotInventoryItem>>([]);
        public ValueTask<bool> DuelAsync(IPluginBot opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) =>
            context.IsActive && opponent is PluginBot other && other.Id != Id && ReferenceEquals(other.Context, context)
                ? context.RunWorldOperation((bot, opponent.Id, weapon), static (s, token) => s.bot.DuelAsync(s.Id, s.weapon, token), cancellationToken)
                : ValueTask.FromResult(false);
        public ValueTask<bool> DuelAsync(PluginPlayer opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation((bot, opponent.Snapshot, weapon), static (s, token) => s.bot.DuelPlayerAsync(s.Snapshot, s.weapon, token), cancellationToken)
                : ValueTask.FromResult(false);
        public ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation((bot, enabled), static (s, token) => s.bot.SetGodModeAsync(s.enabled, token), cancellationToken)
                : ValueTask.FromResult(false);
        public ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation((bot, item), static (s, token) => s.bot.EquipAsync(s.item, token), cancellationToken)
                : ValueTask.FromResult(false);
        private ValueTask<bool> Configure(WorldBotMode mode, PlayerSnapshot? target, BotMiningArea? area, CancellationToken token, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic) =>
            context.IsActive ? context.RunWorldOperation((bot, mode, target, area, weapon),
                static (s, ct) => s.bot.ConfigureAsync(s.mode, s.target, s.area, s.weapon, ct), token) : ValueTask.FromResult(false);
        public ValueTask<bool> StopAsync(CancellationToken cancellationToken = default) =>
            context.IsActive ? context.RunWorldOperation(bot, static (actor, token) => actor.StopAsync(token), cancellationToken)
                : ValueTask.FromResult(false);
    }
}
