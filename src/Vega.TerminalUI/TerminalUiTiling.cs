using System.Drawing;

namespace Vega.TerminalUI;

internal static class TerminalUiTiling
{
    private const int EdgeTolerance = 1;

    // Keep the original layout whenever there is room. Split an existing
    // tile on open instead of painting a new panel over its neighbours.
    private const int OpenMinimumWidth = 24, OpenMinimumHeight = 7;

    internal static Rectangle Resolve(TerminalUiPanelLayout panel, Size desktop)
    {
        int width = Math.Max(0, desktop.Width), height = Math.Max(0, desktop.Height);
        int x = Math.Clamp(width * panel.XPercent / 100, 0, width);
        int y = Math.Clamp(panel.YRows ?? height * panel.YPercent / 100, 0, height);
        int right = Math.Clamp(width * (panel.XPercent + panel.WidthPercent) / 100, x, width);
        int rows = panel.HeightRows ?? (panel.YRows is null
            ? height * (panel.YPercent + panel.HeightPercent) / 100 - y
            : height * panel.HeightPercent / 100);
        return new Rectangle(x, y, right - x, Math.Clamp(rows, 0, height - y));
    }

    internal static bool MakeRoom(string name, Dictionary<string, TerminalUiPanelLayout> panels, Size desktop)
    {
        if (desktop.Width <= 0 || desktop.Height <= 0) return true;
        var occupied = panels.Where(p => p.Key != name && p.Value.Visible)
            .ToDictionary(p => p.Key, p => Resolve(p.Value, desktop));
        Rectangle requested = Resolve(panels[name], desktop);
        if (Usable(requested) && !occupied.Values.Any(r => r.IntersectsWith(requested))) return true;

        foreach (var (key, rect) in occupied.OrderByDescending(p => (long)p.Value.Width * p.Value.Height))
        {
            // Do not split an old, manually overlapping rectangle. Its
            // foreground remains opaque until the operator resets the layout.
            if (occupied.Any(p => p.Key != key && p.Value.IntersectsWith(rect))) continue;
            var panel = panels[key];
            bool verticalFirst = rect.Height * OpenMinimumWidth > rect.Width * OpenMinimumHeight;
            if (!TrySplit(panel, desktop, verticalFirst, out var first, out var second) &&
                !TrySplit(panel, desktop, !verticalFirst, out first, out second)) continue;
            panels[key] = first;
            panels[name] = second;
            return true;
        }
        // A small terminal cannot tile every window at a readable size.
        // The caller opens this panel as a temporary full-workspace view.
        return false;
    }

    private static bool TrySplit(TerminalUiPanelLayout panel, Size desktop, bool vertical,
        out TerminalUiPanelLayout first, out TerminalUiPanelLayout second)
    {
        first = second = panel;
        if (vertical)
        {
            // Preserve fixed rows (in particular the default network/roster).
            if (panel.YRows is not null || panel.HeightRows is not null) return false;
            int extent = Math.Min(panel.HeightPercent, 100 - panel.YPercent);
            int half = extent / 2;
            first = panel with { HeightPercent = half };
            second = panel with { YPercent = panel.YPercent + half, HeightPercent = extent - half };
        }
        else
        {
            int extent = Math.Min(panel.WidthPercent, 100 - panel.XPercent);
            int half = extent / 2;
            first = panel with { WidthPercent = half };
            second = panel with { XPercent = panel.XPercent + half, WidthPercent = extent - half };
        }
        return Usable(Resolve(first, desktop)) && Usable(Resolve(second, desktop)) &&
            first.WidthPercent >= 15 && second.WidthPercent >= 15 &&
            first.HeightPercent >= 10 && second.HeightPercent >= 10;
    }

    internal static void FillVacancy(string name, Dictionary<string, TerminalUiPanelLayout> panels, Size desktop)
    {
        if (desktop.Width <= 0 || desktop.Height <= 0) return;
        var removed = panels[name];
        foreach (var (key, neighbour) in panels)
        {
            if (key == name || !neighbour.Visible || !TryMerge(removed, neighbour, out var merged)) continue;
            Rectangle region = Resolve(merged, desktop);
            if (panels.Any(p => p.Key != key && p.Key != name && p.Value.Visible &&
                Resolve(p.Value, desktop).IntersectsWith(region))) continue;
            panels[key] = merged;
            return;
        }
    }

    private static bool TryMerge(TerminalUiPanelLayout a, TerminalUiPanelLayout b, out TerminalUiPanelLayout merged)
    {
        merged = b;
        int ax = Math.Min(100, a.XPercent + a.WidthPercent), bx = Math.Min(100, b.XPercent + b.WidthPercent);
        if (a.YPercent == b.YPercent && a.HeightPercent == b.HeightPercent && a.YRows == b.YRows &&
            a.HeightRows == b.HeightRows && (ax == b.XPercent || bx == a.XPercent))
        {
            int x = Math.Min(a.XPercent, b.XPercent);
            merged = b with { XPercent = x, WidthPercent = Math.Max(ax, bx) - x };
            return true;
        }
        int ay = Math.Min(100, a.YPercent + a.HeightPercent), by = Math.Min(100, b.YPercent + b.HeightPercent);
        if (a.YRows is null && b.YRows is null && a.HeightRows is null && b.HeightRows is null &&
            a.XPercent == b.XPercent && ax == bx && (ay == b.YPercent || by == a.YPercent))
        {
            int y = Math.Min(a.YPercent, b.YPercent);
            merged = b with { YPercent = y, HeightPercent = Math.Max(ay, by) - y };
            return true;
        }
        return false;
    }

    private static bool Usable(Rectangle rect) => rect.Width >= OpenMinimumWidth && rect.Height >= OpenMinimumHeight;


    public static string? FindSwapTarget(
        string movingName,
        Rectangle moving,
        IReadOnlyDictionary<string, Rectangle> frames)
    {
        string? target = null;
        int largestIntersection = 0;
        foreach ((string name, Rectangle frame) in frames)
        {
            if (string.Equals(name, movingName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Rectangle intersection = Rectangle.Intersect(moving, frame);
            int area = intersection.Width * intersection.Height;
            if (area > largestIntersection)
            {
                target = name;
                largestIntersection = area;
            }
        }

        return target;
    }

    public static bool TryResizeSharedEdges(
        string movingName,
        Rectangle before,
        Rectangle after,
        IReadOnlyDictionary<string, Rectangle> frames,
        Size desktop,
        out IReadOnlyDictionary<string, Rectangle> resized,
        int minimumWidth = 12,
        int minimumHeight = 5)
    {
        resized = frames;
        if (desktop.Width <= 0 || desktop.Height <= 0 ||
            after.Width < minimumWidth || after.Height < minimumHeight ||
            after.Left < 0 || after.Top < 0 || after.Right > desktop.Width || after.Bottom > desktop.Height)
        {
            return false;
        }

        var result = new Dictionary<string, Rectangle>(frames, StringComparer.OrdinalIgnoreCase)
        {
            [movingName] = after
        };
        bool adjustedNeighbour = false;

        foreach ((string name, Rectangle neighbour) in frames)
        {
            if (string.Equals(name, movingName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Rectangle changed = neighbour;
            if (before.Left != after.Left &&
                Near(neighbour.Right, before.Left) &&
                Overlaps(neighbour.Top, neighbour.Bottom, before.Top, before.Bottom))
            {
                changed.Width = after.Left - neighbour.Left;
            }

            if (before.Right != after.Right &&
                Near(neighbour.Left, before.Right) &&
                Overlaps(neighbour.Top, neighbour.Bottom, before.Top, before.Bottom))
            {
                changed.X = after.Right;
                changed.Width = neighbour.Right - after.Right;
            }

            if (before.Top != after.Top &&
                Near(neighbour.Bottom, before.Top) &&
                Overlaps(neighbour.Left, neighbour.Right, before.Left, before.Right))
            {
                changed.Height = after.Top - neighbour.Top;
            }

            if (before.Bottom != after.Bottom &&
                Near(neighbour.Top, before.Bottom) &&
                Overlaps(neighbour.Left, neighbour.Right, before.Left, before.Right))
            {
                changed.Y = after.Bottom;
                changed.Height = neighbour.Bottom - after.Bottom;
            }

            if (changed == neighbour)
            {
                continue;
            }

            if (changed.Width < minimumWidth || changed.Height < minimumHeight)
            {
                return false;
            }

            result[name] = changed;
            adjustedNeighbour = true;
        }

        if (!adjustedNeighbour)
        {
            return false;
        }

        var rectangles = result.Values.ToArray();
        for (int i = 0; i < rectangles.Length; i++)
            for (int j = i + 1; j < rectangles.Length; j++)
                if (rectangles[i].IntersectsWith(rectangles[j])) return false;
        resized = result;
        return true;
    }

    private static bool Near(int first, int second) => Math.Abs(first - second) <= EdgeTolerance;

    private static bool Overlaps(int firstStart, int firstEnd, int secondStart, int secondEnd) =>
        Math.Min(firstEnd, secondEnd) > Math.Max(firstStart, secondStart);
}
