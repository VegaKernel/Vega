using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Styling;

namespace Vega.TerminalUI;

internal static class OperatorTheme
{
    private static readonly Color Text = Color.Rgb(224, 241, 229);
    private static readonly Color PanelFill = Color.Rgb(8, 22, 15), DialogFill = Color.Rgb(10, 28, 19);
    // TextBox, TextArea, PromptEditor and LogControl replace only the selection
    // background. Keep it dark enough for the existing light text (also ANSI16).
    private static readonly Color SelectionFill = Color.Rgb(27, 77, 52);

    internal static readonly Theme Palette = new()
    {
        Background = Color.Rgb(2, 8, 6), Foreground = Text,
        Surface = PanelFill, SurfaceAlt = Color.Rgb(15, 37, 25),
        ControlFill = Color.Rgb(8, 22, 15), ControlFillHover = Color.Rgb(15, 37, 25),
        ControlFillPressed = Color.Rgb(28, 66, 43), PopupSurface = DialogFill,
        InputFill = Color.Rgb(8, 22, 15), InputFillFocused = Color.Rgb(15, 37, 25),
        Border = Color.Rgb(111, 167, 129), FocusBorder = Color.Rgb(82, 229, 132),
        Primary = Color.Rgb(226, 249, 234), Accent = Color.Rgb(82, 229, 132),
        Selection = SelectionFill, Disabled = Color.Rgb(111, 146, 126),
        Muted = Color.Rgb(157, 193, 172), Error = Color.Rgb(255, 147, 147),
        Warning = Color.Rgb(247, 223, 91), Success = Color.Rgb(82, 229, 132)
    };

    private static readonly Style PanelSurface = Style.None.WithForeground(Text).WithBackground(PanelFill);
    internal static readonly GroupStyle Panel = GroupStyle.Default with
    {
        BackgroundStyle = PanelSurface,
        LabelBackgroundStyle = PanelSurface
    };
    internal static readonly DialogStyle DialogSurface = DialogStyle.Default with
    {
        SurfaceStyle = Style.None.WithForeground(Text).WithBackground(DialogFill),
        LabelBackgroundStyle = Style.None.WithForeground(Text).WithBackground(DialogFill)
    };

    private static readonly Style Selected = Style.None.WithForeground(Text).WithBackground(SelectionFill) | TextStyle.Bold;
    private static readonly Style InactiveSelection = Style.None.WithForeground(Text)
        .WithBackground(Color.Rgb(26, 53, 43)) | TextStyle.Bold;

    private static readonly ListBoxStyle List = ListBoxStyle.Default with
    {
        SelectedFocused = Selected,
        SelectedUnfocused = InactiveSelection
    };

    private static readonly TreeViewStyle Tree = TreeViewStyle.Default with
    {
        SelectedFocused = Selected,
        SelectedUnfocused = InactiveSelection
    };

    internal static void Apply(Visual root)
    {
        root.Style(Palette);
        root.Style(List);
        root.Style(Tree);
        root.Style(Panel);
        root.Style(DialogSurface);
    }
}
