using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands;

public sealed class HelpCommand(ICommandCatalog commands) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(
        "help",
        ["commands"],
        ["vega.commands.help"],
        Syntax: "help [command or page]");

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count > 1)
        {
            return ValueTask.FromResult(InvalidUsage());
        }

        CommandDescriptor[] visible = commands.SnapshotCommands()
            .Where(command => command.IsAvailableTo(invocation.Principal))
            .ToArray();

        int page = 1;
        if (invocation.Arguments.Count == 0 || int.TryParse(invocation.Arguments[0], out page))
        {
            return ValueTask.FromResult(page < 1 ? InvalidUsage() : ListPage(visible, page));
        }

        string requested = invocation.Arguments[0].TrimStart('/');
        CommandDescriptor? match = visible.FirstOrDefault(command =>
            command.Name.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
            command.Aliases.Any(alias => alias.Equals(requested, StringComparison.OrdinalIgnoreCase)));
        if (match is null)
        {
            return ValueTask.FromResult(CommandExecutionResult.Failed(
                "command.help.not_found",
                MessageDescriptor.Error("command.help.not_found", requested)
                    .WithDefaultText("Unknown or unavailable command: {0}.")));
        }

        string aliases = match.Aliases.Count == 0 ? GetText("none") : string.Join(", ", match.Aliases);
        string permissions = match.Permissions.Count == 0 ? GetText("none") : string.Join(GetText(" or "), match.Permissions);
        string syntax = string.IsNullOrWhiteSpace(match.Syntax) ? match.Name : match.Syntax;
        return ValueTask.FromResult(CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("command.help.command", match.Name, syntax, aliases, permissions)
                .WithDefaultText("/{0} | syntax: /{1} | aliases: {2} | permissions: {3}")));
    }

    private static CommandExecutionResult ListPage(CommandDescriptor[] visible, int page)
    {
        if (visible.Length == 0)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.help.empty").WithDefaultText("No available commands."));
        var lines = CommandPagination.BuildLines(visible.Select(command => "/" + command.Name));
        int pages = (lines.Count - 1) / CommandPagination.LinesPerPage + 1;
        page = Math.Min(page, pages);
        var messages = new List<MessageDescriptor>
        {
            MessageDescriptor.Info("command.help.header", page, pages).WithDefaultText("Commands ({0}/{1}):")
        };
        foreach (var content in lines.Skip((page - 1) * CommandPagination.LinesPerPage).Take(CommandPagination.LinesPerPage))
            messages.Add(MessageDescriptor.Info("command.help.line", content).WithDefaultText("{0}"));
        if (page < pages)
            messages.Add(MessageDescriptor.Info("command.help.more", page + 1).WithDefaultText("Type /help {0} for more."));
        return new(CommandExecutionStatus.Success, Messages: messages);
    }

    private static CommandExecutionResult InvalidUsage() => new(
        CommandExecutionStatus.InvalidUsage,
        "command.help.usage",
        [MessageDescriptor.Error("command.help.usage")
            .WithDefaultText("Usage: /help [command or page].")]);
}

public sealed class AliasesCommand(ICommandCatalog commands) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(
        "aliases",
        Array.Empty<string>(),
        ["vega.commands.aliases"],
        Syntax: "aliases");

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 0)
        {
            return ValueTask.FromResult(new CommandExecutionResult(
                CommandExecutionStatus.InvalidUsage,
                "command.aliases.usage",
                [MessageDescriptor.Error("command.aliases.usage")
                    .WithDefaultText("Usage: aliases.")]));
        }

        string[] aliases = commands.SnapshotCommands()
            .Where(command => command.IsAvailableTo(invocation.Principal))
            .SelectMany(command => command.Aliases.Select(alias => $"{alias} -> {command.Name}"))
            .OrderBy(static alias => alias, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return ValueTask.FromResult(CommandExecutionResult.WithMessages(
            MessageDescriptor.Info("command.aliases.list", aliases.Length == 0 ? "none" : string.Join(", ", aliases))
                .WithDefaultText("Aliases: {0}.")));
    }
}
