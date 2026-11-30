using System.Runtime.InteropServices;
using System.Text;

namespace Vega.TerminalUI;

internal static class ConsoleWindowVisibility
{
    internal static Func<bool> CreateProbe()
    {
        if (!OperatingSystem.IsWindows()) return static () => true;
        nint console = GetConsoleWindow();
        if (console == 0) return static () => true;

        switch (ClassName(console))
        {
            case "ConsoleWindowClass":
                return () => Visible(console);
            case "PseudoConsoleWindow":
                // ConPTY's proxy HWND can be hidden even while its terminal is on screen.
                // Windows Terminal supplies the owner and can change it when a tab is moved.
                nint lastOwner = 0;
                bool isWindowsTerminal = false;
                return () =>
                {
                    const uint GW_OWNER = 4;
                    nint owner = GetWindow(console, GW_OWNER);
                    if (owner != lastOwner)
                    {
                        lastOwner = owner;
                        isWindowsTerminal = owner != 0 && ClassName(owner) == "CASCADIA_HOSTING_WINDOW_CLASS";
                    }
                    return !isWindowsTerminal || Visible(owner);
                };
            default:
                return static () => true;
        }
    }

    private static bool Visible(nint window) => IsWindowVisible(window) && !IsIconic(window);

    private static string ClassName(nint window)
    {
        var name = new StringBuilder(64);
        GetClassNameW(window, name, name.Capacity);
        return name.ToString();
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetConsoleWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
}
