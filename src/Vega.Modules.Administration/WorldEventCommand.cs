using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Administration;

public sealed class WorldEventCommand : ICommandHandler
{
    private const string Syntax = "worldevent <meteor|fullmoon|bloodmoon|eclipse|sandstorm|lanternsnight|meteorshower> [on|off] | worldevent rain [slime|coin] | worldevent invasion [type] [wave]";
    private readonly IWorldEnvironmentService world;
    private readonly NativeWorldEvent? shortcut;

    public WorldEventCommand(IWorldEnvironmentService world, NativeWorldEvent? shortcut = null)
    {
        this.world = world;
        this.shortcut = shortcut;
        if (shortcut is not { } kind)
            Descriptor = new("worldevent", [], ["vega.world.events", "tshock.world.events"], Syntax: Syntax);
        else
        {
            string name = kind == NativeWorldEvent.Meteor ? "dropmeteor" : kind.ToString().ToLowerInvariant();
            Descriptor = new(name, [], Permissions(kind), Syntax: name + (kind is NativeWorldEvent.Meteor or NativeWorldEvent.FullMoon ? "" : " [on|off]"));
        }
    }

    public CommandDescriptor Descriptor { get; }

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (Parse(invocation.Arguments) is not { } change)
            return new(CommandExecutionStatus.InvalidUsage, "worldevent.usage",
                [MessageDescriptor.Error("worldevent.usage", Descriptor.Syntax).WithDefaultText("Usage: {0}.")]);
        if (!Permissions(change.Event).Any(invocation.Principal.HasPermission)) return new(CommandExecutionStatus.Forbidden,
            "command.permission_denied", [MessageDescriptor.Error("command.permission_denied").WithDefaultText("Permission denied.")]);
        if (shortcut is null && IsInvasionSelector(invocation.Arguments[0]) &&
            change.Event != NativeWorldEvent.CurrentInvasion && Permissions(NativeWorldEvent.CurrentInvasion).Any(invocation.Principal.HasPermission))
            change = change with { EndCurrentInvasionIfActive = true };
        var result = await world.PatchAsync(new(invocation.WorldId, new(NativeEvent: change), invocation.Principal.Name), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            string code = result.ErrorCode ?? "worldevent.failed";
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
        if (result.EndedCurrentInvasion)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Success("worldevent.invasion_stopped").WithDefaultText("Stopped the current invasion."));
        if (change.Event == NativeWorldEvent.Meteor)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Success("worldevent.meteor").WithDefaultText("A meteor has been triggered."));
        bool enabled = result.Snapshot?.NativeEvents.Contains(change.Event) ?? change.Enabled;
        return CommandExecutionResult.WithMessages(enabled
            ? MessageDescriptor.Success("worldevent.started", change.Event).WithDefaultText("Started {0}.")
            : MessageDescriptor.Success("worldevent.stopped", change.Event).WithDefaultText("Stopped {0}."));
    }

    private NativeWorldEventChange? Parse(IReadOnlyList<string> args)
    {
        if (shortcut is { } kind)
            return args.Count <= 1 ? ParseToggle(kind, args.Count == 0 ? null : args[0]) : null;
        if (args.Count == 0) return null;
        if (IsInvasionSelector(args[0])) return ParseInvasion(args);
        if (args.Count > 2) return null;

        string name = args[0].ToLowerInvariant() switch
        {
            "dropmeteor" => "meteor",
            "full moon" => "fullmoon",
            "blood moon" => "bloodmoon",
            "lanterns" or "lanternsnight" => "lanternnight",
            var other => other
        };
        if (!Enum.TryParse<NativeWorldEvent>(name, true, out var selected) ||
            !string.Equals(selected.ToString(), name, StringComparison.OrdinalIgnoreCase)) return null;
        return ParseToggle(selected, args.Count == 2 ? args[1] : null);
    }

    private static NativeWorldEventChange? ParseToggle(NativeWorldEvent kind, string? argument)
    {
        string? arg = argument?.ToLowerInvariant();
        if (kind == NativeWorldEvent.Rain && arg is "slime" or "coin")
            return new(arg == "slime" ? NativeWorldEvent.SlimeRain : NativeWorldEvent.CoinRain, true, Toggle: true);
        if (kind == NativeWorldEvent.CurrentInvasion || arg is not (null or "on" or "off")) return null;
        bool oneShot = kind is NativeWorldEvent.FullMoon or NativeWorldEvent.Meteor;
        if (oneShot && arg == "off") return null;
        return new(kind, arg != "off", Toggle: !oneShot && arg is null);
    }

    private static bool IsInvasionSelector(string name) =>
        name.Equals("invade", StringComparison.OrdinalIgnoreCase) || name.Equals("invasion", StringComparison.OrdinalIgnoreCase);

    private static NativeWorldEventChange? ParseInvasion(IReadOnlyList<string> args)
    {
        if (args.Count == 1) return new(NativeWorldEvent.CurrentInvasion, false);
        if (args.Count > 3) return null;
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
            return args.Count == 2 ? new(kind, true, Toggle: true) : null;

        int wave = 1;
        if (args.Count == 3 && (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out wave) || wave < 1))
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
        string canonical = "tshock.world.events." + category;
        string? legacy = category switch
        {
            "meteor" => "tshock.world.time.dropmeteor", "fullmoon" or "bloodmoon" or "eclipse" => "tshock.world.time." + category,
            "invasion" => "tshock.npc.invade", "sandstorm" or "rain" => "tshock.world." + category, _ => null
        };
        string vega = "vega.world.events." + (kind == NativeWorldEvent.CurrentInvasion ? "invasion" : name);
        return legacy is null ? [vega, canonical] : [vega, canonical, legacy];
    }
}
