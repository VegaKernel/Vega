using System.Net;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;

namespace Vega.Modules.Administration;

public sealed class RelatedAccountsCommand(IAccountService accounts, IPlayerDirectory players, string name) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(name, [], ["multiboxing"], Syntax: name switch
    {
        "mb" => "mb <player> [page]",
        "mb-ip" => "mb-ip <ip> [page]",
        "mb-uuid" => "mb-uuid <uuid> [page]",
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    });

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        int page = 1;
        if (args.Count is < 1 or > 2 || string.IsNullOrWhiteSpace(args[0]) || args[0].Length > 255 ||
            args.Count == 2 && (!int.TryParse(args[1], out page) || page < 1)) return Usage();

        IPAddress? address = null;
        string? uuid = null;
        if (Descriptor.Name == "mb-ip")
        {
            if (!IPAddress.TryParse(args[0], out address)) return Usage();
        }
        else if (Descriptor.Name == "mb-uuid")
        {
            if (!ClientUuidToken.IsValid(args[0]) || args[0].Any(char.IsControl)) return Usage();
            uuid = args[0];
        }
        else
        {
            var matches = PlayerTargetLookup.FindByNameOrSlot(players, invocation.WorldId, args[0]);
            if (matches.Count > 1)
                return CommandExecutionResult.Failed("mb.ambiguous",
                    MessageDescriptor.Error("mb.ambiguous", string.Join(", ", matches.Select(p => p.Name)))
                        .WithDefaultText("Multiple players matched: {0}."));
            if (matches.Count == 1)
            {
                var target = matches[0];
                if (target.SessionId is not { } session || !players.TryGet(target.Id, out var player) ||
                    player?.SessionId != session || player.WorldId != invocation.WorldId) return Missing();
                IPAddress.TryParse(UserInfoCommand.IpAddress(player.Connection?.EffectiveEndpoint ?? player.RemoteEndpoint), out address);
                uuid = player.Connection?.ClientUuid;
            }
            else
            {
                if (args[0].StartsWith("tsi:", StringComparison.OrdinalIgnoreCase)) return Missing();
                string accountName = args[0].StartsWith("tsn:", StringComparison.OrdinalIgnoreCase) ? args[0][4..] : args[0];
                if (string.IsNullOrWhiteSpace(accountName)) return Usage();
                var account = await accounts.FindByNameAsync(accountName, token).ConfigureAwait(false);
                if (account is null) return Missing();
                IPAddress.TryParse(account.LastKnownIp, out address);
                uuid = account.LastKnownUuid;
            }
        }
        const int size = 8;
        var (names, total) = await accounts.FindRelatedAccountsAsync(address, uuid, page, size, token).ConfigureAwait(false);
        if (total == 0) return CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("mb.empty").WithDefaultText("No matching accounts."));
        int pages = (total - 1) / size + 1;
        if (page > pages) return Usage();
        return CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("command.account.page", page, pages).WithDefaultText("Accounts ({0}/{1}):"),
            MessageDescriptor.Info("mb.names", string.Join(", ", names)).WithDefaultText("{0}"));
    }

    private static CommandExecutionResult Usage() => new(CommandExecutionStatus.InvalidUsage, "mb.usage");
    private static CommandExecutionResult Missing() => CommandExecutionResult.Failed("mb.invalid",
        MessageDescriptor.Error("mb.invalid").WithDefaultText("Invalid player."));
}
