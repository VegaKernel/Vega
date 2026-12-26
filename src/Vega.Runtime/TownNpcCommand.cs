using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;

namespace Vega.Runtime;

internal sealed class TownNpcCommand(TownNpcControl control, TerrariaWorldNpcService npcs, WorldId world,
    string rulesPath) : ICommandHandler
{
    private readonly SemaphoreSlim edits = new(1, 1);
    private const string Syntax = "npc [status|freeze|godmode|home|summon]";
    public CommandDescriptor Descriptor { get; } = new("npc", [], ["npc.use"], Syntax: Syntax);

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.WorldId != world) return CommandExecutionResult.Failed("npc.world");
        if (invocation.Arguments.Count == 0)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("npc.help").WithDefaultText("/" + Syntax));
        string action = invocation.Arguments[0].ToLowerInvariant();
        if (invocation.Arguments.Count != 1 || action is not ("status" or "home" or "summon" or "freeze" or "godmode"))
            return new(CommandExecutionStatus.InvalidUsage, "npc.usage");

        if (action is "freeze" or "godmode")
            return await ConfigureAsync(action, token).ConfigureAwait(false)
                ? Modes(control.Settings)
                : CommandExecutionResult.Failed("npc.unavailable");

        var unavailable = CommandExecutionResult.Failed("npc.unavailable");
        return await npcs.DispatchAsync("npc.town." + action, () =>
        {
            if (action == "home")
            {
                var (housed, homeless) = control.Home();
                return CommandExecutionResult.WithMessages(MessageDescriptor.Success("npc.home", housed, homeless)
                    .WithDefaultText("Sent home: {0}. Sent to spawn: {1}."));
            }
            var report = TownNpcArrivals.Inspect(action == "summon", control);
            if (action == "summon")
                return CommandExecutionResult.WithMessages(MessageDescriptor.Success("npc.summon", report.Spawned, report.Failed)
                    .WithDefaultText("Town NPCs summoned: {0}. Failed: {1}."));
            return CommandExecutionResult.WithMessages([.. Modes(control.Settings).Messages!,
                MessageDescriptor.Info("npc.present", report.Present).WithDefaultText("Present: {0}"),
                MessageDescriptor.Info("npc.eligible", report.Eligible).WithDefaultText("Available: {0}"),
                MessageDescriptor.Info("npc.locked", report.Locked).WithDefaultText("Progression locked: {0}")]);
        }, token, unavailable, unavailable).ConfigureAwait(false);
    }

    private static CommandExecutionResult Modes(TownNpcSettings settings) => CommandExecutionResult.WithMessages(
        settings.Freeze ? MessageDescriptor.Info("npc.frozen").WithDefaultText("Town NPC movement frozen.")
                        : MessageDescriptor.Info("npc.moving").WithDefaultText("Town NPC movement enabled."),
        settings.GodMode ? MessageDescriptor.Info("npc.protected").WithDefaultText("Town NPCs are invulnerable.")
                         : MessageDescriptor.Info("npc.vulnerable").WithDefaultText("Town NPCs can take damage."));

    internal ValueTask<bool> ReloadAsync(CancellationToken token) => ConfigureAsync("reload", token);

    private async ValueTask<bool> ConfigureAsync(string action, CancellationToken token)
    {
        await edits.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = control.Settings;
            var next = action switch
            {
                "freeze" => current with { Freeze = !current.Freeze },
                "godmode" => current with { GodMode = !current.GodMode },
                _ => await Task.Run(() => WorldGameplayRules.Load(rulesPath, world).TownNpcs, token).ConfigureAwait(false)
            };
            if (next is null) return false;
            if (action != "reload")
                await Task.Run(() => WorldGameplayRules.SaveTownNpcs(rulesPath, world, next), token).ConfigureAwait(false);
            // Once persisted, apply the edit even if the issuing player disconnected.
            return await npcs.DispatchAsync("npc.town.configure", () => { control.Apply(next); return true; },
                CancellationToken.None).ConfigureAwait(false);
        }
        finally { edits.Release(); }
    }
}
