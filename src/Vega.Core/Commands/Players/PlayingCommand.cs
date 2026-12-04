using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.Core.Commands.Players;

public sealed class PlayingCommand(IPlayerDirectory players) : ICommandHandler
{
    private const string SeePlayerIdsPermission = "vega.admin.seeplayerids";

    public CommandDescriptor Descriptor { get; } = new(
        "playing",
        ["online", "who"],
        ["vega.commands.playing"],
        Syntax: "playing [-i] [page]") { HelpText = "Shows the currently connected players." };

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (!TryParseArguments(invocation.Arguments, out bool displayIds, out int pageNumber))
        {
            return ValueTask.FromResult(InvalidUsage());
        }

        if (displayIds && !invocation.Principal.HasPermission(SeePlayerIdsPermission))
        {
            return ValueTask.FromResult(new CommandExecutionResult(
                CommandExecutionStatus.Forbidden,
                "command.playing.ids-forbidden",
                [MessageDescriptor.Error("command.playing.ids-forbidden")
                    .WithDefaultText("You do not have permission to see player IDs.")]));
        }

        IReadOnlyList<PlayerSnapshot> onlinePlayers = players.SnapshotOnlinePlayers().Where(player => player.WorldId == invocation.WorldId).ToArray();
        if (onlinePlayers.Count == 0)
        {
            return ValueTask.FromResult(CommandExecutionResult.WithMessages(
                MessageDescriptor.Info("command.playing.none")
                    .WithDefaultText("There are currently no players online.")));
        }

        IReadOnlyList<string> lines = CommandPagination.BuildLines(onlinePlayers.Select(player =>
            displayIds ? GetText($"{player.Name} (Index: {player.Id.Slot})") : player.Name));
        int pageCount = (lines.Count - 1) / CommandPagination.LinesPerPage + 1;
        pageNumber = Math.Min(pageNumber, pageCount);

        var messages = new List<MessageDescriptor>
        {
            MessageDescriptor.Info("command.playing.header", onlinePlayers.Count)
                .WithDefaultText("Online players ({0}):")
        };

        messages.AddRange(lines
            .Skip((pageNumber - 1) * CommandPagination.LinesPerPage)
            .Take(CommandPagination.LinesPerPage)
            .Select(static line => MessageDescriptor.Info("command.playing.players", line)
                .WithDefaultText("{0}")));

        if (pageNumber < pageCount)
        {
            messages.Add(MessageDescriptor.Info(
                    "command.playing.more",
                    displayIds ? "-i " : string.Empty,
                    pageNumber + 1)
                .WithDefaultText("Type /who {0}{1} for more."));
        }

        return ValueTask.FromResult(CommandExecutionResult.WithMessages(messages.ToArray()));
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
