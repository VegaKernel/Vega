using XenoAtom.Terminal;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;

namespace Vega.TerminalUI;

internal sealed class CyclingSelect<T>(IEnumerable<T> items, int selectedIndex) : Select<T>(items, selectedIndex)
{
    protected override void OnPointerPressed(PointerEventArgs e)
    {
        // Pressing the open selector dismisses its popup before the double-click reaches the anchor.
        if (e.Button == TerminalMouseButton.Left && e.ClickCount == 2 && Items.Count != 0)
        {
            SelectedIndex = (SelectedIndex + 1) % Items.Count;
            e.Handled = true;
            return;
        }
        base.OnPointerPressed(e);
    }
}
