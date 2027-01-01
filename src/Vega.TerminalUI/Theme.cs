using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Styling;

namespace Vega.TerminalUI;

internal static class OperatorTheme
{
    private static readonly Color Text = Color.Rgb(224, 241, 229);
    private static readonly Color PanelFill = Color.Rgb(10, 27, 21), DialogFill = Color.Rgb(14, 34, 27);
    internal static readonly Color Mint = Color.Rgb(117, 231, 165);
    internal static readonly Color Subtle = Color.Rgb(148, 185, 168);
    internal static readonly Color Bar = Color.Rgb(24, 56, 45);
    private static readonly Color Line = Color.Rgb(51, 108, 85);
    internal static readonly TextBlockStyle Caption = TextBlockStyle.Default with { Foreground = Mint, TextStyle = TextStyle.Bold };
    internal static readonly TextBlockStyle Brand = Caption with { Background = Bar };
    internal static readonly TextBlockStyle Muted = TextBlockStyle.Default with { Foreground = Subtle };
    internal static readonly TextBlockStyle Header = Muted with { Background = Color.Rgb(16, 38, 30) };
    // TextBox, TextArea, PromptEditor and LogControl replace only the selection
    // background. Keep it dark enough for the existing light text (also ANSI16).
    private static readonly Color SelectionFill = Color.Rgb(27, 77, 52);

    internal static readonly Theme Palette = new()
    {
        Background = Color.Rgb(8, 20, 16), Foreground = Text,
        Surface = PanelFill, SurfaceAlt = Color.Rgb(15, 37, 25),
        ControlFill = Bar, ControlFillHover = Color.Rgb(34, 80, 62),
        ControlFillPressed = Color.Rgb(28, 66, 43), PopupSurface = DialogFill,
        InputFill = Bar, InputFillFocused = Color.Rgb(28, 68, 52),
        Border = Line, FocusBorder = Color.Rgb(252, 211, 103),
        Primary = Color.Rgb(226, 249, 234), Accent = Color.Rgb(82, 229, 132),
        Selection = SelectionFill, Disabled = Color.Rgb(111, 146, 126),
        Muted = Color.Rgb(157, 193, 172), Error = Color.Rgb(255, 147, 147),
        Warning = Color.Rgb(247, 223, 91), Success = Color.Rgb(82, 229, 132)
    };

    private static readonly Style PanelSurface = Style.None.WithForeground(Text).WithBackground(PanelFill);
    internal static readonly GroupStyle Panel = GroupStyle.Default with
    {
        BackgroundStyle = PanelSurface,
        BorderCellStyle = Style.None.WithForeground(Line).WithBackground(PanelFill),
        FocusedBorderCellStyle = Style.None.WithForeground(Color.Rgb(66, 139, 105)).WithBackground(PanelFill),
        LabelBackgroundStyle = PanelSurface
    };
    internal static readonly DialogStyle DialogSurface = DialogStyle.Single with
    {
        BorderCellStyle = Style.None.WithForeground(Mint).WithBackground(DialogFill),
        FocusedBorderCellStyle = Style.None.WithForeground(Mint).WithBackground(DialogFill),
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

    internal static readonly ButtonStyle PrimaryButton = ButtonStyle.Default with
    {
        ShowBorder = false, Padding = new(1, 0, 1, 0),
        Normal = Style.None.WithForeground(PanelFill).WithBackground(Mint) | TextStyle.Bold,
        Focused = Style.None.WithForeground(PanelFill).WithBackground(Color.Rgb(254, 213, 103)) | TextStyle.Bold
    };

    internal static void Apply(Visual root)
    {
        root.Style(Palette);
        root.Style(SelectStyle.Default with
        {
            NormalStyle = Style.None.WithForeground(Text).WithBackground(Bar),
            HoverStyle = Style.None.WithForeground(Mint).WithBackground(SelectionFill),
            FocusedStyle = Selected
        });
        root.Style(LogControlStyle.Default with { Background = PanelFill });
        root.Style(ButtonStyle.Default with { Padding = new(1, 0, 1, 0), ShowBorder = false,
            Normal = Style.None.WithForeground(Mint).WithBackground(Bar),
            Focused = Style.None.WithForeground(PanelFill).WithBackground(Mint) | TextStyle.Bold });
        root.Style(MenuBarStyle.Default with { ItemSpacing = 0, ItemPadding = new(1, 0, 1, 0),
            BarStyle = Style.None.WithForeground(Text).WithBackground(Bar),
            ItemStyle = Style.None.WithForeground(Text).WithBackground(Bar),
            ItemOpenStyle = Selected, ItemSelectedStyle = Selected });
        root.Style(TabControlStyle.NoBorder with { StripStyle = PanelSurface,
            TabStyle = Style.None.WithForeground(Subtle).WithBackground(PanelFill),
            TabSelectedStyle = Selected });
        root.Style(List);
        root.Style(Tree);
        root.Style(Panel);
        root.Style(DialogSurface);
    }
}

// A backdrop fill would erase the console. Keep glyphs but mute all underlying styles.
internal sealed class ModalShade : Visual
{
    private static readonly Style Shade = Style.None.WithForeground(Color.Rgb(46, 76, 63)).WithBackground(Color.Rgb(5, 14, 10));

    protected override void RenderOverride(XenoAtom.Terminal.UI.Rendering.CellBuffer buffer)
    {
        for (int y = Bounds.Top; y < Bounds.Bottom; y++)
        for (int x = Bounds.Left; x < Bounds.Right; x++)
            buffer.OverlayCellStyle(x, y, Shade);
    }
}
