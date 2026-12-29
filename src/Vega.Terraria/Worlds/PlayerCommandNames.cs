using Vega.Contracts.Commands;

namespace Vega.Terraria.Worlds;

/// <summary>Resolves one chat command before readiness, authorization and command policies.</summary>
internal sealed class PlayerCommandNames(WorldGameplayRules rules)
{
    private readonly Dictionary<string, ParsedCommandText>? aliases =
        rules.CommandAliases is { } map ? ParseAliases(map) : null;

    internal static Dictionary<string, ParsedCommandText> ParseAliases(Dictionary<string, string> map)
    {
        var result = new Dictionary<string, ParsedCommandText>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, target) in map)
        {
            if (!ValidName(name) || string.IsNullOrWhiteSpace(target) || target.Length > 256 ||
                target.Any(char.IsControl) || target[0] is '/' or '.' ||
                !CommandTextParser.TryParse(target, out var parsed) || !ValidName(parsed.Name) || !result.TryAdd(name, parsed))
                throw new InvalidDataException($"Invalid or duplicate command alias '{name}'.");
        }
        if (result.Values.Any(p => result.ContainsKey(p.Name)))
            throw new InvalidDataException("Command aliases cannot target other aliases.");
        return result;
    }

    private static bool ValidName(string name) => name.Length is > 0 and <= 64 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private const string Russian = "йцукенгшщзфывапролджэячсмитьбюхъёЙЦУКЕНГШЩЗФЫВАПРОЛДЖЭЯЧСМИТЬБЮХЪЁ";
    private const string English = "qwertyuiopasdfghjkl;'zxcvbnm,.[]`QWERTYUIOPASDFGHJKL:\"ZXCVBNM<>{}~";

    private static string EnglishLayout(string text) => string.Create(text.Length, text, static (buffer, source) =>
    {
        for (int i = 0; i < source.Length; i++)
        {
            int index = Russian.IndexOf(source[i]);
            buffer[i] = index < 0 ? source[i] : English[index];
        }
    });

    // A dot followed by a Russian command means the keyboard layout was wrong
    // for the whole line. Convert before parsing quotes and expanding aliases.
    internal string NormalizeInput(string text) =>
        rules.FixRussianCommandLayout && text.Length > 1 && text[0] == '.' && Russian.Contains(text[1])
            ? EnglishLayout(text) : text;

    internal ParsedCommandText Resolve(ParsedCommandText input, ICommandDispatcher commands)
    {
        var name = input.Name;
        if (rules.FixRussianCommandLayout && name.AsSpan().IndexOfAnyInRange('\u0400', '\u04ff') >= 0)
            name = EnglishLayout(name).ToLowerInvariant();
        if (aliases is null || !aliases.TryGetValue(name, out var alias) || commands.CanDispatch(name))
            return input with { Name = name };
        // Resolve a single command, retaining the original argument tokens, player and silent flag.
        return new(alias.Name, alias.Arguments.Count == 0 ? input.Arguments :
            input.Arguments.Count == 0 ? alias.Arguments : [.. alias.Arguments, .. input.Arguments], input.Silent);
    }
}
