using static Vega.Contracts.Localization.VegaText;
using System.Text;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Input;
using XenoAtom.Terminal.UI.Text;
using XenoAtom.Terminal.UI.Styling;
using Vega.Contracts.Scenes;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed partial class OperationsDashboardView
{
    internal OperatorDesktop Desktop { get; }
    internal readonly PromptEditor CommandLine = new() { MaxHeight = 1, PromptMarkup = "❯ ",
        Placeholder = GetText("Enter a command…") };
    internal readonly TextBlock Feedback = new() { MaxHeight = 1 };
    private readonly TextBlock live = new(), period = new();
    private readonly Button follow = new(GetText("Auto-scroll")), clear = new(GetText("Clear view"));
    private readonly TextBlock overview = new();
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
    private readonly Button addRoom, addSandbox, addBot;
    private readonly TextBlock columns = new();
    private readonly State<int> rosterRevision = new(0);
    private readonly VStack roomDetails;
    private readonly Button mode;
    private readonly TextBlock roomLabel = new(), worldLabel = new();
    private bool playersOnly;
    private PlayerListRow[] rows = [];
    private SandboxPlayerPresence? pressed;
    private VisibilityLayerSnapshot? pressedRoom;
    private bool activateOnRelease;
    private OperationsSnapshot? latest;
    private OperationsLogRecord? lastLog, lastAll, lastChat;
    private (OperationsLogFilter Filter, bool Chat, bool Logs)? displayedFilter;
    private bool applyingFilter;

    internal OperationsDashboardView(TerminalUiLayoutOptions layout)
    {
        Desktop = new(layout);
        history = new(layout.HistorySamples);
        roomLabel.Text = GetText("+ Room L1");
        worldLabel.Text = GetText("+ World L2");
        addRoom = new Button(roomLabel).Click(() => RoomCreateRequested?.Invoke());
        addSandbox = new Button(worldLabel).Click(() => SandboxCreateRequested?.Invoke());
        addBot = new Button(GetText("+ Bot")).Click(() => BotManagementRequested?.Invoke());
        Desktop.Add("overview", GetText("Server"), new ScrollViewer(overview));
        Desktop.Add("performance", GetText("TPS / CPU"), Charts(
            Chart("TPS", s => s.TicksPerSecond, Color.Rgb(82, 229, 132), 60),
            Chart(GetText("CPU %"), s => s.CpuPercent, Color.Rgb(87, 223, 226), 100)));
        Desktop.Add("memory", GetText("Memory"), Charts(
            Chart(GetText("Working set MiB"), s => s.WorkingSetMiB, Color.Rgb(82, 229, 132)),
            Chart(GetText("GC heap MiB"), s => s.GcHeapMiB, Color.Rgb(87, 223, 226))));
        Desktop.Add("network", GetText("Network"), traffic.View).TopRightText = period.Style(OperatorTheme.Muted);
        var roster = new ScrollViewer(players) { HorizontalScrollEnabled = false };
        mode = new Button(GetText("Worlds")).Click(() => ShowPlayers(!playersOnly));
        var actions = new HStack(mode, addRoom, addSandbox, addBot) { Spacing = 1 };
        var detailsButton = new Button(GetText("Details")).Click(() => ShowDetails(players.SelectedIndex));
        var title = new TextBlock(() => DetailLine(0)).Style(OperatorTheme.Caption);
        roomDetails = new VStack(new Grid()
            .Columns(new ColumnDefinition { Width = GridLength.Star(1) }, new ColumnDefinition { Width = GridLength.Auto })
            .Cell(title, 0, 0).Cell(detailsButton, 0, 1),
            new TextBlock(() => DetailLine(1)) { MaxHeight = 1 }.Style(OperatorTheme.Muted),
            new TextBlock(() => DetailLine(2)) { MaxHeight = 1 });
        Desktop.Add("players", GetText("Worlds / Players"), new DockLayout(new VStack(actions, columns.Style(OperatorTheme.Header)), roster, roomDetails));
        Desktop.Add("modules", GetText("Modules"), new DockLayout(null, new ScrollViewer(modules), moduleNotice));
        Desktop.Add("regions", GetText("Regions"), new ScrollViewer(regions));
        Desktop.Add("moderation", GetText("Moderation"), new ScrollViewer(moderation));
        Desktop.Add("chat", GetText("Chat"), chat);
        consoleTabs = new(logs);
        consoleTabs.Changed += () =>
        {
            CommandLine.IsEnabled = consoleTabs.IsPrimary;
            if (!consoleTabs.IsPrimary) Feedback.Text = GetText("Remote console is read-only.");
            else if (Feedback.Text == GetText("Remote console is read-only.")) Feedback.Text = "";
            if (latest != null && displayedFilter is { } mode) RefreshConsole(latest, mode.Filter);
        };
        follow.Click(() => ToggleFollowRequested?.Invoke());
        clear.Click(() => { (consoleTabs.Active?.Logs ?? LocalLog).Clear(); Feedback.Text = ""; });
        SetFollowing(true);
        var tools = new HStack(logMode, chatMode, follow, clear) { Spacing = 1 };
        Desktop.Add("logs", GetText("Console"), new DockLayout(null, consoleTabs.View,
            new VStack(Feedback, tools, CommandLine))).TopRightText = live.Style(OperatorTheme.Caption);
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

    internal event Action? ToggleFollowRequested;
    private LogControl LocalLog => consoleTabs.IsAll ? consoleTabs.All : logs;

    internal void SetFollowing(bool following)
    {
        if (live.Text == (following ? GetText("● Live") : GetText("Ⅱ Paused"))) return;
        live.Text = following ? GetText("● Live") : GetText("Ⅱ Paused");
        follow.Content = new TextBlock(following ? GetText("Auto-scroll") : GetText("Resume"));
    }

    internal event Action? RoomCreateRequested;
    internal event Action<VisibilityLayerSnapshot>? RoomRemoveRequested;
    internal event Action<PlayerSnapshot, VisibilityLayerSnapshot?, VisibilityLayerSnapshot?>? RoomMoveRequested;
    internal event Action? SandboxCreateRequested;
    internal event Action? BotManagementRequested;
    internal event Action<WorldId, bool>? SandboxStartRequested;
    internal event Action<SandboxStatus>? SandboxDeleteRequested;
    internal event Action<OperationsLogLevel?>? ConsoleLogLevelChanged;
    internal event Action<string>? CommandRequested;
    internal event Action<PlayerSnapshot, bool>? ModerationRequested;
    internal event Action<PlayerSnapshot>? PlayerDetailsRequested;
    internal event Action<SandboxPlayerPresence, WorldId>? PlayerMoveRequested;
    internal void EnableRoomCreation(bool enabled) => addRoom.IsEnabled = enabled;
    internal void EnableSandboxCreation(bool enabled) => addSandbox.IsEnabled = enabled;
    internal void EnableBotManagement(bool enabled) => addBot.IsEnabled = enabled;

    internal void ShowCommandResult(string result)
    {
        using var reader = new StringReader(result);
        while (reader.ReadLine() is { } line)
        {
            logs.AppendLine(line);
            consoleTabs.All.AppendLine(line);
        }
        Feedback.Text = "";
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
            pressedRoom = row.Room;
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
        else if (row.Room is { } room && row.Player is null)
            items = [new MenuItem(GetText("Details"), () => ShowDetails(index)),
                new MenuItem(GetText("Close room"), () => RoomRemoveRequested?.Invoke(room)) { IsEnabled = room.Owner == "Vega.TUI" }];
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
        var origin = pressedRoom;
        pressed = null;
        pressedRoom = null;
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
        if (rows[index].Room is not null || rows[index].Context?.Kind == WorldContextKind.Primary)
        {
            var local = latest.Players.FirstOrDefault(source.Matches);
            if (local != null && (origin != null || rows[index].Room != null))
            {
                if (origin?.Id != rows[index].Room?.Id)
                    RoomMoveRequested?.Invoke(local, origin, rows[index].Room);
                e.Handled = true;
                return;
            }
            if (rows[index].Room != null)
            {
                Feedback.Text = GetText("Move the player to the parent world first.");
                return;
            }
        }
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
        else if (rows[index].Room is not null) ShowDetails(index);
        else if (rows[index].Context is { } world && latest is not null)
        {
            if (!collapsedWorlds.Add(world.Id)) collapsedWorlds.Remove(world.Id);
            UpdatePlayers(latest);
        }
    }

    internal void Update(OperationsSnapshot snapshot, OperationsLogFilter filter)
    {
        latest = snapshot;
        history.Add(snapshot);
        if (Desktop.Visible("overview")) overview.Text = RenderOverview(snapshot);
        if (Desktop.Visible("network"))
        {
            var samples = history.Samples;
            period.Text = $"{history.Duration.TotalSeconds:F0} {GetText("sec")}";
            traffic.SetSamples(samples.Select(s => new NetworkTrafficSample(s.InboundKiBPerSecond, s.OutboundKiBPerSecond,
                s.InboundPacketsPerSecond, s.OutboundPacketsPerSecond)).ToArray());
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
            int width = consoleTabs.View.Bounds.Width;
            follow.IsVisible = width >= 56;
            chatMode.IsVisible = width >= 71;
            clear.IsVisible = width >= 39;
            RefreshConsole(snapshot, filter);
        }
        if (Desktop.Visible("chat") && !chat.HasSelection)
            UpdateFeed(chat, snapshot.Chat, ref lastChat, true, false, chatOnly: true);
    }

    private void RefreshConsole(OperationsSnapshot snapshot, OperationsLogFilter filter)
    {
        if (!consoleTabs.IsPrimary || LocalLog.HasSelection) return;
        var mode = (filter, Chat: chatMode.SelectedIndex == 0, Logs: logMode.SelectedIndex != 0);
        if (displayedFilter != mode)
        {
            logs.Clear();
            consoleTabs.All.Clear();
            lastLog = lastAll = null;
            displayedFilter = mode;
        }
        if (consoleTabs.IsAll) UpdateFeed(consoleTabs.All, snapshot.Logs, ref lastAll, mode.Chat, mode.Logs);
        else UpdateFeed(logs, snapshot.Logs, ref lastLog, mode.Chat, mode.Logs, excludeBackendOutput: true);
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
        int width = players.Bounds.Width;
        if (width <= 0) width = 48;
        bool compact = width < 49;
        roomLabel.Text = compact ? "+ L1" : GetText("+ Room L1");
        worldLabel.Text = compact ? "+ L2" : GetText("+ World L2");
        mode.IsVisible = width >= 38;
        addBot.IsVisible = width >= 21;
        roomDetails.IsVisible = (players.Parent?.Bounds.Height ?? 0) + (roomDetails.IsVisible ? roomDetails.Bounds.Height : 0) >= 8 && width >= 22;
        columns.IsVisible = width >= 22;
        columns.Text = playersOnly ? "  " + GetText("Player") + "  ·  " + GetText("World") :
            "  " + WorldLine(width, GetText("Name"), GetText("Players"), "TPS", GetText("Port"), GetText("MiB"));
        rows = BuildPlayerRows(snapshot, width);
        UpdateRows(players, rows.Select(r => r.Text));
        if (previous != null)
        {
            int index = Array.FindIndex(rows, r => previous.Context is { } w ? r.Context?.Id == w.Id :
                previous.Source is not null ? SameSession(previous.Source, r.Source) :
                previous.Room != null && r.Player == null && r.Room?.Id == previous.Room.Id);
            if (index >= 0 && players.SelectedIndex != index) players.SelectedIndex = index;
        }
        rosterRevision.Value++;
    }

    internal void ShowPlayers(bool only)
    {
        playersOnly = only;
        mode.Content = new TextBlock(only ? GetText("Players") : GetText("Worlds"));
        if (latest != null) UpdatePlayers(latest);
        players.App?.Focus(players);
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

    private static void AppendRecord(LogControl control, OperationsLogRecord record, bool chatOnly)
    {
        var (source, color) = record.Source switch
        {
            "chat" => (GetText("Chat"), Color.Rgb(107, 225, 249)),
            "commands" => (GetText("Command"), Color.Rgb(146, 189, 246)),
            "server" or "runtime" => (GetText("Server"), OperatorTheme.Mint),
            "world" or "sandbox" => (GetText("World"), Color.Rgb(191, 181, 253)),
            "players" => (GetText("Players"), Color.Rgb(175, 232, 126)),
            _ => (record.Source, OperatorTheme.Mint)
        };
        if (record.Level != OperationsLogLevel.Information)
        {
            source = LevelGlyph(record.Level) + " " + source;
            color = record.Level switch
            {
                OperationsLogLevel.Error or OperationsLogLevel.Critical => Color.Rgb(255, 147, 147),
                OperationsLogLevel.Warning => Color.Rgb(255, 202, 104),
                _ => OperatorTheme.Subtle
            };
        }
        string text = chatOnly ? $"{record.Timestamp:HH:mm:ss} {record.Text}" : $"{record.Timestamp:HH:mm:ss} {source,-8} {record.Text}";
        int length = chatOnly || record.Source == "chat" ? text.Length - 9 : source.Length;
        // Styled spans keep arbitrary player text literal, including bracketed chat tags.
        control.AppendLine(text, [new StyledRun(0, 8, Style.None.WithForeground(OperatorTheme.Subtle)),
            new StyledRun(9, length, Style.None.WithForeground(color) | TextStyle.Bold)]);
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
            AppendRecord(control, record, chatOnly);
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
