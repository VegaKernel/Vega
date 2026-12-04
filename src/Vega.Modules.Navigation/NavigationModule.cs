using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Navigation;

/// <summary>Player navigation commands and per-session incoming teleport preferences.</summary>
public sealed class NavigationModule(
    ICommandRegistry registry,
    IPlayerDirectory players,
    IPlayerNavigation navigation,
    IPlayerSessionLifecycle sessions,
    IWorldEnvironmentService? environment = null,
    WarpStore? warps = null,
    IWorldNpcService? npcs = null,
    IPlayerMessenger? messenger = null) : IVegaModule
{
    private const string OthersPermission = "vega.navigation.others";
    private const string OverridePermission = "vega.navigation.override";
    private readonly HashSet<PlayerSessionId> blocked = [];
    private readonly List<IDisposable> registrations = [];

    public VegaModuleDescriptor Descriptor { get; } = new("Vega.Modules.Navigation", "1.0.0", ["Vega.Contracts"]);

    public void Start()
    {
        if (registrations.Count != 0) return;
        try
        {
            Register("spawn", "spawn", ["vega.navigation.spawn", "vega.tp.spawn"], "Sends you to the world's spawn point.", SpawnAsync);
            Register("home", "home", ["vega.navigation.home", "vega.tp.home"], "Sends you to your spawn point.", HomeAsync);
            Register("tp", "tp <player> | tp <source|*> <destination>", ["vega.navigation.tp", "vega.tp.self"], "Teleports a player to another player.", TeleportAsync);
            Register("tphere", "tphere <player|*>", [OthersPermission, "vega.tp.others"], "Teleports a player to yourself.", TeleportHereAsync);
            Register("tppos", "tppos <tile-x> <tile-y>", ["vega.navigation.tppos", "vega.tp.pos"], "Teleports you to tile coordinates.", TeleportPositionAsync);
            Register("pos", "pos [player]", ["vega.navigation.pos", "vega.tp.getpos"], "Returns the user's or specified user's current position.", PositionAsync);
            Register("tpallow", "tpallow", ["vega.navigation.allow", "vega.tp.block"], "Toggles whether other people can teleport you.", ToggleAsync);
            if (npcs is not null) Register("tpnpc", "tpnpc <npc-name|slot:number>", ["vega.navigation.tpnpc", "vega.tp.npc"], "Teleports you to an npc.", TeleportNpcAsync);
            if (environment is not null && warps is not null)
                registrations.Add(registry.Register(new Handler(new("warp", [], ["vega.navigation.warp", "vega.warp"],
                    Syntax: "warp <name> | list [page] | add <name> | del <name> | hide <name> <true|false> | send <player> <name>") { HelpText = "Teleports you to a warp point or manages warps." }, WarpAsync)));
            sessions.Closed += OnClosed;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        sessions.Closed -= OnClosed;
        foreach (IDisposable registration in registrations) registration.Dispose();
        registrations.Clear();
        lock (blocked) blocked.Clear();
    }

    private void Register(string name, string syntax, string[] permissions, string helpText,
        Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> execute) =>
        registrations.Add(registry.Register(new Handler(new(name, [], permissions, AllowServer: false, Syntax: syntax) { HelpText = helpText }, execute)));

    private static bool MayMoveOthers(ICommandPrincipal principal) => principal.HasPermission(OthersPermission) || principal.HasPermission("vega.tp.others");
    private static bool MayMoveAll(ICommandPrincipal principal) => MayMoveOthers(principal) &&
        (principal.HasPermission("vega.tp.allothers") || principal.HasPermission("vega.navigation.allothers"));
    private static bool MayOverrideBlock(ICommandPrincipal principal) => principal.HasPermission(OverridePermission) || principal.HasPermission("vega.tp.override");

    private async ValueTask<CommandExecutionResult> SpawnAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0) return Usage("spawn");
        if (Self(invocation) is not { } player) return Missing();
        return Result(await navigation.ToWorldSpawnAsync(player, cancellationToken).ConfigureAwait(false), "navigation.spawn", GetText("Teleported to the world spawn."));
    }

    private async ValueTask<CommandExecutionResult> HomeAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0) return Usage("home");
        if (Self(invocation) is not { } player) return Missing();
        return Result(await navigation.ToHomeAsync(player, cancellationToken).ConfigureAwait(false), "navigation.home", GetText("Teleported to your spawn point."));
    }

    private async ValueTask<CommandExecutionResult> TeleportNpcAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count == 0) return Usage("tpnpc <npc-name|slot:number>");
        if (Self(invocation) is not { } player) return Missing();
        string search = string.Join(' ', invocation.Arguments);
        var active = await npcs!.SnapshotAsync(invocation.WorldId, token).ConfigureAwait(false);
        var matches = search.StartsWith("slot:", StringComparison.OrdinalIgnoreCase) && int.TryParse(search[5..], out int slot)
            ? active.Where(n => n.Handle.Slot == slot).ToArray()
            : active.Where(n => string.Equals(n.Name, search, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) matches = active.Where(n => n.Name.StartsWith(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) return Failure("navigation.npc_not_unique", "NPC not found or ambiguous; use a unique name or slot:number.");
        return Result(await navigation.ToPositionAsync(player, matches[0].Position, token).ConfigureAwait(false),
            "navigation.tpnpc", GetText("Teleported to {0}."), matches[0].Name);
    }

    private async ValueTask<CommandExecutionResult> TeleportAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count is < 1 or > 2) return Usage("tp <player> | tp <source> <destination>");
        if (Self(invocation) is not { } actor) return Missing();
        if (invocation.Arguments.Count == 2 && !MayMoveOthers(invocation.Principal)) return Forbidden();
        if (!TryResolve(invocation.Arguments[^1], invocation.WorldId, out var target, out var targetError)) return targetError;
        if (invocation.Arguments.Count == 2 && invocation.Arguments[0] == "*")
            return await MoveAllAsync(invocation, actor, target!, cancellationToken).ConfigureAwait(false);
        PlayerSnapshot source = actor;
        if (invocation.Arguments.Count == 2)
        {
            if (!TryResolve(invocation.Arguments[0], invocation.WorldId, out var resolved, out var error)) return error;
            source = resolved!;
        }
        return await MoveAsync(invocation, actor, source, target!, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CommandExecutionResult> TeleportHereAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count == 0) return Usage("tphere <player>");
        if (Self(invocation) is not { } actor) return Missing();
        if (invocation.Arguments is ["*"]) return await MoveAllAsync(invocation, actor, actor, cancellationToken).ConfigureAwait(false);
        if (!TryResolve(string.Join(' ', invocation.Arguments), invocation.WorldId, out var source, out var error)) return error;
        return await MoveAsync(invocation, actor, source!, actor, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CommandExecutionResult> MoveAllAsync(CommandInvocation invocation, PlayerSnapshot actor,
        PlayerSnapshot target, CancellationToken token)
    {
        if (!MayMoveAll(invocation.Principal)) return Forbidden();
        var sources = players.SnapshotOnlinePlayers().Where(p => p.WorldId == invocation.WorldId && p.SessionId.HasValue && p.Id != actor.Id).ToArray();
        int moved = 0;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            if (Self(invocation) is null || !MayMoveAll(invocation.Principal)) return Forbidden();
            var result = await MoveAsync(invocation, actor, source, target, token).ConfigureAwait(false);
            if (result.Status == CommandExecutionStatus.Success) moved++;
        }
        return CommandExecutionResult.WithMessages(MessageDescriptor.Success("navigation.teleported_all", moved, sources.Length, target.Name)
            .WithDefaultText("Teleported {0}/{1} players to {2}."));
    }

    private async ValueTask<CommandExecutionResult> MoveAsync(CommandInvocation invocation, PlayerSnapshot actor,
        PlayerSnapshot source, PlayerSnapshot target, CancellationToken cancellationToken)
    {
        if (!MayOverrideBlock(invocation.Principal) &&
            ((source.Id != actor.Id && IsBlocked(source)) || (target.Id != actor.Id && IsBlocked(target))))
            return Failure("navigation.teleport_disabled", "The player has disabled incoming teleports.");
        var moved = await navigation.ToPlayerAsync(source, target, cancellationToken).ConfigureAwait(false);
        if (!moved.IsSuccess) return Result(moved, "navigation.teleported", GetText("Teleported {0} to {1}."), source.Name, target.Name);
        bool here = invocation.Name.Equals("tphere", StringComparison.OrdinalIgnoreCase);
        bool silent = invocation.Principal.HasPermission("vega.tp.silent");
        if (messenger is not null)
        {
            if (here || source.Id != actor.Id)
                await messenger.SendChatMessageAsync(source, here || silent ? ForPlayer(source.Id, $"You were teleported to {target.Name}.") :
                    ForPlayer(source.Id, $"{actor.Name} teleported you to {target.Name}."), ChatColor.ForSeverity(MessageSeverity.Info), cancellationToken).ConfigureAwait(false);
            if (!here && (source.Id == actor.Id && !silent || source.Id != actor.Id && target.Id != actor.Id))
                await messenger.SendChatMessageAsync(target, source.Id == actor.Id ? ForPlayer(target.Id, $"{actor.Name} teleported to you.") :
                    silent ? ForPlayer(target.Id, $"{source.Name} was teleported to you.") : ForPlayer(target.Id, $"{actor.Name} teleported {source.Name} to you."), ChatColor.ForSeverity(MessageSeverity.Info), cancellationToken).ConfigureAwait(false);
        }
        if (here) return CommandExecutionResult.WithMessages(MessageDescriptor.Success("navigation.teleported_here", source.Name)
            .WithDefaultText("Teleported {0} to yourself."));
        if (source.Id == actor.Id) return CommandExecutionResult.WithMessages(MessageDescriptor.Success("navigation.teleported_to", target.Name)
            .WithDefaultText("Teleported to {0}."));
        return Result(moved, "navigation.teleported", GetText("Teleported {0} to {1}."), source.Name, target.Name);
    }

    private async ValueTask<CommandExecutionResult> TeleportPositionAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 2 ||
            !int.TryParse(invocation.Arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
            !int.TryParse(invocation.Arguments[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y))
            return Usage("tppos <tile-x> <tile-y>");
        if (Self(invocation) is not { } player) return Missing();
        return Result(await navigation.ToPositionAsync(player, new(x * 16f, y * 16f), cancellationToken).ConfigureAwait(false),
            "navigation.teleported_position", GetText("Teleported to tile ({0}, {1})."), x, y);
    }

    private ValueTask<CommandExecutionResult> PositionAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        PlayerSnapshot? player = Self(invocation);
        if (player is null) return ValueTask.FromResult(Missing());
        if (invocation.Arguments.Count != 0 && !TryResolve(string.Join(' ', invocation.Arguments), invocation.WorldId, out player, out var error))
            return ValueTask.FromResult(error);
        return ValueTask.FromResult(player is null ? Missing() : CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("navigation.position", player.Name, (int)(player.Position.X / 16f), (int)(player.Position.Y / 16f))
                .WithDefaultText("{0} is at tile ({1}, {2}).")));
    }

    private ValueTask<CommandExecutionResult> ToggleAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0) return ValueTask.FromResult(Usage("tpallow"));
        if (Self(invocation)?.SessionId is not { } session) return ValueTask.FromResult(Missing());
        bool allowed;
        lock (blocked)
        {
            allowed = blocked.Remove(session);
            if (!allowed) blocked.Add(session);
        }
        return ValueTask.FromResult(CommandExecutionResult.WithMessages(MessageDescriptor.Success(
            allowed ? "navigation.teleports_allowed" : "navigation.teleports_blocked")
            .WithDefaultText(allowed ? "Incoming teleports enabled." : "Incoming teleports disabled.")));
    }

    private async ValueTask<CommandExecutionResult> WarpAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count == 0) return Usage("warp <name> | list | add | del | hide | send");
        var args = invocation.Arguments;
        string action = args[0].ToLowerInvariant();
        bool manage = invocation.Principal.HasPermission("vega.navigation.warp.manage") || invocation.Principal.HasPermission("vega.admin.warp");
        if (action is "add" or "del" or "hide" && !manage) return new(CommandExecutionStatus.Forbidden, "command.permission_denied",
            [MessageDescriptor.Error("command.permission_denied").WithDefaultText("You do not have permission to manage warps.")]);
        if (action == "send" && !MayMoveOthers(invocation.Principal)) return Forbidden();
        var actor = Self(invocation);
        if (!invocation.Principal.IsServer && actor is null) return Missing();
        if (action == "add" && actor is null) return Missing();
        try
        {
            var snapshot = await environment!.CaptureAsync(invocation.WorldId, token).ConfigureAwait(false);
            if (snapshot?.FileIdentity is not { } world || world == Guid.Empty)
                return Failure("navigation.world_unavailable", "The world has no persistent identity yet.");
            switch (action)
            {
                case "list":
                    return await ListWarpsAsync(args, world, token).ConfigureAwait(false);
                case "add":
                    if (args.Count != 2 || !WarpStore.ValidName(args[1])) return Usage("warp add <name>");
                    if (actor!.IsDead) return Failure("navigation.dead", "Dead players cannot create warps.");
                    return WarpMutation(await warps!.AddAsync(world, new(args[1], actor.Position), token).ConfigureAwait(false), args[1]);
                case "del":
                    if (args.Count != 2) return Usage("warp del <name>");
                    return WarpMutation(await warps!.RemoveAsync(world, args[1], token).ConfigureAwait(false), args[1]);
                case "hide":
                    if (args.Count != 3 || !bool.TryParse(args[2], out bool hidden)) return Usage("warp hide <name> <true|false>");
                    return WarpMutation(await warps!.SetHiddenAsync(world, args[1], hidden, token).ConfigureAwait(false), args[1]);
                default:
                    return await TeleportWarpAsync(invocation, action, world, actor, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            return Failure("navigation.warp_storage", "Warp storage is unavailable; no changes were applied.");
        }
    }

    private async ValueTask<CommandExecutionResult> ListWarpsAsync(IReadOnlyList<string> args, Guid world, CancellationToken token)
    {
        int page = 1;
        if (args.Count > 2 || (args.Count == 2 && (!int.TryParse(args[1], out page) || page < 1))) return Usage("warp list [page]");
        var visible = (await warps!.ReadAsync(world, token).ConfigureAwait(false)).Where(p => !p.Hidden)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        int pages = Math.Max(1, (visible.Length + 19) / 20);
        if (page > pages) return Failure("navigation.warp_page", "There are only {0} pages.", pages);
        return CommandExecutionResult.WithMessages(MessageDescriptor.Info("navigation.warp_list", page, pages,
            string.Join(", ", visible.Skip((page - 1) * 20).Take(20).Select(p => p.Name))).WithDefaultText("Warps ({0}/{1}): {2}"));
    }

    private async ValueTask<CommandExecutionResult> TeleportWarpAsync(CommandInvocation invocation, string action, Guid world, PlayerSnapshot? actor, CancellationToken token)
    {
        var args = invocation.Arguments;
        PlayerSnapshot? source = actor;
        string name = string.Join(' ', args);
        if (action == "send")
        {
            if (args.Count != 3) return Usage("warp send <player> <name>");
            if (!TryResolve(args[1], invocation.WorldId, out source, out var error)) return error;
            if (!MayOverrideBlock(invocation.Principal) && IsBlocked(source!))
                return Failure("navigation.teleport_disabled", "The player has disabled incoming teleports.");
            name = args[2];
        }
        if (source is null) return Missing();
        var point = (await warps!.ReadAsync(world, token).ConfigureAwait(false)).FirstOrDefault(p =>
            string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (point is null) return Failure("navigation.warp_not_found", "Warp '{0}' was not found.", name);
        if (action == "send" && !MayOverrideBlock(invocation.Principal) && IsBlocked(source))
            return Failure("navigation.teleport_disabled", "The player has disabled incoming teleports.");
        var moved = await navigation.ToPositionAsync(source, point.Position, token).ConfigureAwait(false);
        var result = Result(moved, "navigation.warped", GetText("Teleported {0} to warp '{1}'."), source.Name, point.Name);
        if (moved.IsSuccess && action == "send" && source.SessionId != actor?.SessionId && messenger is not null)
            await NotifyWarpTargetAsync(invocation, source, point.Name, token).ConfigureAwait(false);
        return result;
    }

    private async ValueTask NotifyWarpTargetAsync(CommandInvocation invocation, PlayerSnapshot source, string warpName, CancellationToken token)
    {
        // A successful teleport remains successful if the target leaves before notification.
        // Use the exact snapshot overload, never a bare reusable player slot.
        if (!token.IsCancellationRequested && players.TryGet(source.Id, out var current) &&
            current is { SessionId: { } currentSession } && currentSession == source.SessionId &&
            current.WorldId == invocation.WorldId)
        {
            try
            {
                await messenger!.SendChatMessageAsync(source, ForPlayer(source.Id, $"{invocation.Principal.Name} sent you to warp '{warpName}'."), ChatColor.ForSeverity(MessageSeverity.Info), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static CommandExecutionResult WarpMutation(bool applied, string name) => applied
        ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("navigation.warp_updated", name).WithDefaultText("Warp '{0}' updated."))
        : Failure("navigation.warp_conflict", "Warp '{0}' could not be changed (missing, duplicate or storage limit).", name);

    private PlayerSnapshot? Self(CommandInvocation invocation) => invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } principal &&
        players.TryGet(principal.PlayerId, out var player) && player?.SessionId == session && player.WorldId == invocation.WorldId
        ? player : null;

    private bool IsBlocked(PlayerSnapshot player)
    {
        lock (blocked) return player.SessionId is { } session && blocked.Contains(session);
    }

    private void OnClosed(PlayerSessionClosed session)
    {
        lock (blocked) blocked.Remove(session.SessionId);
    }

    private bool TryResolve(string search, WorldId world, out PlayerSnapshot? player, out CommandExecutionResult error)
    {
        player = null;
        error = Missing();
        if (string.IsNullOrWhiteSpace(search) || search == "*") return false;
        var matches = PlayerTargetLookup.FindByNameOrSlot(players, world, search).Where(p => p.SessionId.HasValue).ToArray();
        var exact = matches.Where(p => p.Name.Equals(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length > 0) matches = exact;
        if (matches.Length == 1) { player = matches[0]; return true; }
        if (matches.Length > 1) error = Failure("navigation.ambiguous", "Multiple players match: {0}.", string.Join(", ", matches.Select(p => p.Name)));
        return false;
    }

    private static CommandExecutionResult Result(PlayerOperationResult result, string key, string text, params object?[] args) => result.IsSuccess
        ? CommandExecutionResult.WithMessages(MessageDescriptor.Success(key, args).WithDefaultText(text))
        : Failure(result.ErrorCode ?? "navigation.failed", GetText("Teleport failed: player or destination unavailable."));

    private static CommandExecutionResult Missing() => Failure("navigation.player_not_found", "Player not found in this world.");
    private static CommandExecutionResult Failure(string code, string text, params object?[] args) =>
        CommandExecutionResult.Failed(code, MessageDescriptor.Error(code, args).WithDefaultText(text));
    private static CommandExecutionResult Forbidden() => new(CommandExecutionStatus.Forbidden, "command.permission_denied",
        [MessageDescriptor.Error("command.permission_denied").WithDefaultText("You do not have permission to teleport other players.")]);
    private static CommandExecutionResult Usage(string syntax) => new(CommandExecutionStatus.InvalidUsage, "navigation.usage",
        [MessageDescriptor.Error("navigation.usage", syntax).WithDefaultText("Usage: {0}.")]);

    private sealed class Handler(CommandDescriptor descriptor, Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> execute) : ICommandHandler
    {
        public CommandDescriptor Descriptor => descriptor;
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) => execute(invocation, cancellationToken);
    }
}
