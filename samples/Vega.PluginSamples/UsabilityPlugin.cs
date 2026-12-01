using System.Text.Json.Serialization;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Scenes;
using Vega.PluginSdk;

namespace Vega.PluginSamples;

[ApiVersion(1, 0)]
public sealed partial class UsabilityPlugin : VegaPlugin
{

    private IPluginConfig<SampleSettings> settings = null!;
    private SampleState state = new(0);

    public override VegaModuleDescriptor Descriptor { get; } = new(
        "Vega.Samples.Usability",
        "1.0.0",
        ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        var plugin = Context;

        settings = Configuration.Use(
            "settings.json",
            () => new SampleSettings("Welcome to Vega!"),
            value => string.IsNullOrWhiteSpace(value.WelcomeMessage) ? "welcomeMessage is required" : null, type: SampleJson.Default.SampleSettings);
        state = Storage.LoadJson("state.json", () => new SampleState(0), type: SampleJson.Default.SampleState);

        Commands.Register("welcome", "vega.samples.welcome", Welcome, aliases: ["hello"], syntax: "welcome [player]");
        Commands.Register("sampleplayer", "vega.samples.player", PlayerActionAsync, syntax: "sampleplayer <name> <message|kick|teleport>");
        plugin.Commands.Register(new WorldCopyCommand(plugin));
        plugin.Commands.Register(new FakePreviewCommand(plugin));
        plugin.Commands.Register(new VirtualChestPreviewCommand(plugin));
        plugin.Commands.Register(new VirtualSignPreviewCommand(plugin));
        plugin.Commands.Register(new ChestRefillCommand(plugin));
        plugin.Commands.Register(new CustomNpcCommand(plugin));
        Players.OnJoined(_ => state = state with { JoinCount = state.JoinCount + 1 });
        Players.OnEnteredWorld(player => player.SendMessage(settings.Current.WelcomeMessage));
        Players.OnLeft(_ => SaveState());
        World.Npcs.Events.OnNpcKilled(e =>
        {
            if (e.Npc.Boss) Log.Write(OperationsLogLevel.Information, $"Boss {e.Npc.Type} died in {e.Npc.WorldId}.");
        });
        Tasks.Every(TimeSpan.FromMinutes(1),
            () => Log.Write(OperationsLogLevel.Debug, $"Observed {state.JoinCount} joins."));
        _ = Tasks.RunIoAsync(
            cancellationToken => ReadMotdAsync(Storage.DataDirectory, cancellationToken),
            motd => Log.Write(OperationsLogLevel.Information, motd));
    }

    protected override ValueTask OnStoppingAsync(CancellationToken cancellationToken)
    {
        SaveState();
        return ValueTask.CompletedTask;
    }

    private void SaveState() => Storage.SaveJson("state.json", state, SampleJson.Default.SampleState);

    private static async ValueTask<string> ReadMotdAsync(string dataDirectory, CancellationToken cancellationToken)
    {
        string path = Path.Combine(dataDirectory, "motd.txt");
        return File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)
            : "No plugin MOTD configured.";
    }

    private CommandExecutionResult Welcome(PluginCommandContext cmd)
    {
        if (cmd.Arguments.Count == 0)
            return cmd.Reply($"{Players.Online.Count} player(s) online.");
        if (cmd.Arguments.Count != 1) return cmd.Usage();
        if (!Players.TryFindExact(cmd.Arguments[0], out var player))
            return cmd.Error("Player not found.", "player.not_found");

        player.SendMessage("An operator sent you a welcome message.");
        return cmd.Success("Welcome message sent.");
    }

    private async ValueTask<CommandExecutionResult> PlayerActionAsync(PluginCommandContext cmd, CancellationToken token)
    {
        if (cmd.Arguments.Count != 2) return cmd.Usage();
        if (!Players.TryFindExact(cmd.Arguments[0], out var player))
            return cmd.Error("Player not found.", "player.not_found");

        var result = cmd.Arguments[1].ToLowerInvariant() switch
        {
            "message" => await player.SendMessageAsync("Hello from the usability sample.", cancellationToken: token),
            "kick" => await player.KickAsync("Usability sample requested a kick.", token),
            "teleport" => await player.TeleportAsync(player.Position with { X = player.Position.X + 16 }, token),
            _ => Vega.Contracts.Players.PlayerOperationResult.Failed("command.invalid_usage")
        };
        return result.IsSuccess
            ? cmd.Success("Player action applied.")
            : cmd.Error("Player action failed.", result.ErrorCode ?? "player.operation_failed");
    }
    private sealed class WorldCopyCommand(IVegaPluginContext plugin) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new(
            "sampleworldcopy",
            [],
            ["vega.samples.world"],
            Syntax: "sampleworldcopy <sourceX> <sourceY> <targetX> <targetY> <width> <height>");

        public async ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken)
        {
            if (invocation.Arguments.Count != 6 ||
                !int.TryParse(invocation.Arguments[0], out int sourceX) ||
                !int.TryParse(invocation.Arguments[1], out int sourceY) ||
                !int.TryParse(invocation.Arguments[2], out int targetX) ||
                !int.TryParse(invocation.Arguments[3], out int targetY) ||
                !int.TryParse(invocation.Arguments[4], out int width) ||
                !int.TryParse(invocation.Arguments[5], out int height) ||
                width <= 0 || height <= 0)
            {
                return CommandExecutionResult.Failed("command.invalid_usage");
            }

            var sourceBounds = new SceneBounds(sourceX, sourceY, width, height);
            var targetBounds = new SceneBounds(targetX, targetY, width, height);
            var source = await plugin.World.Tiles.CaptureAsync(sourceBounds, cancellationToken);
            var target = await plugin.World.Tiles.CaptureAsync(targetBounds, cancellationToken);
            if (source is null || target is null)
            {
                return CommandExecutionResult.Failed("world.tiles.not_found");
            }

            var result = await plugin.World.Tiles.ReplaceAsync(target, source.Tiles, cancellationToken);
            return result.IsSuccess
                ? CommandExecutionResult.Success
                : CommandExecutionResult.Failed(result.ErrorCode ?? "world.tiles.replace_failed");
        }
    }

    private sealed class ChestRefillCommand(IVegaPluginContext plugin) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new(
            "samplechestrefill",
            [],
            ["vega.samples.chest"],
            Syntax: "samplechestrefill <x> <y> <stack>");

        public async ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken)
        {
            if (invocation.Arguments.Count != 3 ||
                !int.TryParse(invocation.Arguments[0], out int x) ||
                !int.TryParse(invocation.Arguments[1], out int y) ||
                !int.TryParse(invocation.Arguments[2], out int stack) ||
                stack <= 0)
            {
                return CommandExecutionResult.Failed("command.invalid_usage");
            }

            var chest = await plugin.World.Chests.CaptureAsync(x, y, cancellationToken);
            if (chest is null)
            {
                return CommandExecutionResult.Failed("chest.not_found");
            }

            var items = chest.Items
                .Select(item => item.ItemType == 0 ? item : item with { Stack = stack })
                .ToArray();
            var result = await plugin.World.Chests.ReplaceAsync(
                chest,
                items,
                chest.Name,
                cancellationToken);
            return result.IsSuccess
                ? CommandExecutionResult.Success
                : CommandExecutionResult.Failed(result.ErrorCode ?? "chest.replace_failed");
        }
    }

    private sealed record SampleSettings(string WelcomeMessage);
    private sealed record SampleState(int JoinCount);
    [JsonSerializable(typeof(SampleSettings))]
    [JsonSerializable(typeof(SampleState))]
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    private partial class SampleJson : JsonSerializerContext { }
}
