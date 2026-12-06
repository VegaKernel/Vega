using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Vega.TerminalUI;

internal static class OperatorMenuKeys
{
    // Actions, Details, Settings, View, Help, Configs, Language.
    private const string TopKeys = "aesvhcl";
    private static readonly string[] ItemKeys = ["csxbm", "opel", "r", "opmnlugcrd st", "ka", "e", "012345"];

    private static bool InDialog(Visual? target)
    {
        for (; target != null; target = target.Parent)
            if (target is Dialog { IsModal: true }) return true;
        return false;
    }

    internal static void Bind(TerminalApp app, MenuBar menu)
    {
        for (int i = 0; i < Math.Min(menu.Items.Count, TopKeys.Length); i++)
        {
            int index = i;
            app.GlobalCommands.Add(new Command
            {
                Id = "Vega.Menu." + index, LabelMarkup = GetText("Menu"), Gesture = new KeyGesture(TopKeys[index], TerminalModifiers.Alt),
                CanExecute = target => menu.IsVisible && !InDialog(target), Execute = _ => menu.OpenMenu(index)
            });
        }

        app.Root.KeyDown((_, e) =>
        {
            if (e.Modifiers != TerminalModifiers.None || e.Char is not char key) return;
            for (var v = app.FocusedElement; v != null; v = v.Parent)
            {
                if (v is not Popup popup || popup.Anchor is null) continue;
                for (int i = 0; i < menu.Items.Count; i++)
                {
                    if (menu.Items[i].Header.Parent != popup.Anchor) continue;
                    int item = ItemKeys[i].IndexOf(char.ToLowerInvariant(key));
                    if (item < 0 || item >= menu.Items[i].Items.Count) return;
                    var selected = menu.Items[i].Items[item];
                    if (selected.IsEnabled && selected.Action.Invoke is { } invoke)
                    {
                        e.Handled = true;
                        popup.Close();
                        invoke();
                    }
                    return;
                }
            }
        });
    }
}
