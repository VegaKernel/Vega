using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Cluster;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.Core.Commands.Players;

public sealed class PlayingCommand(IPlayerDirectory players,
    Func<CancellationToken, ValueTask<ServerRoster[]>>? readRosters = null) : ICommandHandler
{
    private const string SeePlayerIdsPermission = "vega.admin.seeplayerids";

    public CommandDescriptor Descriptor { get; } = new(
        "playing",
        ["online", "who"],
        ["vega.commands.playing"],
        Syntax: "playing [-i] [page]") { HelpText = "Shows the currently connected players." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (!TryParseArguments(invocation.Arguments, out bool displayIds, out int pageNumber))
            return InvalidUsage();

        if (displayIds && !invocation.Principal.HasPermission(SeePlayerIdsPermission))
            return new CommandExecutionResult(
                CommandExecutionStatus.Forbidden,
                "command.playing.ids-forbidden",
                [MessageDescriptor.Error("command.playing.ids-forbidden")
                    .WithDefaultText("You do not have permission to see player IDs.")]);

        ServerRoster[] servers = readRosters is null ? [] : await readRosters(cancellationToken).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var local = new List<string>();
        foreach (var player in players.SnapshotOnlinePlayers())
        {
            if (player.WorldId != invocation.WorldId || !names.Add(player.Name)) continue;
            // Only indices in the caller's world can be used as local command targets.
            local.Add(displayIds ? GetText($"{player.Name} (Index: {player.Id.Slot})") : player.Name);
        }
        if (servers.Length > 0)
            foreach (string name in servers[0].Names)
                if (names.Add(name)) local.Add(name);

        var lines = new List<string>();
        int total = local.Count;
        AddServer(lines, servers.Length == 0 ? string.Empty : servers[0].DisplayName, local);
        for (int i = 1; i < servers.Length; i++)
        {
            var peer = servers[i];
            total += peer.Names.Count + peer.Unlisted;
            AddServer(lines, peer.DisplayName, peer.Names, peer.Unlisted);
        }
        if (lines.Count == 0)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.playing.none")
                .WithDefaultText("There are currently no players online."));

        int pageCount = (lines.Count - 1) / CommandPagination.LinesPerPage + 1;
        pageNumber = Math.Min(pageNumber, pageCount);
        var messages = new List<MessageDescriptor>
        {
            MessageDescriptor.Info("command.playing.header", total).WithDefaultText("Online players ({0}):")
        };
        messages.AddRange(lines
            .Skip((pageNumber - 1) * CommandPagination.LinesPerPage)
            .Take(CommandPagination.LinesPerPage)
            .Select(static line => MessageDescriptor.Info("command.playing.players", line)
                .WithDefaultText("{0}")));
        if (pageNumber < pageCount)
            messages.Add(MessageDescriptor.Info("command.playing.more", displayIds ? "-i " : string.Empty, pageNumber + 1)
                .WithDefaultText("Type /who {0}{1} for more."));
        return CommandExecutionResult.WithMessages(messages.ToArray());
    }

    private static void AddServer(List<string> lines, string server, IReadOnlyList<string> names, int unlisted = 0)
    {
        string label = server.Length == 0 ? string.Empty : $"{server} ({names.Count + unlisted}): ";
        if (names.Count == 0 && label.Length > 0)
            lines.Add(label + (unlisted > 0 ? "…" : "—"));
        foreach (string row in CommandPagination.BuildLines(names, label.Length))
            lines.Add(label + row);
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> arguments,
        out bool displayIds,
        out int pageNumber)
    {
        displayIds = false;
        pageNumber = 1;
        bool pageSpecified = false;

        if (arguments.Count > 2)
        {
            return false;
        }

        foreach (string argument in arguments)
        {
            if (argument.Equals("-i", StringComparison.OrdinalIgnoreCase))
            {
                if (displayIds)
                {
                    return false;
                }

                displayIds = true;
            }
            else if (pageSpecified || !int.TryParse(argument, out pageNumber) || pageNumber < 1)
            {
                return false;
            }
            else
            {
                pageSpecified = true;
            }
        }

        return true;
    }

    private static CommandExecutionResult InvalidUsage() =>
        new(
            CommandExecutionStatus.InvalidUsage,
            "command.playing.usage",
            [MessageDescriptor.Error("command.playing.usage")
                .WithDefaultText("Usage: playing [-i] [page]. Aliases: online, who.")]);
}
