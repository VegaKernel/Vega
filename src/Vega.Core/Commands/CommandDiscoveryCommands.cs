using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands;

public sealed class HelpCommand(ICommandCatalog commands) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(
        "help",
        [],
        [],
        Syntax: "help [command or page]") { HelpText = "Lists commands or gives help on them." };

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count > 1)
        {
            return ValueTask.FromResult(InvalidUsage());
        }

        var catalog = commands.SnapshotCommands();

        int page = 1;
        if (invocation.Arguments.Count == 0 || int.TryParse(invocation.Arguments[0], out page))
        {
            return ValueTask.FromResult(page < 1 ? InvalidUsage() : ListPage(catalog.Where(c => c.IsAvailableTo(invocation.Principal)).ToArray(), page));
        }

        string requested = invocation.Arguments[0].TrimStart('/');
        CommandDescriptor? match = catalog.FirstOrDefault(command =>
            command.Name.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
            command.Aliases.Any(alias => alias.Equals(requested, StringComparison.OrdinalIgnoreCase)));
        if (match is null)
        {
            return ValueTask.FromResult(CommandExecutionResult.Failed(
                "command.help.invalid", MessageDescriptor.Error("command.help.invalid").WithDefaultText("Invalid command.")));
        }
        if (!match.IsAvailableTo(invocation.Principal))
            return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.Forbidden, "command.help.denied",
                [MessageDescriptor.Error("command.help.denied").WithDefaultText("You do not have access to this command.")]));

        var title = MessageDescriptor.Success("command.help.title", match.Name).WithDefaultText("/{0} help:");
        var syntax = MessageDescriptor.Info("command.help.line", "/" + (string.IsNullOrEmpty(match.Syntax) ? match.Name : match.Syntax)).WithDefaultText("{0}");
        return ValueTask.FromResult(match.HelpText is { } text
            ? CommandExecutionResult.WithMessages(title, MessageDescriptor.Info("command.help.description." + match.Name).WithDefaultText(text), syntax)
            : CommandExecutionResult.WithMessages(title, syntax));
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
        [],
        Syntax: "aliases <command or alias>") { HelpText = "Shows the aliases for a command." };

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count == 0)
            return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.InvalidUsage,
                "command.aliases.syntax", [MessageDescriptor.Error("command.aliases.syntax")
                    .WithDefaultText("Invalid syntax. Proper syntax: /aliases <command or alias>")]));

        string given = string.Join(" ", invocation.Arguments);
        string name = given.StartsWith('/') ? given[1..] : given;
        var match = commands.SnapshotCommands().FirstOrDefault(command =>
            command.Name == name || command.Aliases.Contains(name, StringComparer.Ordinal));
        if (match is null)
            return ValueTask.FromResult(CommandExecutionResult.Failed("command.aliases.no_match",
                MessageDescriptor.Error("command.aliases.no_match", given)
                    .WithDefaultText("No command or command alias matching \"{0}\" found.")));

        var message = match.Aliases.Count == 0
            ? MessageDescriptor.Info("command.aliases.none", match.Name).WithDefaultText("/{0} defines no aliases.")
            : MessageDescriptor.Info("command.aliases.for_command", match.Name, string.Join(", /", match.Aliases))
                .WithDefaultText("Aliases of /{0}: /{1}");
        return ValueTask.FromResult(CommandExecutionResult.WithMessages(message));
    }
}
