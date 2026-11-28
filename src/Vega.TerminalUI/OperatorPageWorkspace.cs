using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal sealed class OperatorPageWorkspace(IOperatorPageSource? source, Action<string> showPanel, Action<string, TextBlock> execute)
{
    internal readonly MenuItem Menu = new(GetText("Details"));
    private IReadOnlyList<OperatorPage>? known;
    private OperatorPage? active;
    private TextBox filter = new();
    private TextBlock rows = new();
    internal TextBlock Feedback { get; private set; } = new();
    private string? previousText, previousFilter;
    internal Visual? View { get; private set; }
    internal event Action? Changed;

    internal void Close()
    {
        if (active is null) return;
        active = null;
        View = null;
        previousText = previousFilter = null;
        rows.Text = "";
        Changed?.Invoke();
    }

    internal void Refresh()
    {
        var pages = source?.Pages ?? Array.Empty<OperatorPage>();
        if (!ReferenceEquals(known, pages))
        {
            var menu = new List<MenuItem>();
            foreach (var (name, title) in new[] { ("overview", GetText("Overview")), ("players", GetText("Worlds / Players")),
                ("network", GetText("Network")), ("logs", GetText("Logs")) })
                menu.Add(new MenuItem(title, () => { Close(); showPanel(name); }));
            foreach (var page in pages)
                menu.Add(new MenuItem(page.DisplayTitle, () => Open(page)));
            Menu.Items(menu);
            known = pages;
            if (active is not null && !pages.Contains(active)) Close();
        }
        if (active is null) return;
        var text = active.ReadText();
        var query = filter.Text?.Trim() ?? "";
        if (text == previousText && query == previousFilter) return;
        rows.Text = query.Length == 0 ? text : string.Join('\n', text.Split('\n')
            .Where(line => line.Contains(query, StringComparison.OrdinalIgnoreCase)));
        previousText = text;
        previousFilter = query;
    }

    private void Open(OperatorPage page)
    {
        if (source?.Pages.Contains(page) != true) return;
        active = page;
        previousText = previousFilter = null;
        // Controls belong to their visual tree; construct a fresh page when switching directly from another.
        filter = new();
        rows = new();
        Feedback = new();
        var buttons = new HStack(new Button(GetText("Back")).Click(Close));
        foreach (var command in page.Commands)
            buttons.Children.Add(new Button(command.Label).Click(() =>
            {
                if (source.Pages.Contains(page)) execute(command.Command, Feedback);
            }));
        View = new DockLayout(new VStack(new TextBlock(page.DisplayTitle), new HStack(new TextBlock(GetText("Filter ")), filter.MinWidth(24))),
            new ScrollViewer(rows), new VStack(Feedback, buttons));
        Refresh();
        Changed?.Invoke();
    }
}
