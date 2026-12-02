using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed class OperatorPageWorkspace(IOperatorPageSource? source, Action<string> showPanel,
    Action<string, TextBlock> execute, Action<WorldId>? showWorldLogs = null)
{
    internal readonly MenuItem Menu = new(GetText("Details"));
    private IReadOnlyList<OperatorPage>? known;
    private InspectionWorld[] knownWorlds = [];
    private OperatorPage? active;
    internal WorldInspectionTarget? RemoteTarget { get; private set; }
    private TextBox filter = new();
    private TextBlock rows = new();
    internal TextBlock Feedback { get; private set; } = new();
    private string? previousText, previousFilter;
    internal Visual? View { get; private set; }
    internal event Action? Changed;

    internal void Close()
    {
        if (active is null && RemoteTarget is null) return;
        active = null;
        RemoteTarget = null;
        View = null;
        previousText = previousFilter = null;
        rows.Text = "";
        Changed?.Invoke();
    }

    internal void Refresh(OperationsSnapshot? current = null, SandboxInspectionSnapshot? remote = null, bool completed = false)
    {
        var pages = source?.Pages ?? Array.Empty<OperatorPage>();
        var worlds = current is null ? knownWorlds : current.WorldContexts
            .Where(w => w.Kind == WorldContextKind.Primary || WorldConsoleTabs.IsLive(w))
            .Select(w => new InspectionWorld(w.Id, WorldConsoleTabs.Label(w), w.Sandbox?.InstanceId,
                w.Kind == WorldContextKind.Primary || w.Sandbox?.State == SandboxLifecycleState.Ready)).ToArray();
        if (!ReferenceEquals(known, pages) || !knownWorlds.SequenceEqual(worlds))
        {
            var menu = new List<MenuItem>();
            foreach (var (name, title) in new[] { ("overview", GetText("Overview")), ("players", GetText("Worlds / Players")),
                ("network", GetText("Network")), ("logs", GetText("Logs")) })
                menu.Add(new MenuItem(title, () => { Close(); showPanel(name); }));
            bool hierarchical = showWorldLogs is not null && worlds.Length > 0;
            if (hierarchical)
            {
                foreach (var world in worlds)
                {
                    var entries = new List<MenuItem>
                    {
                        new(GetText("Logs"), () => { Close(); showWorldLogs!(world.Id); })
                    };
                    foreach (var page in pages.Where(p => p.InspectionKind.HasValue))
                    {
                        if (world.InstanceId is Guid generation)
                            entries.Add(new MenuItem(page.DisplayTitle, () => OpenRemote(world, generation, page))
                            { IsEnabled = world.Ready });
                        else
                            entries.Add(new MenuItem(page.DisplayTitle, () => Open(page)));
                    }
                    menu.Add(new MenuItem(world.Label).Items(entries));
                }
            }
            foreach (var page in pages.Where(p => !hierarchical || !p.InspectionKind.HasValue))
                menu.Add(new MenuItem(page.DisplayTitle, () => Open(page)));
            Menu.Items(menu);
            known = pages;
            knownWorlds = worlds;
            if (active is not null && !pages.Contains(active)) Close();
            if (RemoteTarget is { } target && !worlds.Any(w => w.Id == target.WorldId &&
                w.InstanceId == target.InstanceId && w.Ready)) Close();
        }
        if (active is null && RemoteTarget is null) return;
        var text = active?.ReadText() ?? (remote is { Text: { } value } && RemoteTarget!.Matches(remote)
            ? value : completed ? GetText("Remote inspection unavailable.") : GetText("Waiting for the sandbox…"));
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
        RemoteTarget = null;
        ShowPage(page.DisplayTitle, page.Commands, page);
        Refresh();
        Changed?.Invoke();
    }

    private void OpenRemote(InspectionWorld world, Guid generation, OperatorPage page)
    {
        if (!knownWorlds.Contains(world) || !world.Ready || page.InspectionKind is not { } kind) return;
        active = null;
        RemoteTarget = new(world.Id, generation, new(kind));
        ShowPage($"{world.Label} · {page.DisplayTitle}", [], null);
        Refresh();
        Changed?.Invoke();
    }

    private void ShowPage(string title, IReadOnlyList<OperatorPageCommand> commands, OperatorPage? page)
    {
        previousText = previousFilter = null;
        // Controls belong to their visual tree; construct a fresh page when switching directly from another.
        filter = new();
        rows = new();
        Feedback = new();
        var buttons = new HStack(new Button(GetText("Back")).Click(Close));
        foreach (var command in commands)
            buttons.Children.Add(new Button(command.Label).Click(() =>
            {
                if (page is not null && source?.Pages.Contains(page) == true) execute(command.Command, Feedback);
            }));
        View = new DockLayout(new VStack(new TextBlock(title), new HStack(new TextBlock(GetText("Filter ")), filter.MinWidth(24))),
            new ScrollViewer(rows), new VStack(Feedback, buttons));
    }

    private sealed record InspectionWorld(WorldId Id, string Label, Guid? InstanceId, bool Ready);
}
