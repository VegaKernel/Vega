using System.Globalization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Administration;

public sealed class TimeCommand(IWorldEnvironmentService world) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("time", [], ["vega.world.time"],
        Syntax: "time [day|noon|night|midnight|HH:mm]") { HelpText = "Sets the world time." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count == 0)
        {
            var snapshot = await world.CaptureAsync(invocation.WorldId, cancellationToken).ConfigureAwait(false);
            if (snapshot is null) return Unavailable();
            int minutes = (270 + (snapshot.IsDaytime ? 0 : 900) + (int)(snapshot.TimeTicks / 60)) % 1440;
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.time.current", Format(minutes))
                .WithDefaultText("World time: {0}."));
        }

        if (invocation.Arguments.Count != 1 || !TryParse(invocation.Arguments[0], out int minute))
            return new(CommandExecutionStatus.InvalidUsage, "command.time.usage",
                [MessageDescriptor.Error("command.time.usage").WithDefaultText("Usage: time [day|noon|night|midnight|HH:mm].")]);

        int phaseMinute = (minute - 270 + 1440) % 1440;
        bool day = phaseMinute < 900;
        var patch = new WorldEnvironmentPatch(IsDaytime: day, TimeTicks: (day ? phaseMinute : phaseMinute - 900) * 60d);
        var result = await world.PatchAsync(new(invocation.WorldId, patch, invocation.Principal.Name), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("command.time.applied", Format(minute)).WithDefaultText("World time set to {0}."))
            : Unavailable(result.ErrorCode);
    }

    private static bool TryParse(string value, out int minutes)
    {
        minutes = value.ToLowerInvariant() switch { "day" => 270, "noon" => 720, "night" => 1170, "midnight" => 0, _ => -1 };
        if (minutes >= 0) return true;
        string[] parts = value.Split(':');
        if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hour) || hour is < 0 or > 23 ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minute) || minute is < 0 or > 59)
            return false;
        minutes = hour * 60 + minute;
        return true;
    }

    private static string Format(int minute) => FormattableString.Invariant($"{minute / 60:00}:{minute % 60:00}");

    private static CommandExecutionResult Unavailable(string? code = null) => CommandExecutionResult.Failed(
        code ?? "command.time.unavailable", MessageDescriptor.Error("command.time.unavailable").WithDefaultText("Unable to access world time."));
}

public sealed class WindCommand(IWorldEnvironmentService world) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("wind", [], ["vega.world.wind"], Syntax: "wind <mph>") { HelpText = "Changes the wind speed." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 1 ||
            !float.TryParse(invocation.Arguments[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float speed) ||
            !float.IsFinite(speed) || speed is < -40 or > 40)
            return new(CommandExecutionStatus.InvalidUsage, "command.wind.usage",
                [MessageDescriptor.Error("command.wind.usage").WithDefaultText("Usage: wind <speed between -40 and 40 mph>.")]);

        var patch = new WorldEnvironmentPatch(WindSpeed: speed / 50f);
        var result = await world.PatchAsync(new(invocation.WorldId, patch, invocation.Principal.Name), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("command.wind.applied", speed).WithDefaultText("Wind speed set to {0} mph."))
            : CommandExecutionResult.Failed(result.ErrorCode ?? "command.wind.unavailable",
                MessageDescriptor.Error("command.wind.unavailable").WithDefaultText("Unable to set world wind."));
    }
}

public sealed class WorldInfoCommand(IWorldEnvironmentService world) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("worldinfo", [], ["vega.world.info"], Syntax: "worldinfo") { HelpText = "Shows information about the current world." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0) return new(CommandExecutionStatus.InvalidUsage, "worldinfo.usage");
        var snapshot = await world.CaptureAsync(invocation.WorldId, cancellationToken).ConfigureAwait(false);
        if (snapshot is null) return CommandExecutionResult.Failed("worldinfo.unavailable");
        return CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("worldinfo.identity", snapshot.Name ?? snapshot.WorldId.Value, snapshot.WorldId.Value, snapshot.FileIdentity)
                .WithDefaultText("World: {0} | context: {1} | file identity: {2}"),
            MessageDescriptor.Info("worldinfo.size", snapshot.WidthTiles, snapshot.HeightTiles, snapshot.SpawnTileX, snapshot.SpawnTileY)
                .WithDefaultText("Size: {0}x{1}; spawn: ({2}, {3})"),
            MessageDescriptor.Info("worldinfo.mode", snapshot.Seed, snapshot.GameMode, snapshot.Hardmode)
                .WithDefaultText("Seed: {0}; mode: {1}; hardmode: {2}"));
    }
}
