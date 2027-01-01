using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed class WorldConsoleTabs
{
    internal readonly TabControl View = new() { AllowTabDragReorder = false };
    internal event Action? Changed;
    private bool synchronizing;
    private readonly TextBlock primaryLabel = new(GetText("Primary world"));
    internal readonly LogControl All = new() { MaxCapacity = OperationsDashboardViewModel.ConsoleHistory };
    internal bool IsAll => View.SelectedIndex == 0;

    internal WorldConsoleTabs(LogControl primary)
    {
        View.AddTab(new TextBlock(GetText("All")), All);
        View.AddTab(primaryLabel, primary);
        View.SelectedIndex = 0;
        View.SelectionChanged((_, _) => { if (!synchronizing) Changed?.Invoke(); });
    }

    internal RemoteConsole? Active => View.SelectedIndex > 1 && View.SelectedIndex < View.Tabs.Count
        ? View.Tabs[View.SelectedIndex].Data as RemoteConsole : null;
    internal bool IsPrimary => Active is null;

    internal static string Label(WorldContextSnapshot context) =>
        context.Kind == WorldContextKind.Primary ? GetText("Primary world") :
            context.DisplayName == context.Id.Value ? context.DisplayName : $"{context.DisplayName} [{context.Id.Value}]";

    internal static bool IsLive(WorldContextSnapshot context) =>
        context.Sandbox is { InstanceId: not null, ProcessId: not null };

    internal void Synchronize(IReadOnlyList<WorldContextSnapshot> contexts)
    {
        var selected = Active?.WorldId ?? WorldId.Primary;
        bool all = IsAll;
        var primaryName = contexts.FirstOrDefault(w => w.Kind == WorldContextKind.Primary)?.DisplayName ?? GetText("Primary world");
        if (primaryLabel.Text != primaryName) primaryLabel.Text = primaryName;
        var previous = Active;
        var worlds = contexts.Where(IsLive).ToArray();
        synchronizing = true;
        try
        {
            for (int i = View.Tabs.Count - 1; i > 1; i--)
            {
                var old = (RemoteConsole)View.Tabs[i].Data!;
                if (!worlds.Any(w => w.Id == old.WorldId && w.Sandbox!.InstanceId == old.InstanceId))
                    View.TryCloseTab(i);
            }
            foreach (var world in worlds)
            {
                var remote = View.Tabs.Select(p => p.Data as RemoteConsole)
                    .FirstOrDefault(p => p?.WorldId == world.Id);
                string label = world.DisplayName == primaryName || worlds.Count(w => w.DisplayName == world.DisplayName) > 1
                    ? Label(world) : world.DisplayName;
                if (remote is not null)
                {
                    if (remote.Title.Text != label) remote.Title.Text = label;
                    continue;
                }
                remote = new(world.Id, world.Sandbox!.InstanceId!.Value, label);
                View.AddTab(remote.Page);
            }
            if (all) View.SelectedIndex = 0; else Select(selected);
        }
        finally { synchronizing = false; }
        if (!ReferenceEquals(previous, Active)) Changed?.Invoke();
    }

    internal void Select(WorldId world)
    {
        for (int i = 2; i < View.Tabs.Count; i++)
            if (View.Tabs[i].Data is RemoteConsole remote && remote.WorldId == world)
            { View.SelectedIndex = i; return; }
        View.SelectedIndex = 1;
    }

    internal sealed class RemoteConsole
    {
        internal readonly WorldId WorldId;
        internal readonly Guid InstanceId;
        internal readonly TextBlock Title;
        internal readonly LogControl Logs = new() { MaxCapacity = OperationsDashboardViewModel.ConsoleHistory };
        internal readonly TextBlock Status = new(GetText("Waiting for the sandbox…"));
        internal readonly TabPage Page;
        internal OperationsLogRecord? Last;
        internal (OperationsLogFilter Filter, bool Chat, bool Logs)? Filter;

        internal RemoteConsole(WorldId world, Guid instance, string label)
        {
            WorldId = world;
            InstanceId = instance;
            Title = new(label);
            Page = new(Title, new DockLayout(null, Logs, Status)) { Data = this };
        }
    }
}
