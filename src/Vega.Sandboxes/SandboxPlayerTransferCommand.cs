using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

public sealed class SandboxPlayerTransferCommand(
    ISandboxDirectory sandboxes,
    ISandboxRoutingService routing,
    ISandboxPlayerTransferBoundary boundary,
    IPlayerDirectory players,
    IPlayerAuthorizationService authorization,
    IPlayerAccountSessionService accounts) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(
        "worldtransfer",
        ["sendworld"],
        ["vega.sandboxes.transfer"],
        Syntax: "worldtransfer <player> <target-world>");

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 2 ||
            !players.TryFindExact(invocation.Arguments[0], out PlayerSnapshot? player) || player is null)
        {
            return ValueTask.FromResult(Failure("sandbox.transfer.player_not_found", "Player was not found; use an exact online name."));
        }

        return TransferAsync(player, new WorldId(invocation.Arguments[1]), cancellationToken);
    }

    public async ValueTask<CommandExecutionResult> TransferAsync(PlayerSnapshot player, WorldId targetId, CancellationToken cancellationToken)
    {
        if (player.SessionId is null || !players.TryGet(player.Id, out var current) ||
            current?.SessionId != player.SessionId || current.WorldId != player.WorldId)
            return Failure("sandbox.transfer.player_not_found", "Player session ended.");
        if (targetId == player.WorldId)
            return Failure("sandbox.transfer.same_world", "The player is already in the target world.");
        if (!await boundary.CanTransferAsync(player, cancellationToken).ConfigureAwait(false))
            return Failure("sandbox.transfer.dimensions_required", "Transfer requires a connected player using a trusted forwarder or an eligible local handoff connection.");
        SandboxTransferResult prepared = await Task.Run(() => Prepare(player, targetId), cancellationToken).ConfigureAwait(false);
        if (!prepared.Accepted || prepared.Endpoint is null || prepared.Ticket is null)
        {
            return Failure(prepared.ErrorCode ?? "sandbox.transfer.rejected", prepared.Message ?? GetText("Transfer rejected."));
        }

        SandboxPlayerTransferResult applied = await boundary.TransferAsync(
            player,
            prepared.Endpoint,
            prepared.Ticket,
            cancellationToken).ConfigureAwait(false);
        return applied.Applied
            ? CommandExecutionResult.WithMessages(
                MessageDescriptor.Success("command.sandbox.transfer", player.Name, targetId.Value)
                    .WithDefaultText("Transferring {0} to {1}."))
            : Failure(applied.ErrorCode ?? "sandbox.transfer.failed", GetText("The client could not be transferred."));
    }

    private SandboxTransferResult Prepare(PlayerSnapshot player, WorldId targetId)
    {
        SandboxStatus? target = sandboxes.Snapshot().FirstOrDefault(status => status.Descriptor.WorldId == targetId);
        var permissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (target?.Descriptor.Access.Permission is string permission &&
            authorization.HasPermission(player.Id, permission))
        {
            permissions.Add(permission);
        }

        string accountId = accounts.TryGetBinding(player, out var binding)
            ? binding.AccountId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : $"guest:{player.Name}";
        return routing.PrepareTransfer(accountId, permissions, player.WorldId, targetId);
    }

    private static CommandExecutionResult Failure(string code, string text) => CommandExecutionResult.Failed(
        code,
        MessageDescriptor.Error(code, text).WithDefaultText("{0}"));
}
