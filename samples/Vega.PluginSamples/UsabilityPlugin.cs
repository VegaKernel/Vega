using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.PluginSamples;

[ApiVersion(1, 0)]
public sealed class UsabilityPlugin : VegaPlugin
{

    private IPluginConfig<SampleSettings> settings = null!;
    private SampleState state = new(0);
    private IPluginBot? bot;
    private IPluginBot? duelA, duelB;
    private int duelHits, duelProjectileHits;
    private readonly SemaphoreSlim botCommands = new(1, 1);

    public override VegaModuleDescriptor Descriptor { get; } = new(
        "Vega.Samples.Usability",
        "1.0.0",
        ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        var plugin = Context;

        settings = Configuration.Use<SampleSettings>(validate:
            value => string.IsNullOrWhiteSpace(value.WelcomeMessage) ? "welcomeMessage is required" : null);
        state = Storage.LoadJson("state.json", () => new SampleState(0));

        Commands.Register("welcome", "vega.samples.welcome", Welcome, aliases: ["hello"], syntax: "welcome [player]");
        Commands.Register("sampleplayer", "vega.samples.player", PlayerActionAsync, syntax: "sampleplayer <name> <message|kick|teleport>");
        Commands.Register("samplebot", "vega.samples.world", BotAsync, syntax: "samplebot create|move <pixelX> <pixelY> | follow <player> | spar <player> [melee|bow|gun|magic|automatic] | guard [melee|bow|gun|magic|summon|automatic] | collect | mine <x> <y> <w> <h> | equip <slot> <item> <stack> | god on|off | inventory | stop | info | remove");
        Commands.Register("sampleduel", "vega.samples.world", DuelAsync, syntax: "sampleduel start <pixelX> <pixelY> [bow|fire|magic] | info | stop");
        World.Events.OnBotHurtCompleted(hit =>
        {
            if (hit.SourceKind is PlayerHurtSourceKind.NativeMeleeBot or PlayerHurtSourceKind.NativeProjectileBot &&
                ((hit.NativeAttacker == duelA?.Id && hit.Victim == duelB?.Id) ||
                 (hit.NativeAttacker == duelB?.Id && hit.Victim == duelA?.Id)))
            {
                Interlocked.Increment(ref duelHits);
                if (hit.SourceKind == PlayerHurtSourceKind.NativeProjectileBot) Interlocked.Increment(ref duelProjectileHits);
            }
        });
        plugin.Commands.Register(new WorldCopyCommand(plugin));
        plugin.Commands.Register(new FakePreviewCommand(plugin));
        plugin.Commands.Register(new VirtualChestPreviewCommand(plugin));
        plugin.Commands.Register(new VirtualSignPreviewCommand(plugin));
        plugin.Commands.Register(new ChestRefillCommand(plugin));
        plugin.Commands.Register(new CustomNpcCommand(plugin));
        Commands.Register("samplewallet", "vega.samples.wallet", SampleEconomyCommand.RunAsync(Economy),
            syntax: "samplewallet <provider> <scope> <currency>");
        Players.OnJoined(_ => state = state with { JoinCount = state.JoinCount + 1 });
        Players.OnEnteredWorld(player => player.SendMessage(settings.Current.WelcomeMessage));
        Players.OnLeft(_ => SaveState());
        if (settings.Current.ChatAboveHeads && Chat.PublicChatAvailable)
            Chat.OnPublicChatAccepted(ShowChatAboveHead);
        World.Npcs.Events.OnNpcKilled(e =>
        {
            if (e.Npc.Boss) Log.Write(OperationsLogLevel.Information, $"Boss {e.Npc.Type} died in {e.Npc.WorldId}.");
        });
        Tasks.Every(TimeSpan.FromMinutes(1),
            () => Log.Write(OperationsLogLevel.Debug, $"Observed {state.JoinCount} joins."));
        _ = Tasks.RunIoAsync(async token =>
            Log.Write(OperationsLogLevel.Information, await ReadMotdAsync(Storage.DataDirectory, token)));
    }

    protected override ValueTask OnStoppingAsync(CancellationToken cancellationToken)
    {
        SaveState();
        return ValueTask.CompletedTask;
    }

    private void SaveState() => Storage.SaveJson("state.json", state);

    private void ShowChatAboveHead(PublicChatAcceptedObservation message)
    {
        if (!Players.TryGetSession(message.PlayerId, message.SessionId, message.WorldId, out var speaker)) return;
        var text = ChatText.StripTags(message.Content);
        if (text.Length > 256 || string.IsNullOrWhiteSpace(text)) return;

        // Only the original public audience can see this message, even after a slot is reused.
        const int radius = 60 * 16;
        var origin = speaker.Position;
        var color = message.Color ?? new ChatColor(255, 255, 255);
        foreach (var recipient in message.Recipients)
        {
            if (!Players.TryGetSession(recipient.PlayerId, recipient.SessionId, message.WorldId, out var viewer) ||
                viewer.Snapshot.Platform.Kind == ClientPlatformKind.Mobile) continue;
            float dx = viewer.Position.X - origin.X, dy = viewer.Position.Y - origin.Y;
            if (dx * dx + dy * dy < radius * radius)
                viewer.ShowCombatText(text, speaker, color);
        }
    }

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
        var matches = Players.FindByNameOrSlot(cmd.Arguments[0]);
        if (matches.Count == 0) return cmd.Error("Player not found.", "player.not_found");
        if (matches.Count != 1) return cmd.Error("Multiple players match. Use tsn:<name> or tsi:<slot>.");

        matches[0].SendMessage("An operator sent you a welcome message.");
        return cmd.Success("Welcome message sent.");
    }

    private async ValueTask<CommandExecutionResult> DuelAsync(PluginCommandContext cmd, CancellationToken token)
    {
        await botCommands.WaitAsync(token);
        try
        {
            var args = cmd.Arguments;
            if (args.Count == 1 && args[0] == "stop")
            {
                duelA?.Dispose(); duelB?.Dispose();
                duelA = duelB = null;
                return cmd.Success("Duel retired.");
            }
            if (args.Count == 1 && args[0] == "info")
            {
                var a = duelA is null ? null : await duelA.CaptureAsync(token);
                var b = duelB is null ? null : await duelB.CaptureAsync(token);
                return cmd.Reply($"Duel hits={Volatile.Read(ref duelHits)}, projectile={Volatile.Read(ref duelProjectileHits)}, life={a?.Life}/{b?.Life}, mana={a?.Mana}/{b?.Mana}");
            }
            if (args.Count is not (3 or 4) || args[0] != "start" || (args.Count == 4 && args[3] is not ("bow" or "fire" or "magic")) ||
                !float.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(args[2], System.Globalization.CultureInfo.InvariantCulture, out float y)) return cmd.Usage();
            if (duelA is not null || duelB is not null) return cmd.Error("Stop the existing duel first.");
            Volatile.Write(ref duelHits, 0);
            Volatile.Write(ref duelProjectileHits, 0);
            bool ranged = args.Count == 4;
            bool magic = ranged && args[3] == "magic";
            bool fire = ranged && args[3] == "fire";
            duelA = await World.Bots.CreateAsync("DuelA", new(x, y), token);
            duelB = await World.Bots.CreateAsync("DuelB", new(x + (ranged ? -100 : 23), y), token);
            bool equipped = duelA is not null && duelB is not null;
            if (equipped && magic)
                equipped = await duelA!.EquipAsync(new(6, 739, 1), token) &&
                    await duelB!.EquipAsync(new(6, 739, 1), token) &&
                    await duelA.EquipAsync(new(7, 110, 4), token) && await duelB.EquipAsync(new(7, 110, 4), token);
            if (equipped && fire)
                equipped = await duelA!.EquipAsync(new(54, 41, 40), token) && await duelB!.EquipAsync(new(54, 41, 40), token);
            if (equipped && await duelA!.DuelAsync(duelB!, magic ? BotWeaponPolicy.Magic :
                ranged ? BotWeaponPolicy.Bow : BotWeaponPolicy.Melee, token))
                return cmd.Success("Duel started.");
            duelA?.Dispose(); duelB?.Dispose(); duelA = duelB = null;
            return cmd.Error("Duel unavailable.");
        }
        finally { botCommands.Release(); }
    }
    private async ValueTask<CommandExecutionResult> BotAsync(PluginCommandContext cmd, CancellationToken token)
    {
        await botCommands.WaitAsync(token);
        try
        {
            var args = cmd.Arguments;
            if (args.Count == 3 && int.TryParse(args[1], out int x) && int.TryParse(args[2], out int y))
            {
                if (args[0] == "create")
                {
                    if (bot is not null) return cmd.Error("Remove the existing bot first.");
                    bot = await World.Bots.CreateAsync("SampleBot", new(x, y), token);
                    return bot is not null ? cmd.Success("Bot created.") : cmd.Error("Bot unavailable.");
                }
                if (args[0] == "move" && bot is not null)
                    return await bot.MoveAsync(new(x, y), token) ? cmd.Success("Movement set.") : cmd.Error("Bot unavailable.");
            }
            if (bot is null) return cmd.Error("Create a bot first.");
            if (args.Count == 2 && args[0] == "follow" && Players.TryFindExact(args[1], out var player))
                return await bot.FollowAsync(player, token) ? cmd.Success("Following player.") : cmd.Error("Bot unavailable.");
            if (args.Count is 1 or 2 && args[0] == "guard")
            {
                var weapon = BotWeaponPolicy.Automatic;
                if (args.Count == 2 && (!Enum.TryParse<BotWeaponPolicy>(args[1], true, out weapon) || !Enum.IsDefined(weapon))) return cmd.Usage();
                return await bot.GuardAsync(weapon: weapon, cancellationToken: token) ? cmd.Success("Guarding.") : cmd.Error("Bot unavailable.");
            }
            if (args.Count == 1 && args[0] == "collect")
                return await bot.CollectAsync(token) ? cmd.Success("Collecting.") : cmd.Error("Bot unavailable.");
            if (args.Count is 2 or 3 && args[0] == "spar")
            {
                if (!Players.TryFindExact(args[1], out var duelPlayer)) return cmd.Error("Player not found.");
                var weapon = BotWeaponPolicy.Melee;
                if (args.Count == 3 && (!Enum.TryParse<BotWeaponPolicy>(args[2], true, out weapon) || !Enum.IsDefined(weapon))) return cmd.Usage();
                return await bot.DuelAsync(duelPlayer, weapon, token) ? cmd.Success("Player sparring started.") : cmd.Error("Player sparring unavailable.");
            }
            if (args.Count == 5 && args[0] == "mine" && int.TryParse(args[1], out int tx) && int.TryParse(args[2], out int ty)
                && int.TryParse(args[3], out int w) && int.TryParse(args[4], out int h))
                return await bot.MineAsync(new(tx, ty, w, h), token) ? cmd.Success("Mining.") : cmd.Error("Bot unavailable.");
            if (args.Count == 4 && args[0] == "equip" && int.TryParse(args[1], out int slot) &&
                int.TryParse(args[2], out int type) && int.TryParse(args[3], out int stack))
                return await bot.EquipAsync(new(slot, type, stack), token) ? cmd.Success("Equipped.") : cmd.Error("Bot unavailable.");
            if (args.Count == 2 && args[0] == "god" && args[1] is "on" or "off")
                return await bot.SetGodModeAsync(args[1] == "on", token) ? cmd.Success("Bot god mode changed.") : cmd.Error("Bot unavailable.");
            if (args.Count == 1 && args[0] == "inventory")
            {
                var items = await bot.InventoryAsync(token);
                return cmd.Reply("Bot inventory: " + string.Join(", ", items.Select(item => $"{item.Slot}:{item.Type}x{item.Stack}")));
            }
            if (args.Count == 1 && args[0] == "stop")
                return await bot.StopAsync(token) ? cmd.Success("Bot stopped.") : cmd.Error("Bot unavailable.");
            if (args.Count == 1 && args[0] == "info")
                return await bot.CaptureAsync(token) is { } snapshot
                    ? cmd.Reply(FormattableString.Invariant($"{snapshot.Name}: slot={snapshot.Slot}, position=({snapshot.Position.X:F1}, {snapshot.Position.Y:F1}), state={snapshot.Behavior}, dead={snapshot.Dead}, god={snapshot.GodMode}")) : cmd.Error("Bot unavailable.");
            if (args.Count == 1 && args[0] == "remove")
            { bot.Dispose(); bot = null; return cmd.Success("Bot retired."); }
            return cmd.Usage();
        }
        finally { botCommands.Release(); }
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

    private sealed class SampleSettings
    {
        public string WelcomeMessage { get; init; } = "Welcome to Vega!";
        public bool ChatAboveHeads { get; init; }
    }
    private sealed record SampleState(int JoinCount);
}
