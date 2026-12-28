namespace Vega.Modules.Administration;

/// <summary>Optional allowlist for managing accounts and temporary groups after command permission checks.</summary>
public sealed class GroupAssignmentOptions
{
    public Dictionary<string, HashSet<string>> Groups { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
