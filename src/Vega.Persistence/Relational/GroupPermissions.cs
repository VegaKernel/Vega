using Vega.Contracts.Authorization;

namespace Vega.Persistence.Relational;

internal static class GroupPermissions
{
    internal static Dictionary<string, PermissionEffect?> Parse(string csv)
    {
        var rules = new Dictionary<string, PermissionEffect?>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool denied = entry[0] == '!';
            string key = denied ? entry[1..] : entry;
            if (key.Contains('%')) key = Uri.UnescapeDataString(key);
            if (key.Length == 0) throw new InvalidDataException("Empty group permission.");
            if (denied || !rules.ContainsKey(key)) rules[key] = denied ? PermissionEffect.Deny : PermissionEffect.Grant;
        }
        return rules;
    }

    internal static string Format(IReadOnlyDictionary<string, PermissionEffect?>? rules)
    {
        if (rules is null) return "";
        return string.Join(',', rules.Where(pair => pair.Value.HasValue).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => (pair.Value == PermissionEffect.Deny ? "!" : "") + Encode(pair.Key)));
    }

    private static string Encode(string key) =>
        key.StartsWith('!') || key.Contains(',') || key.Contains('%') ? Uri.EscapeDataString(key) : key;
}
