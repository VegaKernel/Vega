using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;

namespace Vega.Core.Authorization;

// Reference identity separates successive activations of the same module.
internal sealed class SessionBenefitSource(string name, IReadOnlyList<string> groups, Func<bool> active)
{
    internal readonly string Name = name;
    internal readonly HashSet<string> Groups = new(groups, StringComparer.OrdinalIgnoreCase);
    internal readonly Func<bool> Active = active;
}

// Accessed only under the player authorization lock. Templates are resolved in the
// same immutable snapshot as the base permission, never copied into account data.
internal sealed class SessionBenefits(AccountId account)
{
    private readonly record struct Grant(string Template, DateTimeOffset Until, int Priority);
    private readonly Dictionary<SessionBenefitSource, Grant> grants = [];

    internal void Set(SessionBenefitSource source, string template, DateTimeOffset until, int priority) =>
        grants[source] = new(template, until, priority);

    internal bool Remove(SessionBenefitSource source)
    {
        grants.Remove(source);
        return grants.Count == 0;
    }

    private bool Eligible(IPlayerPermissionSnapshot rules, string group, DateTimeOffset now) =>
        rules.TryFindLease(account, now, out var lease) && lease is null &&
        rules.ResolveGroup(account, group, false, now) == group;

    internal bool Grants(IPlayerPermissionSnapshot rules, string group, string permission, DateTimeOffset now)
    {
        if (!Eligible(rules, group, now)) return false;
        foreach (var (source, grant) in grants)
            if (now < grant.Until && source.Active() && source.Groups.Contains(group) &&
                rules.HasPermission(grant.Template, permission)) return true;
        return false;
    }

    internal GroupSnapshot ChatGroup(IPlayerPermissionSnapshot rules, GroupSnapshot group, DateTimeOffset now)
    {
        if (!Eligible(rules, group.Name, now)) return group;
        foreach (var (source, grant) in grants)
        {
            if (grant.Priority == 0 || grant.Priority < group.PresentationPriority ||
                (grant.Priority == group.PresentationPriority && string.CompareOrdinal(source.Name, group.PresentationSource) >= 0) ||
                now >= grant.Until || !source.Active() || !source.Groups.Contains(group.Name) ||
                !rules.TryGetGroup(grant.Template, out var template) || template is null) continue;
            group = group with { Presentation = template.Presentation, PresentationPriority = grant.Priority, PresentationSource = source.Name };
        }
        return group;
    }
}
