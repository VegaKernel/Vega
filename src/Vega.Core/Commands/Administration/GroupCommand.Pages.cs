using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands.Administration;

public sealed partial class GroupCommand
{
    private CommandExecutionResult ListPage(string action, IReadOnlyList<string> args)
    {
        int pageIndex = action == "listperm" ? 2 : 1;
        int page = 1;
        if ((action == "listperm" && args.Count < 2) || args.Count > pageIndex + 1 ||
            (args.Count == pageIndex + 1 && (!int.TryParse(args[pageIndex], out page) || page < 1))) return Usage();
        string command = "/group " + action;
        IReadOnlyList<string> lines;
        if (action == "help")
        {
            lines = Descriptor.Syntax!["group ".Length..].Split(" | ");
        }
        else if (action == "list")
        {
            lines = CommandPagination.BuildLines(authorization.SnapshotGroups().Select(group => group.Name).Order(StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            if (!authorization.TryGetGroup(args[1], out var group) || group is null) return NotFound();
            command += " " + group.Name;
            var nodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            GroupSnapshot? current = group;
            while (current is not null && visited.Add(current.Name))
            {
                nodes.UnionWith(current.Permissions);
                if (current.ParentName is null || !authorization.TryGetGroup(current.ParentName, out current)) break;
            }
            lines = CommandPagination.BuildLines(nodes.Where(node => authorization.HasPermission(group.Name, node)).Order(StringComparer.OrdinalIgnoreCase));
        }
        int pages = Math.Max(1, (lines.Count + CommandPagination.LinesPerPage - 1) / CommandPagination.LinesPerPage);
        page = Math.Min(pages, page);
        var messages = new List<MessageDescriptor>
        {
            action switch
            {
                "help" => MessageDescriptor.Info("command.group.help-page", command, page, pages).WithDefaultText("Group Sub-Commands ({1}/{2}):"),
                "list" => MessageDescriptor.Info("command.group.list-page", command, page, pages).WithDefaultText("Groups ({1}/{2}):"),
                _ => MessageDescriptor.Info("command.group.permission-page", args[1], page, pages).WithDefaultText("Permissions for {0} ({1}/{2}):")
            }
        };
        foreach (var line in lines.Skip((page - 1) * CommandPagination.LinesPerPage).Take(CommandPagination.LinesPerPage))
            messages.Add(MessageDescriptor.Info("command.group.line", line).WithDefaultText("{0}"));
        if (lines.Count == 0) messages.Add(MessageDescriptor.Info("command.group.empty").WithDefaultText("No entries."));
        if (page < pages) messages.Add(MessageDescriptor.Info("command.group.more", command, page + 1).WithDefaultText("Type {0} {1} for more."));
        return new(CommandExecutionStatus.Success, Messages: messages);
    }
}
