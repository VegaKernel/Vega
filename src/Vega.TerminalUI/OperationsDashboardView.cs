using static Vega.Contracts.Localization.VegaText;
using System.Text;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed partial class OperationsDashboardView
{
    internal OperatorDesktop Desktop { get; }
    internal readonly PromptEditor CommandLine = new() { MaxHeight = 1 };
    internal readonly TextBlock Feedback = new(GetText("Ready. F1 shows keyboard help."));
    private readonly TextBlock overview = new(), rates = new();
    private readonly TextBlock moduleNotice = new(GetText("Server plugin hot reload is disabled in config/modules.json."));
    private readonly ListBox<string> players = new(), modules = new(), regions = new(), moderation = new();
    private readonly LogControl logs = new() { MaxCapacity = OperationsDashboardViewModel.ConsoleHistory }, chat = new() { MaxCapacity = 200 };
    private readonly WorldConsoleTabs consoleTabs;
    private readonly NetworkTrafficChartView traffic = new();
    private readonly CyclingSelect<string> logMode = new([GetText("Logs OFF"), GetText("Logs ALL"), GetText("Logs TRACE+"), GetText("Logs DEBUG+"), GetText("Logs INFO+"), GetText("Logs WARN+"), GetText("Logs ERROR+"), GetText("Logs CRITICAL+")], 1);
    private readonly CyclingSelect<string> chatMode = new([GetText("Chat ON"), GetText("Chat OFF")], 0);
    private readonly OperationsMetricHistory history;
    private readonly State<IReadOnlyList<OperationsMetricSample>> graphSamples = new(Array.Empty<OperationsMetricSample>());
    private readonly HashSet<WorldId> collapsedWorlds = [];
    private readonly Button addSandbox, addBot;
    private PlayerListRow[] rows = [];
    private SandboxPlayerPresence? pressed;
    private bool activateOnRelease;
    private OperationsSnapshot? latest;
    private OperationsLogRecord? lastLog, lastChat;
    private (OperationsLogFilter Filter, bool Chat, bool Logs)? displayedFilter;
    private bool applyingFilter;

    internal OperationsDashboardView(TerminalUiLayoutOptions layout)
    {
        Desktop = new(layout);
        history = new(layout.HistorySamples);
        addSandbox = new Button(GetText("+ Sandbox")).Click(() => SandboxCreateRequested?.Invoke());
        addBot = new Button(GetText("+ Bot")).Click(() => BotManagementRequested?.Invoke());
        Desktop.Add("overview", GetText("Server"), new ScrollViewer(overview));
        Desktop.Add("performance", GetText("TPS / CPU"), Charts(
            Chart("TPS", s => s.TicksPerSecond, Color.Rgb(82, 229, 132), 60),
            Chart(GetText("CPU %"), s => s.CpuPercent, Color.Rgb(87, 223, 226), 100)));
        Desktop.Add("memory", GetText("Memory"), Charts(
            Chart(GetText("Working set MiB"), s => s.WorkingSetMiB, Color.Rgb(82, 229, 132)),
            Chart(GetText("GC heap MiB"), s => s.GcHeapMiB, Color.Rgb(87, 223, 226))));
        Desktop.Add("network", GetText("Network"), new DockLayout(rates, traffic.View, null));
        var roster = new ScrollViewer(players);
        Desktop.Add("players", GetText("Worlds / Players"), new DockLayout(new HStack(addSandbox, addBot), roster, null));
        Desktop.Add("modules", GetText("Modules"), new DockLayout(null, new ScrollViewer(modules), moduleNotice));
        Desktop.Add("regions", GetText("Regions"), new ScrollViewer(regions));
        Desktop.Add("moderation", GetText("Moderation"), new ScrollViewer(moderation));
        Desktop.Add("chat", GetText("Chat"), chat);
        consoleTabs = new(logs);
        consoleTabs.Changed += () =>
        {
            CommandLine.IsEnabled = consoleTabs.IsPrimary;
            if (!consoleTabs.IsPrimary) Feedback.Text = GetText("Remote console is read-only.");
            else if (Feedback.Text == GetText("Remote console is read-only.")) Feedback.Text = GetText("Ready. F1 shows keyboard help.");
        };
        Desktop.Add("logs", GetText("Console"), new DockLayout(new HStack(logMode, chatMode), consoleTabs.View,
            new VStack(Feedback, CommandLine)));
        CommandLine.Accepted((_, e) =>
        {
            if (!consoleTabs.IsPrimary) return;
            CommandLine.Text = "";
            CommandRequested?.Invoke(e.Text);
        });
        logMode.SelectionChanged((_, _) =>
        {
            if (!applyingFilter && logMode.SelectedIndex > 0)
                ConsoleLogLevelChanged?.Invoke(logMode.SelectedIndex == 1 ? null : (OperationsLogLevel)(logMode.SelectedIndex - 2));
        });
        roster.PointerPressed((_, e) => PlayerPressed(e));
        roster.PointerReleased((_, e) => PlayerReleased(e));
        players.KeyDown((_, e) =>
        {
            if (e.Key == TerminalKey.Enter && !e.Handled)
            { e.Handled = true; Activate(players.SelectedIndex); }
        });
        modules.PointerPressed((_, e) =>
        {
            if (e.RoutingPhase != RoutingPhase.Preview || e.Button != TerminalMouseButton.Right || latest is null) return;
            int index = IndexAt(modules, e);
            if ((uint)index >= (uint)latest.Modules.Count) return;
            modules.SelectedIndex = index;
            var module = latest.Modules[index];
            bool canManage = module.IsHotReloadable && latest.ModuleDirectory.IsHotReloadEnabled;
            MenuItem Action(string label, string verb, bool enabled) => new(label,
                () => CommandRequested?.Invoke($"plugin {verb} {QuoteArgument(module.Name)}")) { IsEnabled = enabled };
            ContextMenuService.Show(modules, [Action(GetText("Reload"), "reload", canManage),
                Action(GetText("Unload"), "unload", canManage && module.State is ModuleLoadState.Loaded or ModuleLoadState.Degraded)], e.UiX, e.UiY);
            e.Handled = true;
        });
    }

    internal event Action? SandboxCreateRequested;
    internal event Action? BotManagementRequested;
    internal event Action<WorldId, bool>? SandboxStartRequested;
    internal event Action<SandboxStatus>? SandboxDeleteRequested;
    internal event Action<OperationsLogLevel?>? ConsoleLogLevelChanged;
    internal event Action<string>? CommandRequested;
    internal event Action<PlayerSnapshot, bool>? ModerationRequested;
    internal event Action<PlayerSnapshot>? PlayerDetailsRequested;
    internal event Action<SandboxPlayerPresence, WorldId>? PlayerMoveRequested;
    internal void EnableSandboxCreation(bool enabled) => addSandbox.IsEnabled = enabled;
    internal void EnableBotManagement(bool enabled) => addBot.IsEnabled = enabled;

    internal void ShowCommandResult(string result)
    {
        using var reader = new StringReader(result);
        while (reader.ReadLine() is { } line) logs.AppendLine(line);
        Feedback.Text = result.Split('\n', 2)[0].TrimEnd('\r');
    }

    private static Grid Charts(Visual left, Visual right) => new Grid()
        .Columns(new ColumnDefinition { Width = GridLength.Star(1) }, new ColumnDefinition { Width = GridLength.Star(1) })
        .Rows(new RowDefinition { Height = GridLength.Star(1) })
        .Cell(left, 0, 0).Cell(right, 0, 1);

    private Visual Chart(string title, Func<OperationsMetricSample, double?> read, Color color, double? maximum = null)
    {
        // Matching colors form a solid bar; monochrome terminals still show its ASCII silhouette.
        var fill = Style.None.WithForeground(color).WithBackground(color);
        var canvas = new Canvas(ctx =>
        {
            var samples = graphSamples.Value;
            int width = ctx.Bounds.Width, height = ctx.Bounds.Height;
            if (samples.Count == 0 || height == 0 || width == 0) return;
            double scale = maximum ?? Math.Max(1, samples.Max(read) ?? 0);
            int count = Math.Min(width, samples.Count);
            for (int i = 0; i < count; i++)
            {
                if (read(samples[samples.Count - count + i]) is not double point || !double.IsFinite(point) || point <= 0) continue;
                int rows = (int)Math.Ceiling(Math.Min(1, point / scale) * height);
                ctx.FillRect(width - count + i, height - rows, 1, rows, new Rune('#'), fill);
            }
        });
        var legend = new TextBlock(() => graphSamples.Value.LastOrDefault() is { } sample
            ? $"{title} {read(sample)?.ToString("F1") ?? "—"}" : title);
        return new DockLayout(legend, canvas, null);
    }

    private static int IndexAt(ListBox<string> list, PointerEventArgs e) =>
        list.Bounds.Contains(e.UiX, e.UiY) ? list.Scroll.OffsetY + e.UiY - list.Bounds.Y : -1;

    private void PlayerPressed(PointerEventArgs e)
    {
        if (e.RoutingPhase != RoutingPhase.Preview) return;
        if (e.Button == TerminalMouseButton.Left) { pressed = null; activateOnRelease = false; }
        int index = IndexAt(players, e);
        if ((uint)index >= (uint)rows.Length) return;
        var row = rows[index];
        players.SelectedIndex = index;
        if (e.Button == TerminalMouseButton.Left)
        {
            pressed = row.Source;
            activateOnRelease = e.ClickCount == 2;
            if (activateOnRelease && row.Context is not null) { activateOnRelease = false; e.Handled = true; Activate(index); }
            return;
        }
        if (e.Button != TerminalMouseButton.Right) return;
        MenuItem[] items;
        if (row.Context?.Sandbox is { } sandbox)
        {
            WorldId id = sandbox.Descriptor.WorldId;
            items = [new MenuItem(GetText("Status"), () => CommandRequested?.Invoke($"sandbox status {id}")),
                new MenuItem(GetText("Start"), () => SandboxStartRequested?.Invoke(id, false)),
                new MenuItem(GetText("Stop"), () => CommandRequested?.Invoke($"sandbox stop {id}")),
                new MenuItem(GetText("Restart"), () => SandboxStartRequested?.Invoke(id, true)),
                MenuItem.Separator(), new MenuItem(GetText("Delete"), () => SandboxDeleteRequested?.Invoke(sandbox))];
        }
        else if (row.Player is { } player)
            items = [new MenuItem(GetText("Kick"), () => ModerationRequested?.Invoke(player, false)),
                new MenuItem(GetText("Ban"), () => ModerationRequested?.Invoke(player, true)),
                new MenuItem(GetText("Details"), () => PlayerDetailsRequested?.Invoke(player))];
        else return;
        e.Handled = true;
        ContextMenuService.Show(players, items, e.UiX, e.UiY);
    }

    private void PlayerReleased(PointerEventArgs e)
    {
        if (e.RoutingPhase != RoutingPhase.Preview || e.Button != TerminalMouseButton.Left) return;
        var source = pressed;
        pressed = null;
        bool activate = activateOnRelease;
        activateOnRelease = false;
        int index = IndexAt(players, e);
        if (source is null || latest is null || (uint)index >= (uint)rows.Length) return;
        if (!IsPresent(source, latest))
        {
            Feedback.Text = FormatError("sandbox.transfer.player_not_found");
            return;
        }
        if (activate && SameSession(rows[index].Source, source))
        { e.Handled = true; Activate(index); return; }
        WorldId? target = rows[index].Context?.Id ?? rows[index].Source?.WorldId;
        if (target is null || target == source.WorldId) return;
        e.Handled = true;
        var destination = latest.WorldContexts.FirstOrDefault(w => w.Id == target);
        if (!latest.CanMovePlayersBetweenWorlds || destination is null || destination.SimulationState == WorldContextSimulationState.Stopped ||
            destination.Sandbox is { State: not SandboxLifecycleState.Ready })
            Feedback.Text = GetText($"Start sandbox '{target}' before transferring a player.");
        else PlayerMoveRequested?.Invoke(source, target.Value);
    }

    private static bool SameSession(SandboxPlayerPresence? a, SandboxPlayerPresence? b) =>
        a is not null && b is not null && a.WorldId == b.WorldId && a.Id == b.Id && a.SessionId == b.SessionId;

    private static bool IsPresent(SandboxPlayerPresence source, OperationsSnapshot snapshot) =>
        snapshot.Players.Any(source.Matches) || snapshot.WorldContexts.Any(w => w.Id == source.WorldId &&
            w.Sandbox is { State: SandboxLifecycleState.Ready } sandbox && sandbox.Players.Any(p => SameSession(p, source)));

    private void Activate(int index)
    {
        if ((uint)index >= (uint)rows.Length) return;
        if (rows[index].Player is { } player) PlayerDetailsRequested?.Invoke(player);
        else if (rows[index].Context is { } world && latest is not null)
        {
            if (!collapsedWorlds.Add(world.Id)) collapsedWorlds.Remove(world.Id);
            UpdatePlayers(latest);
        }
    }

    internal void Update(OperationsSnapshot snapshot, OperationsLogFilter filter)
    {
        latest = snapshot;
        var metric = history.Add(snapshot);
        if (Desktop.Visible("overview")) overview.Text = RenderOverview(snapshot);
        if (Desktop.Visible("network"))
        {
            rates.Text = RenderNetwork(metric, traffic.View.Bounds.Width);
            traffic.SetSamples(history.Samples.Select(s => new NetworkTrafficSample(s.InboundPacketsPerSecond, s.OutboundPacketsPerSecond)).ToArray());
        }
        if (Desktop.Visible("performance") || Desktop.Visible("memory")) graphSamples.Value = history.Samples;
        if (Desktop.Visible("players")) UpdatePlayers(snapshot);
        if (Desktop.Visible("modules"))
        {
            moduleNotice.IsVisible = !snapshot.ModuleDirectory.IsHotReloadEnabled;
            UpdateRows(modules, snapshot.Modules.Select(m =>
                $"{StateGlyph(m.State)} {m.Name} {m.Version} {m.StartupDuration.TotalMilliseconds:F0}ms{(m.FaultCount > 0 ? GetText($" faults={m.FaultCount} last={m.LastFaultOperation}: {m.LastFaultSummary}") : "")}{FormatFailure(m.Failure)}"));
        }
        if (Desktop.Visible("regions")) UpdateRows(regions, snapshot.Regions.Select(RenderRegion));
        if (Desktop.Visible("moderation")) UpdateRows(moderation, snapshot.Bans.Select(b =>
            GetText($"BAN · {b.Id} · {b.Subject.Kind}:{b.Subject.Value} · {b.ExpiresAt?.ToString("u") ?? GetText("never")} · {b.Reason}"))
            .Concat(snapshot.Mutes.Select(m => GetText($"MUTE · {m.Id} · {m.SubjectKind}:{m.SubjectValue} · {m.ExpiresAt:u} · {m.Reason}"))));
        applyingFilter = true;
        if (logMode.SelectedIndex > 0) logMode.SelectedIndex = filter.MinimumLevel is { } level ? (int)level + 2 : 1;
        applyingFilter = false;
        if (Desktop.Visible("logs"))
        {
            consoleTabs.Synchronize(snapshot.WorldContexts);
            if (consoleTabs.Active is { } console && !console.Logs.HasSelection)
                PrepareRemoteConsole(console, filter);
        }
        if (Desktop.Visible("logs") && consoleTabs.IsPrimary && !logs.HasSelection)
        {
            var mode = (filter, Chat: chatMode.SelectedIndex == 0, Logs: logMode.SelectedIndex != 0);
            if (displayedFilter != mode) { logs.Clear(); lastLog = null; displayedFilter = mode; }
            UpdateFeed(logs, snapshot.Logs, ref lastLog, mode.Chat, mode.Logs, excludeBackendOutput: true);
        }
        if (Desktop.Visible("chat") && !chat.HasSelection)
            UpdateFeed(chat, snapshot.Chat, ref lastChat, true, false, chatOnly: true);
    }

    internal void SelectConsole(WorldId world, IReadOnlyList<WorldContextSnapshot> contexts)
    {
        consoleTabs.Synchronize(contexts);
        consoleTabs.Select(world);
    }

    internal WorldInspectionTarget? RequestedConsole(OperationsLogFilter filter, bool following)
    {
        if (!Desktop.Visible("logs") || !following || consoleTabs.Active is not { } console || console.Logs.HasSelection ||
            logMode.SelectedIndex == 0 && chatMode.SelectedIndex != 0) return null;
        return new(console.WorldId, console.InstanceId, new(WorldInspectionKind.Console, filter));
    }

    internal void UpdateRemoteConsole(WorldInspectionTarget? target, SandboxInspectionSnapshot? snapshot, bool completed)
    {
        if (target?.Request.Kind != WorldInspectionKind.Console || consoleTabs.Active is not { } console ||
            target.WorldId != console.WorldId || target.InstanceId != console.InstanceId || console.Logs.HasSelection) return;
        var mode = PrepareRemoteConsole(console, target.Request.Filter ?? new OperationsLogFilter());
        if (snapshot is not { Logs: { } records } || !target.Matches(snapshot))
        {
            console.Status.Text = completed ? GetText("Remote inspection unavailable.") : GetText("Waiting for the sandbox…");
            console.Status.IsVisible = true;
            return;
        }
        console.Status.IsVisible = false;
        UpdateFeed(console.Logs, records, ref console.Last, mode.Chat, mode.Logs, bySequence: true);
    }

    private (OperationsLogFilter Filter, bool Chat, bool Logs) PrepareRemoteConsole(
        WorldConsoleTabs.RemoteConsole console, OperationsLogFilter filter)
    {
        var mode = (filter, Chat: chatMode.SelectedIndex == 0, Logs: logMode.SelectedIndex != 0);
        if (console.Filter != mode)
        {
            console.Logs.Clear();
            console.Last = null;
            console.Filter = mode;
        }
        return mode;
    }

    private void UpdatePlayers(OperationsSnapshot snapshot)
    {
        var previous = rows.ElementAtOrDefault(players.SelectedIndex);
        rows = BuildPlayerRows(snapshot);
        UpdateRows(players, rows.Select(r => r.Text));
        if (previous != null)
        {
            int index = Array.FindIndex(rows, r => previous.Context is { } w ? r.Context?.Id == w.Id :
                SameSession(previous.Source, r.Source));
            if (index >= 0 && players.SelectedIndex != index) players.SelectedIndex = index;
        }
    }

    private static void UpdateRows(ListBox<string> list, IEnumerable<string> source)
    {
        int i = 0;
        foreach (string text in source)
        {
            if (i == list.Items.Count) list.Items.Add(text);
            else if (list.Items[i] != text) list.Items[i] = text;
            i++;
        }
        if (list.Items.Count > i) list.Items.RemoveRange(i, list.Items.Count - i);
    }

    private static void UpdateFeed(LogControl control, IReadOnlyList<OperationsLogRecord> records,
        ref OperationsLogRecord? previous, bool showChat, bool showLogs, bool chatOnly = false, bool bySequence = false,
        bool excludeBackendOutput = false)
    {
        int start = records.Count;
        while (start > 0 && !(bySequence ? records[start - 1].Sequence == previous?.Sequence :
            ReferenceEquals(records[start - 1], previous))) start--;
        // Remote snapshots cover a smaller bounded wire window; if the previous
        // record has fallen out of that window, retain the console's own history.
        if (start == 0 && previous is not null && !bySequence) control.Clear();
        for (int i = start; i < records.Count; i++)
        {
            var record = records[i];
            if (excludeBackendOutput && record.Source.StartsWith("sandbox:", StringComparison.Ordinal)) continue;
            if (record.Source.Equals("chat", StringComparison.OrdinalIgnoreCase) ? !showChat : !showLogs) continue;
            string text = chatOnly ? $"{record.Timestamp:HH:mm:ss} {record.Text}" :
                $"{record.Timestamp:HH:mm:ss} {LevelGlyph(record.Level)} {record.Source,-14} {record.Text}";
            control.AppendLine(text);
            if (record.Exception is { Length: > 0 } details) control.AppendLine(details);
        }
        previous = records.Count > 0 ? records[^1] : null;
    }

    internal bool TryExecuteLayoutCommand(string input, out string message, out bool saveRequested)
    {
        string[] parts = input.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? name = parts.ElementAtOrDefault(1);
        saveRequested = false;
        switch (parts.FirstOrDefault())
        {
            case ":windows":
                message = string.Join(" · ", TerminalUiLayoutOptions.WindowNames.Select(n => $"{n}={(Desktop.IsWindowEnabled(n) ? "on" : "off")}"));
                break;
            case ":show": case ":hide":
                bool show = parts[0] == ":show";
                message = Desktop.SetVisible(name ?? "", show) ? GetText($"Window {name}: {(show ? "visible" : "hidden")}.") : GetText($"Unknown window '{name}'. Use :windows.");
                break;
            case ":layout" when name is "save" or "reset":
                if (name == "reset") Desktop.Reset();
                saveRequested = true;
                message = GetText("Window layout saved.");
                break;
            default: message = ""; return false;
        }
        return true;
    }
}
