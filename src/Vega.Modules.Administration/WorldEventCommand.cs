using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Administration;

public sealed class WorldEventCommand(IWorldEnvironmentService world, IPlayerDirectory? players = null, IPlayerMessenger? messenger = null) : ICommandHandler
{
    private const string EventTypes = "meteor, fullmoon, bloodmoon, eclipse, invasion, sandstorm, rain, lanternsnight, meteorshower";
    private const string InvasionTypes = "goblins, snowmen, pirates, pumpkinmoon, frostmoon, martians";
    public CommandDescriptor Descriptor { get; } = new("worldevent", [], ["vega.world.events"],
        Syntax: "worldevent <event type>") { HelpText = "Enables starting and stopping various world events." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (Parse(invocation.Arguments) is not { } change)
            return Usage(invocation.Arguments);
        if (!Permissions(change.Event).Any(invocation.Principal.HasPermission)) return new(CommandExecutionStatus.Forbidden,
            "command.permission_denied", [MessageDescriptor.Error("command.permission_denied").WithDefaultText("Permission denied.")]);
        if (IsInvasionSelector(invocation.Arguments[0]) &&
            change.Event != NativeWorldEvent.CurrentInvasion && Permissions(NativeWorldEvent.CurrentInvasion).Any(invocation.Principal.HasPermission))
            change = change with { EndCurrentInvasionIfActive = true };
        var result = await world.PatchAsync(new(invocation.WorldId, new(NativeEvent: change), invocation.Principal.Name), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            string code = result.ErrorCode ?? "worldevent.failed";
            if (code == "world.event.no_invasion") return InvasionUsage();
            return CommandExecutionResult.Failed(code, MessageDescriptor.Error(code).WithDefaultText(code switch
            {
                "world.event.meteor_declined" => "Terraria could not place a meteor in this world.",
                "world.event.meteor_no_players" => "A player must be in the world for Terraria to place a meteor.",
                "world.event.invasion_unavailable" => "Terraria could not start this invasion in the current world.",
                "world.event.no_invasion" => "There is no ongoing invasion. Specify an invasion type to start.",
                "world.event.conflict" => "Another world event is already active.",
                "world.event.slime_rain_conflict" => "Slime rain cannot be activated during normal rain. Stop the normal rainstorm and try again.",
                "world.event.coin_rain_unavailable" => "Coin rain requires a world with a normal surface.",
                _ => GetText($"World event failed ({code}).")
            }));
        }
        var kind = result.EndedCurrentInvasion ? NativeWorldEvent.CurrentInvasion : change.Event;
        bool enabled = result.Snapshot?.NativeEvents.Contains(kind) ?? change.Enabled;
        bool personal = invocation.Silent && kind is NativeWorldEvent.Meteor or NativeWorldEvent.FullMoon
            or NativeWorldEvent.BloodMoon or NativeWorldEvent.Eclipse or NativeWorldEvent.LanternNight;
        string actor = invocation.Principal is IPlayerCommandPrincipal sender ? sender.PlayerName : invocation.Principal.Name;
        FormattableString announcement = System.Runtime.CompilerServices.FormattableStringFactory.Create(
            Announcement(kind, enabled, personal), actor, change.Wave ?? 1);
        if (!personal && players is not null && messenger is not null)
        {
            foreach (var player in players.SnapshotOnlinePlayers())
            {
                if (player.WorldId != invocation.WorldId || invocation.Principal is IPlayerCommandPrincipal source &&
                    source.PlayerId == player.Id) continue;
                await messenger.SendChatMessageAsync(player, ForPlayer(player.Id, announcement), ChatColor.ForSeverity(MessageSeverity.Info), cancellationToken).ConfigureAwait(false);
            }
        }
        var message = MessageDescriptor.Info("worldevent.announcement", announcement.GetArguments()).WithDefaultText(announcement.Format);
        return kind == NativeWorldEvent.Rain
            ? CommandExecutionResult.WithMessages(message,
                MessageDescriptor.Info("worldevent.rain_slime_hint", "/worldevent rain slime").WithDefaultText("Use \"{0}\" to start slime rain!"),
                MessageDescriptor.Info("worldevent.rain_coin_hint", "/worldevent rain coin").WithDefaultText("Use \"{0}\" to start coin rain!"))
            : CommandExecutionResult.WithMessages(message);
    }

    private CommandExecutionResult Usage(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
            return new(CommandExecutionStatus.InvalidUsage, "worldevent.usage",
                [MessageDescriptor.Error("worldevent.usage", "/" + Descriptor.Syntax).WithDefaultText("Invalid syntax. Proper syntax: {0}."),
                 MessageDescriptor.Error("worldevent.valid_events", EventTypes).WithDefaultText("Valid event types: {0}."),
                 MessageDescriptor.Error("worldevent.valid_invasions_event", InvasionTypes).WithDefaultText("Valid invasion types if spawning an invasion: {0}.")]);
        return IsInvasionSelector(arguments[0]) ? InvasionUsage() : new(CommandExecutionStatus.InvalidUsage, "worldevent.usage",
            [MessageDescriptor.Error("worldevent.invalid_event", EventTypes).WithDefaultText("Invalid event type. Valid event types: {0}.")]);
    }

    private static CommandExecutionResult InvasionUsage() => new(CommandExecutionStatus.InvalidUsage, "worldevent.invasion_usage",
        [MessageDescriptor.Error("worldevent.invasion_usage", "/worldevent invasion [invasion type] [invasion wave]").WithDefaultText("Invalid syntax. Proper syntax: {0}."),
         MessageDescriptor.Error("worldevent.valid_invasions", InvasionTypes).WithDefaultText("Valid invasion types: {0}.")]);

    private static string Announcement(NativeWorldEvent kind, bool enabled, bool personal) => kind switch
    {
        NativeWorldEvent.Meteor => personal ? "A meteor has been triggered." : "{0} triggered a meteor.",
        NativeWorldEvent.FullMoon => personal ? "Started a full moon event." : "{0} started a full moon event.",
        NativeWorldEvent.BloodMoon when personal => enabled ? "Started a blood moon event." : "Stopped the current blood moon event.",
        NativeWorldEvent.BloodMoon => enabled ? "{0} started a blood moon event." : "{0} stopped the current blood moon.",
        NativeWorldEvent.Eclipse when personal => enabled ? "Started an eclipse." : "Stopped the current eclipse.",
        NativeWorldEvent.Eclipse => enabled ? "{0} started an eclipse." : "{0} stopped an eclipse.",
        NativeWorldEvent.LanternNight when personal => enabled ? "Lanterns are now up." : "Lanterns are now down.",
        NativeWorldEvent.LanternNight => enabled ? "{0} started a lantern night." : "{0} stopped the lantern night.",
        NativeWorldEvent.MeteorShower => enabled ? "{0} started a meteor shower." : "{0} stopped the meteor shower.",
        NativeWorldEvent.Sandstorm => enabled ? "{0} started a sandstorm event." : "{0} stopped the current sandstorm event.",
        NativeWorldEvent.Rain => enabled ? "{0} caused it to rain." : "{0} ended the rain.",
        NativeWorldEvent.CoinRain => enabled ? "{0} caused it to coin rain." : "{0} ended the coin rain.",
        NativeWorldEvent.SlimeRain => enabled ? "{0} caused it to rain slime." : "{0} ended the slime rain.",
        NativeWorldEvent.GoblinArmy => "{0} has started a goblin army invasion.",
        NativeWorldEvent.SnowLegion => "{0} has started a snow legion invasion.",
        NativeWorldEvent.PirateInvasion => "{0} has started a pirate invasion.",
        NativeWorldEvent.MartianMadness => "{0} has started a martian invasion.",
        NativeWorldEvent.PumpkinMoon => "{0} started the pumpkin moon at wave {1}!",
        NativeWorldEvent.FrostMoon => "{0} started the frost moon at wave {1}!",
        _ => "{0} has ended the current invasion event."
    };

    private static NativeWorldEventChange? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return null;
        if (IsInvasionSelector(args[0])) return ParseInvasion(args);
        return args[0].ToLowerInvariant() switch
        {
            "meteor" => new(NativeWorldEvent.Meteor, true),
            "fullmoon" or "full moon" => new(NativeWorldEvent.FullMoon, true),
            "bloodmoon" or "blood moon" => new(NativeWorldEvent.BloodMoon, true, Toggle: true),
            "eclipse" => new(NativeWorldEvent.Eclipse, true, Toggle: true),
            "sandstorm" => new(NativeWorldEvent.Sandstorm, true, Toggle: true),
            "lanterns" or "lanternsnight" => new(NativeWorldEvent.LanternNight, true, Toggle: true),
            "meteorshower" => new(NativeWorldEvent.MeteorShower, true, Toggle: true),
            "rain" => new(args.Count > 1 ? args[1].ToLowerInvariant() switch
            {
                "slime" => NativeWorldEvent.SlimeRain,
                "coin" => NativeWorldEvent.CoinRain,
                _ => NativeWorldEvent.Rain
            } : NativeWorldEvent.Rain, true, Toggle: true),
            _ => null
        };
    }

    private static bool IsInvasionSelector(string name) =>
        name.Equals("invade", StringComparison.OrdinalIgnoreCase) || name.Equals("invasion", StringComparison.OrdinalIgnoreCase);

    private static NativeWorldEventChange? ParseInvasion(IReadOnlyList<string> args)
    {
        if (args.Count == 1) return new(NativeWorldEvent.CurrentInvasion, false);
        NativeWorldEvent? invasion = args[1].ToLowerInvariant() switch
        {
            "goblin" or "goblins" => NativeWorldEvent.GoblinArmy,
            "snowman" or "snowmen" => NativeWorldEvent.SnowLegion,
            "pirate" or "pirates" => NativeWorldEvent.PirateInvasion,
            "martian" or "martians" => NativeWorldEvent.MartianMadness,
            "pumpkin" or "pumpkinmoon" => NativeWorldEvent.PumpkinMoon,
            "frost" or "frostmoon" => NativeWorldEvent.FrostMoon,
            _ => null
        };
        if (invasion is not { } kind) return null;
        if (kind is not (NativeWorldEvent.PumpkinMoon or NativeWorldEvent.FrostMoon))
            return new(kind, true, Toggle: true);

        int wave = 1;
        if (args.Count >= 3 && (!int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out wave) || wave is < 1 or > 20))
            return null;
        return new(kind, true, Wave: wave);
    }

    private static string[] Permissions(NativeWorldEvent kind)
    {
        string name = kind.ToString().ToLowerInvariant();
        string category = kind switch
        {
            NativeWorldEvent.CurrentInvasion or NativeWorldEvent.PumpkinMoon or NativeWorldEvent.FrostMoon or NativeWorldEvent.GoblinArmy or NativeWorldEvent.SnowLegion or NativeWorldEvent.PirateInvasion or NativeWorldEvent.MartianMadness => "invasion",
            NativeWorldEvent.SlimeRain or NativeWorldEvent.CoinRain => "rain",
            NativeWorldEvent.LanternNight => "lanternsnight",
            _ => name
        };
        string canonical = "vega.world.events." + category;
        string? legacy = category switch
        {
            "meteor" => "vega.world.time.dropmeteor", "fullmoon" or "bloodmoon" or "eclipse" => "vega.world.time." + category,
            "invasion" => "vega.npc.invade", "sandstorm" or "rain" => "vega.world." + category, _ => null
        };
        string vega = "vega.world.events." + (kind == NativeWorldEvent.CurrentInvasion ? "invasion" : name);
        return legacy is null ? [vega, canonical] : [vega, canonical, legacy];
    }
}
