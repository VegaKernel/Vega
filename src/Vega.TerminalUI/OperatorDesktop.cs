using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Geometry;
using XenoAtom.Terminal.UI.Input;
using Drawing = System.Drawing;

namespace Vega.TerminalUI;

internal sealed class OperatorDesktop : Panel
{
    private readonly Dictionary<string, Group> windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly State<TerminalUiLayoutOptions> layout;
    private string? maximized;
    private string? arranging;
    private TerminalUiLayoutOptions? beforeArrangement;
    private (string Name, int X, int Y, bool Title, bool Left, bool Right, bool Bottom)? drag;

    internal OperatorDesktop(TerminalUiLayoutOptions options)
    {
        Focusable = true;
        IsTabStop = false;
        layout = new(TerminalUiLayoutOptions.Normalize(options));
    }
    internal TerminalUiLayoutOptions Layout => layout.Value;
    internal bool Visible(string name) => windows[name].IsVisible;

    internal void Add(string name, string title, Visual content)
    {
        var frame = new Group(title) { Content = content, HorizontalAlignment = Align.Stretch, VerticalAlignment = Align.Stretch };
        windows.Add(name, frame);
        Children.Add(frame);
        frame.IsVisible = Layout.GetWindow(name).Visible;
    }

    internal bool SetVisible(string name, bool show)
    {
        if (!windows.TryGetValue(name, out var frame)) return false;
        if (maximized != null && (maximized == name || show)) Maximize(maximized);
        frame.IsVisible = show;
        var panels = Layout.Windows.ToDictionary();
        panels[name] = panels[name] with { Visible = show };
        layout.Value = Layout with { Windows = panels };
        if (show)
        {
            BringForward(frame);
            FocusPanel(frame);
        }
        return true;
    }

    private void FocusPanel(Group frame)
    {
        var target = frame.Content;
        if (target is DockLayout dock) target = dock.Content;
        if (target is ScrollViewer scroll) target = scroll.Content;
        App?.Focus(target?.Focusable == true ? target : frame);
    }

    private void BringForward(Group frame)
    {
        if (Children[^1] == frame) return;
        Children.Remove(frame);
        Children.Add(frame);
    }

    internal void Reset()
    {
        EndArrangement(false);
        maximized = null;
        layout.Value = TerminalUiLayoutOptions.Default;
        foreach (var (name, frame) in windows) frame.IsVisible = Layout.GetWindow(name).Visible;
    }

    protected override void ArrangeCore(in Rectangle bounds)
    {
        foreach (var (name, frame) in windows)
        {
            if (!frame.IsVisible) continue;
            var panel = Layout.GetWindow(name);
            int x = bounds.Width * panel.XPercent / 100;
            int y = panel.YRows ?? bounds.Height * panel.YPercent / 100;
            int w = Math.Min(bounds.Width - x, bounds.Width * (panel.XPercent + panel.WidthPercent) / 100 - x);
            int h = Math.Min(bounds.Height - y, panel.HeightRows ?? (panel.YRows == null ? bounds.Height * (panel.YPercent + panel.HeightPercent) / 100 - y : bounds.Height * panel.HeightPercent / 100));
            var slot = name == maximized ? bounds : new Rectangle(bounds.X + x, bounds.Y + y, Math.Max(0, w), Math.Max(0, h));
            frame.Measure(new Size(slot.Width, slot.Height));
            frame.Arrange(slot);
        }
    }

    internal void ArrangeFocused()
    {
        if (arranging != null) { EndArrangement(false); return; }
        for (var current = App?.FocusedElement; current != null; current = current.Parent)
        {
            if (current is not Group frame || !windows.ContainsValue(frame)) continue;
            if (maximized != null) Maximize(maximized);
            arranging = windows.First(pair => pair.Value == frame).Key;
            beforeArrangement = Layout;
            frame.TopRightText = new TextBlock(GetText("Arrange"));
            App?.Focus(this);
            return;
        }
    }

    private void EndArrangement(bool cancel)
    {
        if (arranging is null) return;
        var frame = windows[arranging];
        frame.TopRightText = null;
        if (cancel && beforeArrangement != null) layout.Value = beforeArrangement;
        arranging = null;
        beforeArrangement = null;
        FocusPanel(frame);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (arranging is not { } name) return;
        if (e.Key is TerminalKey.Enter or TerminalKey.Escape)
        {
            EndArrangement(e.Key == TerminalKey.Escape);
            e.Handled = true;
            return;
        }
        int dx = e.Key switch { TerminalKey.Left => -1, TerminalKey.Right => 1, _ => 0 };
        int dy = e.Key switch { TerminalKey.Up => -1, TerminalKey.Down => 1, _ => 0 };
        if (dx == 0 && dy == 0) return;
        e.Handled = true;
        var frames = Frames();
        var start = frames[name];
        var changed = start;
        if (e.Modifiers.HasFlag(TerminalModifiers.Shift))
        {
            if (dx != 0 && start.Right >= Bounds.Width) { changed.X += dx; changed.Width -= dx; }
            else changed.Width += dx;
            if (dy != 0 && start.Bottom >= Bounds.Height) { changed.Y += dy; changed.Height -= dy; }
            else changed.Height += dy;
            ApplyTiling(name, frames, changed, false);
        }
        else
        {
            // Cross the adjacent edge by one cell so the existing tile selection rule chooses the neighbour.
            changed.Offset(dx, dy);
            ApplyTiling(name, frames, changed, true);
        }
    }

    private void Maximize(string name)
    {
        maximized = maximized == name ? null : name;
        foreach (var (key, frame) in windows)
            frame.IsVisible = maximized == null ? Layout.GetWindow(key).Visible : key == maximized;
        // A single visible window also needs a new arrangement.
        layout.Value = Layout with { Windows = Layout.Windows.ToDictionary() };
        FocusPanel(windows[name]);
    }

    protected override void OnPointerPressed(PointerEventArgs e)
    {
        if (e.RoutingPhase != RoutingPhase.Preview || e.Button != TerminalMouseButton.Left) return;
        var frame = Children.OfType<Group>().LastOrDefault(g => g.IsVisible && g.Bounds.Contains(e.UiX, e.UiY));
        if (frame is null) return;
        var b = frame.Bounds;
        bool top = e.UiY == b.Top, left = e.UiX == b.Left, right = e.UiX == b.Right - 1, bottom = e.UiY == b.Bottom - 1;
        if (!top && !left && !right && !bottom) return;
        string name = windows.First(pair => pair.Value == frame).Key;
        if (top && e.ClickCount == 2) { drag = null; Maximize(name); }
        else if (maximized == null) drag = (name, e.UiX, e.UiY, top, left, right, bottom);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerEventArgs e)
    {
        if (e.RoutingPhase != RoutingPhase.Preview || e.Button != TerminalMouseButton.Left || drag is not { } gesture) return;
        drag = null;
        e.Handled = true;
        int dx = e.UiX - gesture.X, dy = e.UiY - gesture.Y;
        if (dx == 0 && dy == 0) return;
        var frames = Frames();
        var start = frames[gesture.Name];
        var changed = start;
        if (gesture.Title) changed.Offset(dx, dy);
        else
        {
            if (gesture.Left) { changed.X += dx; changed.Width -= dx; }
            if (gesture.Right) changed.Width += dx;
            if (gesture.Bottom) changed.Height += dy;
        }
        ApplyTiling(gesture.Name, frames, changed, gesture.Title);
    }

    private Dictionary<string, Drawing.Rectangle> Frames() => windows.Where(p => p.Value.IsVisible).ToDictionary(p => p.Key, p =>
        new Drawing.Rectangle(p.Value.Bounds.X - Bounds.X, p.Value.Bounds.Y - Bounds.Y, p.Value.Bounds.Width, p.Value.Bounds.Height));

    private void ApplyTiling(string name, Dictionary<string, Drawing.Rectangle> frames, Drawing.Rectangle changed, bool swap)
    {
        var panels = Layout.Windows.ToDictionary();
        if (swap)
        {
            string? target = TerminalUiTiling.FindSwapTarget(name, changed, frames);
            if (target == null) return;
            (panels[target], panels[name]) = (panels[name], panels[target]);
        }
        else
        {
            if (!TerminalUiTiling.TryResizeSharedEdges(name, frames[name], changed, frames,
                new Drawing.Size(Bounds.Width, Bounds.Height), out var resized)) return;
            foreach (var (key, r) in resized)
                if (r != frames[key])
                    panels[key] = new(true, Percent(r.X, Bounds.Width), Percent(r.Y, Bounds.Height),
                        Percent(r.Width, Bounds.Width), Percent(r.Height, Bounds.Height));
        }
        layout.Value = Layout with { Windows = panels };
    }

    private static int Percent(int value, int total) => (int)Math.Round(100d * value / total);
}
