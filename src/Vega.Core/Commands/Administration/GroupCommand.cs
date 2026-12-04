using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands.Administration;

public sealed partial class GroupCommand(IAuthorizationService authorization) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(
        "group",
        [],
        ["vega.groups.manage", "vega.admin.group"],
        Syntax: "group help [page] | list [page] | show <name> | listperm <name> [page] | create <name> [parent] | add <name> [permissions...] | delete|del <name> | rename <name> <new-name> | parent <name> [parent|none] | grant|addperm|deny|revoke|delperm <name|*> <permissions...> | prefix|suffix|color <name> [value|none]") { HelpText = "Manages groups." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        string action = invocation.Arguments.Count == 0 ? "help" : invocation.Arguments[0].ToLowerInvariant();
        action = action switch { "del" => "delete", "addperm" => "grant", "delperm" => "revoke", _ => action };
        if (action is "help" or "list" or "listperm") return ListPage(action, invocation.Arguments);
        if (action == "show")
        {
            return Show(invocation);
        }

        return action switch
        {
            "prefix" or "suffix" or "color" or "parent" when invocation.Arguments.Count == 2 => GetProperty(action, invocation.Arguments[1]),
            "prefix" or "suffix" or "color" when invocation.Arguments.Count >= 3 => await SetPresentationAsync(action, invocation, cancellationToken).ConfigureAwait(false),
            "create" when invocation.Arguments.Count is 2 or 3 => await CreateAsync(invocation, cancellationToken).ConfigureAwait(false),
            "add" when invocation.Arguments.Count >= 2 => await EditPermissionsAsync("add", invocation, cancellationToken).ConfigureAwait(false),
            "rename" when invocation.Arguments.Count == 3 => await RenameAsync(invocation, cancellationToken).ConfigureAwait(false),
            "delete" when invocation.Arguments.Count == 2 => await DeleteAsync(invocation, cancellationToken).ConfigureAwait(false),
            "parent" when invocation.Arguments.Count == 3 => await SetParentAsync(invocation, cancellationToken).ConfigureAwait(false),
            "grant" or "deny" or "revoke" when invocation.Arguments.Count >= 3 => await EditPermissionsAsync(action, invocation, cancellationToken).ConfigureAwait(false),
            _ => Usage()
        };
    }

    private CommandExecutionResult GetProperty(string property, string name)
    {
        if (!authorization.TryGetGroup(name, out var group) || group is null) return NotFound();
        string? value = property switch
        {
            "parent" => group.ParentName,
            "prefix" => group.Presentation.Prefix,
            "suffix" => group.Presentation.Suffix,
            _ => group.Presentation.Color
        };
        return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.group.property", group.Name, property, value ?? "none")
            .WithDefaultText("{0} {1}: {2}"));
    }

    private async ValueTask<CommandExecutionResult> SetPresentationAsync(string action, CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (!authorization.TryGetGroup(invocation.Arguments[1], out GroupSnapshot? group) || group is null)
            return NotFound();
        if (!CanDelegate(invocation.Principal, group.Name))
            return DelegationDenied();
        string value = string.Join(' ', invocation.Arguments.Skip(2));
        bool clear = value.Equals("none", StringComparison.OrdinalIgnoreCase);
        GroupChatPresentation presentation = group.Presentation;
        if (action == "prefix") presentation = presentation with { Prefix = clear ? "" : value };
        else if (action == "suffix") presentation = presentation with { Suffix = clear ? "" : value };
        else if (clear) presentation = presentation with { Color = null };
        else if (TryParseColor(value, out string? color)) presentation = presentation with { Color = color };
        else return Usage();
        if (!presentation.IsValid) return Usage();
        return Mutation(await authorization.SetPresentationAsync(group.Name, presentation, group.Revision,
            invocation.Principal.Name, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<CommandExecutionResult> CreateAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        string? parent = invocation.Arguments.Count == 3 ? invocation.Arguments[2] : null;
        if (parent is not null && !CanDelegate(invocation.Principal, parent))
        {
            return DelegationDenied();
        }

        return Mutation(await authorization.CreateGroupAsync(
            invocation.Arguments[1], parent, invocation.Principal.Name, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<CommandExecutionResult> DeleteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (!authorization.TryGetGroup(invocation.Arguments[1], out GroupSnapshot? group) || group is null)
        {
            return NotFound();
        }

        if (!CanDelegate(invocation.Principal, group.Name))
        {
            return DelegationDenied();
        }

        return Mutation(await authorization.DeleteGroupAsync(
            group.Name, group.Revision, invocation.Principal.Name, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<CommandExecutionResult> SetParentAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (!authorization.TryGetGroup(invocation.Arguments[1], out GroupSnapshot? group) || group is null)
        {
            return NotFound();
        }

        string? parent = invocation.Arguments[2].Equals("none", StringComparison.OrdinalIgnoreCase)
            ? null
            : invocation.Arguments[2];
        if (!CanDelegate(invocation.Principal, group.Name) ||
            (parent is not null && !CanDelegate(invocation.Principal, parent)))
        {
            return DelegationDenied();
        }

        return Mutation(await authorization.SetParentAsync(
            group.Name, parent, group.Revision, invocation.Principal.Name, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<CommandExecutionResult> RenameAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (!authorization.TryGetGroup(invocation.Arguments[1], out var group) || group is null) return NotFound();
        if (!CanDelegate(invocation.Principal, group.Name)) return DelegationDenied();
        return Mutation(await authorization.RenameGroupAsync(group.Name, invocation.Arguments[2], group.Revision,
            invocation.Principal.Name, token).ConfigureAwait(false));
    }

    private async ValueTask<CommandExecutionResult> EditPermissionsAsync(string action, CommandInvocation invocation, CancellationToken token)
    {
        var edits = new Dictionary<string, PermissionEffect?>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in invocation.Arguments.Skip(2))
        foreach (var term in argument.Split(',', StringSplitOptions.TrimEntries))
        {
            string node = term.StartsWith('!') ? term[1..] : term;
            if (string.IsNullOrWhiteSpace(node) || node.Length > 255 || node.Any(char.IsWhiteSpace)) return Usage();
            if (!CanDelegatePermission(invocation.Principal, node)) return DelegationDenied();
            PermissionEffect? effect = action == "revoke" ? null :
                action == "deny" || term.StartsWith('!') ? PermissionEffect.Deny : PermissionEffect.Grant;
            if (edits.TryGetValue(node, out var previous) && previous != effect) return Usage();
            edits[node] = effect;
        }
        string name = invocation.Arguments[1];
        if (action == "add")
        {
            if (name == "*") return Usage();
            return Mutation(await authorization.CreateGroupWithPermissionsAsync(name, edits, invocation.Principal.Name, token).ConfigureAwait(false));
        }
        var targets = name == "*" ? authorization.SnapshotGroups().Where(g => g.Name != "superadmin").ToArray()
            : authorization.TryGetGroup(name, out var group) && group is not null ? [group] : Array.Empty<GroupSnapshot>();
        if (targets.Length == 0) return NotFound();
        if (targets.Any(target => !CanDelegate(invocation.Principal, target.Name))) return DelegationDenied();
        var revisions = targets.ToDictionary(target => target.Name, target => target.Revision, StringComparer.OrdinalIgnoreCase);
        var result = await authorization.SetPermissionsAsync(revisions, edits, invocation.Principal.Name, token).ConfigureAwait(false);
        if (name != "*" || !result.Succeeded) return Mutation(result);
        return CommandExecutionResult.WithMessages(MessageDescriptor.Success("command.group.batch", targets.Length)
            .WithDefaultText("Updated permissions on {0} groups."));
    }

    private CommandExecutionResult Show(CommandInvocation invocation)
    {
        if (invocation.Arguments.Count != 2 ||
            !authorization.TryGetGroup(invocation.Arguments[1], out GroupSnapshot? group) || group is null)
        {
            return NotFound();
        }

        return CommandExecutionResult.WithMessages(
            MessageDescriptor.Info(
                    "command.group.details",
                    group.Name,
                    group.ParentName ?? "none",
                    group.Permissions.Count == 0 ? "none" : string.Join(", ", group.Permissions),
                    group.DeniedPermissions.Count == 0 ? "none" : string.Join(", ", group.DeniedPermissions),
                    group.Revision)
                .WithDefaultText("{0} | parent {1} | grants {2} | denies {3} | revision {4}"),
            MessageDescriptor.Info("command.group.presentation", group.Presentation.Prefix, group.Presentation.Suffix,
                group.Presentation.Color ?? "default").WithDefaultText("Prefix: {0} | suffix: {1} | color: {2}"));
    }

    private static bool TryParseColor(string value, out string? color)
    {
        color = null;
        string hex = value.TrimStart('#');
        if (hex.Length == 6 && hex.All(Uri.IsHexDigit))
        {
            color = hex.ToUpperInvariant();
            return true;
        }
        string[] parts = value.Split(',');
        if (parts.Length != 3 || !byte.TryParse(parts[0], out byte red) ||
            !byte.TryParse(parts[1], out byte green) || !byte.TryParse(parts[2], out byte blue)) return false;
        color = $"{red:X2}{green:X2}{blue:X2}";
        return true;
    }

    private bool CanDelegate(ICommandPrincipal principal, string groupName)
    {
        if (principal.IsServer)
        {
            return true;
        }

        var groups = authorization.SnapshotGroups()
            .ToDictionary(static group => group.Name, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? current = groupName;
        while (current is not null && visited.Add(current) && groups.TryGetValue(current, out GroupSnapshot? group))
        {
            if (group.Permissions.Any(permission => !CanDelegatePermission(principal, permission)))
            {
                return false;
            }

            current = group.ParentName;
        }

        return current is null;
    }

    private bool CanDelegatePermission(ICommandPrincipal principal, string node)
    {
        if (principal.IsServer) return true;
        if (!principal.HasPermission(node)) return false;
        if (node != "*" && !node.EndsWith(".*", StringComparison.Ordinal)) return true;
        string prefix = node[..^1];
        return authorization.SnapshotGroups().SelectMany(group => group.DeniedPermissions)
            .Where(denied => denied.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .All(principal.HasPermission);
    }

    private static CommandExecutionResult Mutation(GroupMutationResult result)
    {
        if (!result.Succeeded)
            return CommandExecutionResult.Failed("command.group.mutation-failed",
                MessageDescriptor.Error("command.group.mutation-failed", result.Code).WithDefaultText("Group operation failed: {0}."));
        string name = result.After?.Name ?? result.Before?.Name ?? "group";
        var message = result.Code switch
        {
            "group.created" => MessageDescriptor.Success("command.group.created", name).WithDefaultText("Group {0} has been added successfully."),
            "group.delete" => MessageDescriptor.Success("command.group.deleted", name).WithDefaultText("Group {0} has been deleted successfully."),
            "group.renamed" => MessageDescriptor.Success("command.group.renamed", result.Before!.Name, name).WithDefaultText("Group {0} has been renamed to {1}."),
            _ => MessageDescriptor.Success("command.group.modified", name).WithDefaultText("Group {0} has been modified successfully.")
        };
        return CommandExecutionResult.WithMessages(message);
    }

    private static CommandExecutionResult NotFound() => CommandExecutionResult.Failed(
        "command.group.not-found",
        MessageDescriptor.Error("command.group.not-found").WithDefaultText("Group not found."));

    private static CommandExecutionResult DelegationDenied() => CommandExecutionResult.Failed(
        "command.group.delegation-denied",
        MessageDescriptor.Error("command.group.delegation-denied")
            .WithDefaultText("You cannot delegate authority that you do not hold."));

    private CommandExecutionResult Usage() => new(
        CommandExecutionStatus.InvalidUsage,
        "command.group.usage",
        [MessageDescriptor.Error("command.syntax", "/" + Descriptor.Syntax)
            .WithDefaultText("Usage: {0}.")]);
}
