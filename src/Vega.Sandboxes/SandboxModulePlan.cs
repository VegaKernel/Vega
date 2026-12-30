using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace Vega.Sandboxes;

// Both fields must be present on the wire. Omitting a restrictive selection must never enable everything.
internal sealed record SandboxModulePlan([property: JsonRequired] string[] BuiltIns, [property: JsonRequired] string[]? ServerPlugins)
{
    // Two lists of 128 ASCII names fit in one signed 32 KiB control frame.
    internal static FrozenSet<string> Names(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (name is not { Length: >= 1 and <= 100 } || name[0] == '.' || name[^1] == '.' ||
                name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
                result.Count >= 128 || !result.Add(name))
                throw new ArgumentException("Invalid, duplicate or excessive sandbox module names.");
        }
        return result.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }
}
