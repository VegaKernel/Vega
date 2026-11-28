using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Styling;

namespace Vega.TerminalUI;

internal static class OperatorTheme
{
    internal static readonly Theme Palette = new()
    {
        Background = Color.Rgb(2, 8, 6), Foreground = Color.Rgb(183, 239, 200),
        Surface = Color.Rgb(6, 18, 13), SurfaceAlt = Color.Rgb(13, 42, 25),
        ControlFill = Color.Rgb(6, 18, 13), ControlFillHover = Color.Rgb(13, 42, 25),
        ControlFillPressed = Color.Rgb(30, 78, 44), PopupSurface = Color.Rgb(7, 28, 17),
        InputFill = Color.Rgb(6, 18, 13), InputFillFocused = Color.Rgb(13, 42, 25),
        Border = Color.Rgb(111, 167, 129), FocusBorder = Color.Rgb(82, 229, 132),
        Primary = Color.Rgb(226, 249, 234), Accent = Color.Rgb(82, 229, 132),
        Selection = Color.Rgb(184, 255, 106), Disabled = Color.Rgb(54, 82, 63),
        Muted = Color.Rgb(111, 167, 129), Error = Color.Rgb(255, 107, 107)
    };
}
