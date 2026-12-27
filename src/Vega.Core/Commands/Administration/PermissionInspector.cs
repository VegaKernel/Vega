using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands.Administration;

/// <summary>Read-only diagnostics. Use the same permission snapshot as the dispatcher, without making an authorization decision for the user.</summary>
public sealed class PermissionInspector : ICommandHandler
{
    private readonly IAuthorizationService groups;
    private readonly IAccountService accounts;
    private readonly ICommandCatalog catalog;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public CommandDescriptor Descriptor { get; }

    private PermissionInspector(CommandDescriptor descriptor, IAuthorizationService groups, IAccountService accounts, ICommandCatalog catalog)
        => (Descriptor, this.groups, this.accounts, this.catalog) = (descriptor, groups, accounts, catalog);

    public static IEnumerable<PermissionInspector> Commands(IAuthorizationService groups, IAccountService accounts, ICommandCatalog catalog)
    {
        yield return new(new("perm", [], ["vega.superadmin.user"], Syntax: "perm <permission> [page]")
            { HelpText = "Shows matching commands, plugin owners, explicit rules and effective access." }, groups, accounts, catalog);
        yield return new(new("checkperms", [], ["vega.superadmin.user"], Syntax: "checkperms [page]")
            { HelpText = "Checks permission conflicts, inheritance, duplicate grants and unusually broad access." }, groups, accounts, catalog);
        yield return new(new("grouptree", ["grouphierarchy"], ["vega.admin.userinfo"], Syntax: "grouptree [page]")
            { HelpText = "Shows group inheritance." }, groups, accounts, catalog);
        yield return new(new("gu", ["groupusers"], ["vega.admin.userinfo"], Syntax: "gu <group> [page]")
            { HelpText = "Lists permanent group members, including offline accounts." }, groups, accounts, catalog);
    }

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        int required = Descriptor.Name is "gu" or "perm" ? 1 : 0;
        int page = 1;
        if (args.Count < required || args.Count > required + 1 ||
            required == 1 && (string.IsNullOrWhiteSpace(args[0]) || args[0].Length > 255 || args[0].Any(char.IsControl)) ||
            args.Count > required && (!int.TryParse(args[required], out page) || page < 1))
            return new(CommandExecutionStatus.InvalidUsage, "command.invalid_usage",
                [MessageDescriptor.Error("inspector.usage", Descriptor.Syntax).WithDefaultText("Usage: /{0}")]);

        token.ThrowIfCancellationRequested();
        var snapshot = (groups as IPlayerPermissionSnapshotSource)?.PlayerPermissionSnapshot;
        if (snapshot is { Available: false })
            return CommandExecutionResult.Failed("inspector.unavailable",
                MessageDescriptor.Error("inspector.unavailable").WithDefaultText("Permission data is unavailable."));
        IGroupPermissionReader rules = snapshot ?? (IGroupPermissionReader)groups;
        if (Descriptor.Name == "gu")
        {
            if (!rules.TryGetGroup(args[0], out var group) || group is null)
                return CommandExecutionResult.Failed("inspector.unknown",
                    MessageDescriptor.Error("inspector.unknown", args[0]).WithDefaultText("Unknown group: {0}."));
            const int size = 20;
            var result = await accounts.ReadGroupMembersAsync(group.Name, page, size, token).ConfigureAwait(false);
            int pages = Math.Max(1, (result.Total - 1) / size + 1);
            if (page > pages)
            {
                page = pages;
                result = await accounts.ReadGroupMembersAsync(group.Name, page, size, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (!invocation.Principal.IsServer && !invocation.Principal.HasPermission("vega.admin.userinfo"))
                return new(CommandExecutionStatus.Forbidden, "command.permission_denied");
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("inspector.members", group.Name, page, pages, result.Total,
                string.Join(", ", result.Names)).WithDefaultText("Members of {0} ({1}/{2}, {3} total): {4}"));
        }

        var all = (snapshot?.Groups ?? groups.SnapshotGroups()).OrderBy(g => g.Name, Names).ToArray();
        var lines = Descriptor.Name switch
        {
            "perm" => Explain(args[0], all, rules),
            "checkperms" => Check(all, rules),
            _ => Tree(all)
        };
        const int perPage = 8;
        var items = lines.ToList();
        int last = Math.Max(1, (items.Count - 1) / perPage + 1);
        page = Math.Min(page, last);
        var header = MessageDescriptor.Info("inspector.page", Descriptor.Name, page, last, items.Count)
            .WithDefaultText("/{0} — page {1}/{2} ({3} results)");
        return CommandExecutionResult.WithMessages([header, .. items.Skip((page - 1) * perPage).Take(perPage)]);
    }

    private IEnumerable<MessageDescriptor> Explain(string key, GroupSnapshot[] all, IGroupPermissionReader rules)
    {
        var aliases = ImportedPermissions.LegacyByCurrent;
        var targets = aliases.Where(p => Names.Equals(key, p.Value)).Select(p => p.Key).DefaultIfEmpty(key);
        var commands = catalog.SnapshotCommands();
        foreach (string name in targets)
        {
            aliases.TryGetValue(name, out var imported);
            if (imported is not null)
                yield return MessageDescriptor.Info("inspector.alias", imported, name).WithDefaultText("Imported name {0} → {1}");
            foreach (var command in commands.Where(c => c.Permissions.Any(p => Matches(name, p))))
                yield return MessageDescriptor.Info("inspector.command", command.Name, command.PluginName ?? "Vega")
                    .WithDefaultText("/{0} — {1}");

            foreach (var group in all)
            {
                var direct = group.Permissions.Where(Match).Concat(group.DeniedPermissions.Where(Match).Select(x => "!" + x)).Order(Names);
                var text = string.Join(", ", direct);
                if (rules.HasPermission(group.Name, name))
                    yield return MessageDescriptor.Info("inspector.allowed", group.Name, text.Length == 0 ? "↑" : text)
                        .WithDefaultText("{0} — allowed ({1})");
                else if (text.Length != 0 || InheritedRule(group, rules, Match))
                    yield return MessageDescriptor.Info("inspector.denied", group.Name, text.Length == 0 ? "↑" : text)
                        .WithDefaultText("{0} — denied ({1})");
            }
            bool Match(string rule) => Matches(name, rule) || imported is not null && Matches(imported, rule);
        }
    }

    private static bool Matches(string name, string rule) => name == "*" || rule == "*" || Names.Equals(name, rule) ||
        Prefix(name, rule) || Prefix(rule, name);

    private static bool Prefix(string pattern, string value) => pattern.EndsWith(".*", StringComparison.Ordinal) &&
        value.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase);

    private static bool InheritedRule(GroupSnapshot group, IGroupPermissionReader rules, Func<string, bool> match)
    {
        for (int i = 0; i < 63 && group.ParentName is { } name && rules.TryGetGroup(name, out var parent) && parent is not null; i++)
        {
            if (parent.Permissions.Any(match) || parent.DeniedPermissions.Any(match)) return true;
            group = parent;
        }
        return false;
    }

    private static IEnumerable<MessageDescriptor> Check(GroupSnapshot[] all, IGroupPermissionReader rules)
    {
        foreach (var group in all)
        {
            string name = group.Name;
            if (group.ParentName is null && group.Permissions.Count == 0 && group.DeniedPermissions.Count == 0)
                yield return MessageDescriptor.Warning("inspector.empty", name).WithDefaultText("{0} has no rules or parent.");
            if (!Names.Equals(name, "superadmin") && rules.HasPermission(name, "*"))
                yield return MessageDescriptor.Warning("inspector.full", name).WithDefaultText("{0} has wildcard access (*).");
            if (group.DeniedPermissions.Contains("*") && group.Permissions.Count > 0)
                yield return MessageDescriptor.Warning("inspector.masked", name).WithDefaultText("{0} denies * and also has explicit grants.");
            foreach (var key in group.Permissions.Intersect(group.DeniedPermissions, Names))
                yield return MessageDescriptor.Warning("inspector.conflict", name, key).WithDefaultText("{0} grants and denies {1}.");
            var seen = new HashSet<string>(Names) { name };
            var current = group;
            while (current.ParentName is { } parent)
            {
                if (!seen.Add(parent) || seen.Count > 64)
                {
                    yield return MessageDescriptor.Warning("inspector.cycle", name, parent).WithDefaultText("{0} has a cycle or exceeds the hierarchy limit at {1}.");
                    break;
                }
                if (!rules.TryGetGroup(parent, out current) || current is null)
                {
                    yield return MessageDescriptor.Warning("inspector.missing", name, parent).WithDefaultText("{0} has a missing parent: {1}.");
                    break;
                }
            }
            if (group.ParentName is not { } inherited) continue;
            foreach (var key in group.Permissions.Order(Names))
                if (rules.HasPermission(inherited, key))
                    yield return MessageDescriptor.Info("inspector.duplicate", name, key, inherited)
                        .WithDefaultText("{0} already inherits {1} from {2}.");
            foreach (var key in group.DeniedPermissions.Order(Names))
                if (InheritedRule(group, rules, p => Names.Equals(key, p)) && !rules.HasPermission(inherited, key))
                    yield return MessageDescriptor.Info("inspector.duplicate", name, "!" + key, inherited)
                        .WithDefaultText("{0} already inherits {1} from {2}.");
        }
    }

    private static IEnumerable<MessageDescriptor> Tree(GroupSnapshot[] all)
    {
        var children = all.ToLookup(g => g.ParentName ?? "", Names);
        var printed = new HashSet<string>(Names);
        foreach (var root in all.OrderBy(g => g.ParentName is not null))
        {
            var stack = new Stack<(GroupSnapshot, int)>();
            stack.Push((root, 0));
            while (stack.TryPop(out var node))
            {
                var (group, depth) = node;
                if (!printed.Add(group.Name)) continue;
                yield return MessageDescriptor.Info("inspector.node", new string(' ', 2 * Math.Min(32, depth)) + group.Name)
                    .WithDefaultText("{0}");
                foreach (var next in children[group.Name].Reverse()) stack.Push((next, depth + 1));
            }
        }
    }
}
