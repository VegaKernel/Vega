using Vega.Contracts.Localization;
using XenoAtom.Terminal.UI.Controls;

namespace Vega.TerminalUI;

internal static class TerminalUiLanguages
{
    private static readonly (string Culture, string Name)[] Choices =
    [
        ("en-US", "English"), ("ru-RU", "Русский"), ("es-ES", "Español"),
        ("de-DE", "Deutsch"), ("fr-FR", "Français")
    ];

    internal static string? Normalize(string? culture) => Choices
        .FirstOrDefault(choice => string.Equals(choice.Culture, culture, StringComparison.OrdinalIgnoreCase)).Culture;

    internal static MenuItem Menu(string? current, Action<string?> select)
    {
        MenuItem Choice(string? culture, string name) =>
            new(culture == current ? "✓ " + name : name, () => select(culture));

        var items = Choices.Select(choice => Choice(choice.Culture, choice.Name))
            .Prepend(Choice(null, VegaText.GetText("Use server language"))).ToArray();
        return new MenuItem(VegaText.GetText("Language")).Items(items);
    }
}
