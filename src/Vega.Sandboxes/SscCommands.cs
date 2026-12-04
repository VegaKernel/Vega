using System.Globalization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

/// <summary>Explicit checkpoint of all initialized authenticated characters in the current world.</summary>
public sealed class SaveSscCommand(SandboxSscSessionCoordinator coordinator) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("savessc", [], ["vega.ssc.save", "vega.admin.savessi"], Syntax: "savessc") { HelpText = "Saves authenticated server character data." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0) return new(CommandExecutionStatus.InvalidUsage, "ssc.save_usage");
        var authorized = coordinator.CommandAuthorization.Bind(invocation, Descriptor);
        if (authorized is null) return new(CommandExecutionStatus.Forbidden, "ssc.command_identity_changed");

        int saved = 0, failed = 0;
        foreach (var (player, binding) in coordinator.SnapshotSaveTargets())
        {
            if (authorized() && (await coordinator.SaveCurrentAsync(player, authorized, cancellationToken, binding).ConfigureAwait(false)).Succeeded)
                saved++;
            else failed++;
        }
        return failed == 0
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("ssc.saved_all", saved).WithDefaultText("Saved {0} authenticated characters."))
            : CommandExecutionResult.Failed("ssc.partial_save", MessageDescriptor.Error("ssc.partial_save", saved, failed)
                .WithDefaultText("Saved {0} authenticated characters; {1} could not be saved."));
    }
}

/// <summary>Explicitly saves current authenticated state of one player. Unlike TShock's failed-SSC-login branch,
/// this requires a successful login and an initialized, current persistence revision.</summary>
public sealed class OverrideSscCommand(SandboxSscSessionCoordinator coordinator, IPlayerDirectory players) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("overridessc", ["ossc"], ["vega.ssc.override", "vega.admin.savessi"], Syntax: "overridessc <authenticated-player>") { HelpText = "Saves the current character state of an authenticated player." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count == 0) return new(CommandExecutionStatus.InvalidUsage, "ssc.override_usage");
        var authorized = coordinator.CommandAuthorization.Bind(invocation, Descriptor);
        if (authorized is null) return new(CommandExecutionStatus.Forbidden, "ssc.command_identity_changed");
        var target = SscTargets.Find(players, invocation, string.Join(' ', invocation.Arguments));
        if (target is null) return CommandExecutionResult.Failed("ssc.player_not_unique");
        var result = await coordinator.SaveCurrentAsync(target, authorized, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("ssc.override_current", target.Name).WithDefaultText("Saved current authenticated character state of {0}."))
            : CommandExecutionResult.Failed(result.ErrorCode ?? "ssc.save_failed");
    }
}

/// <summary>Imports the authenticated player's native first-entry client snapshot.</summary>
public sealed class UploadSscCommand(SandboxSscSessionCoordinator coordinator, IPlayerDirectory players) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("uploadssc", [], ["vega.ssc.upload"], Syntax: "uploadssc [player]") { HelpText = "Imports and restores the character data received on initial connection." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var args = invocation.Arguments;
        bool others = args.Count == 1;
        if (args.Count > 1 || (!others && invocation.Principal.IsServer))
            return new(CommandExecutionStatus.InvalidUsage, "ssc.upload_usage",
                [MessageDescriptor.Warning("ssc.upload_usage").WithDefaultText("Usage: /uploadssc [player]")]);
        var authorized = coordinator.CommandAuthorization.Bind(invocation, Descriptor,
            others ? ["vega.ssc.upload.others"] : null);
        if (authorized is null) return new(CommandExecutionStatus.Forbidden, "ssc.upload_permission");
        var target = others ? SscTargets.Find(players, invocation, args[0]) : SscTargets.Self(players, invocation);
        if (target is null) return CommandExecutionResult.Failed("ssc.player_not_unique");
        var result = await coordinator.UploadJoinAsync(target, authorized, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Success("ssc.upload_applied", target.Name).WithDefaultText("Imported and applied initial join character data for {0}."));
        return result.ErrorCode == "ssc.import_saved_apply_failed"
            ? CommandExecutionResult.Failed(result.ErrorCode, MessageDescriptor.Warning(result.ErrorCode).WithDefaultText("The import was persisted, but live application did not complete."))
            : CommandExecutionResult.Failed(result.ErrorCode ?? "ssc.import_failed");
    }
}

/// <summary>Restore the latest saved server character, without importing the client's join inventory.</summary>
public sealed class LoadSscCommand(SandboxSscSessionCoordinator coordinator, IPlayerDirectory players) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("loadssc", ["restoressc"], ["vega.ssc.override", "vega.admin.savessi"], Syntax: "loadssc [player]");

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count == 0 && invocation.Principal.IsServer)
            return new(CommandExecutionStatus.InvalidUsage, "command.syntax", [MessageDescriptor.Error("command.syntax", Descriptor.Syntax).WithDefaultText("Usage: {0}.")]);
        var authorized = coordinator.CommandAuthorization.Bind(invocation, Descriptor);
        if (authorized is null) return new(CommandExecutionStatus.Forbidden, "ssc.command_identity_changed");
        var target = invocation.Arguments.Count == 0 ? SscTargets.Self(players, invocation) : SscTargets.Find(players, invocation, string.Join(' ', invocation.Arguments));
        if (target is null) return CommandExecutionResult.Failed("ssc.player_not_unique");
        var result = await coordinator.LoadSavedAsync(target, authorized, cancellationToken).ConfigureAwait(false);
        return result.Succeeded
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("ssc.restored_saved", target.Name).WithDefaultText("Restored saved character state of {0}."))
            : CommandExecutionResult.Failed(result.ErrorCode ?? "ssc.import_failed");
    }
}

internal static class SscTargets
{
    public static PlayerSnapshot? Self(IPlayerDirectory players, CommandInvocation invocation) =>
        invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } principal &&
        players.TryGet(principal.PlayerId, out var player) && player?.SessionId == session && player.WorldId == invocation.WorldId ? player : null;

    public static PlayerSnapshot? Find(IPlayerDirectory players, CommandInvocation invocation, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var online = players.SnapshotOnlinePlayers().Where(player => player.WorldId == invocation.WorldId && player.SessionId.HasValue).ToArray();
        var matches = online.Where(player => player.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && int.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
            matches = online.Where(player => player.Id.Slot == slot).ToArray();
        if (matches.Length == 0) matches = online.Where(player => player.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}

internal sealed class SscCommandAuthorization(WorldId worldId, IPlayerDirectory players, IPlayerAccountSessionService accounts)
{
    internal Func<bool>? Bind(CommandInvocation invocation, CommandDescriptor command, IReadOnlyList<string>? additional = null)
    {
        bool Authorized() => command.IsAvailableTo(invocation.Principal) &&
            (additional is null || additional.Any(invocation.Principal.HasPermission));
        if (invocation.WorldId != worldId || !Authorized()) return null;
        if (invocation.Principal.IsServer) return Authorized;
        if (invocation.Principal is not IPlayerCommandPrincipal { SessionId: { } sessionId } principal ||
            !players.TryGet(principal.PlayerId, out var actor) || actor?.SessionId != sessionId || actor.WorldId != worldId ||
            !accounts.TryGetBinding(actor, out var binding)) return null;
        return () => Authorized() &&
            players.TryGet(principal.PlayerId, out var current) && current?.SessionId == sessionId && current.WorldId == worldId &&
            accounts.TryGetBinding(current, out var currentBinding) && currentBinding == binding;
    }
}
