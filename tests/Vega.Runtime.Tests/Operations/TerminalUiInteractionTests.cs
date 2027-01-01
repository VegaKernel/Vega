using NUnit.Framework;
using XenoAtom.Terminal;
using XenoAtom.Terminal.Backends;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Hosting;
using XenoAtom.Terminal.UI.Styling;
using XenoAtom.Terminal.UI.Testing;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Operations.Logging;
using Vega.TerminalUI;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class TerminalUiInteractionTests
{
    private sealed class ScreenSession : IDisposable
    {
        private readonly TerminalInstance terminal = new(new InMemoryTerminalBackend(new TerminalSize(120, 32)));
        internal readonly TerminalAppDriver Driver;
        internal ScreenSession(Visual root, bool operatorTheme = false)
        {
            Driver = new(new TerminalApp(root, terminal, new TerminalAppOptions { HostKind = TerminalHostKind.Fullscreen }));
            if (operatorTheme) OperatorTheme.Apply(Driver.App.Root);
            Driver.Start();
            Driver.Tick();
        }

        internal (int X, int Y) Find(string text)
        {
            var lines = Driver.Screen.ToString().Split('\n');
            for (int y = 0; y < lines.Length; y++)
            {
                int x = lines[y].IndexOf(text, StringComparison.Ordinal);
                if (x >= 0) return (x, y);
            }
            throw new AssertionException($"Missing '{text}' in {Driver.Screen}");
        }

        internal void Click(string text)
        {
            var (x, y) = Find(text);
            Driver.Click(x + 1, y);
        }

        internal void Mouse(int x, int y, TerminalMouseKind kind)
        {
            Driver.Backend.PushEvent(new TerminalMouseEvent { X = x, Y = y, Kind = kind, Button = TerminalMouseButton.Left });
            Driver.Tick();
        }

        public void Dispose()
        {
            Driver.Dispose();
            Driver.App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            terminal.Dispose();
        }
    }

    private sealed class TestPages : IOperatorPageSource
    {
        public IReadOnlyList<OperatorPage> Pages { get; set; } = [];
    }

    [TestCase("TextBox")]
    [TestCase("TextArea")]
    [TestCase("PromptEditor")]
    [TestCase("LogControl")]
    public void OperatorThemeKeepsSelectedTextReadable(string kind)
    {
        const string sample = "Selection sample";
        Visual editor = kind switch
        {
            "TextBox" => new TextBox(sample),
            "TextArea" => new TextArea(sample),
            "PromptEditor" => new PromptEditor(sample),
            _ => new LogControl()
        };
        if (editor is LogControl log) log.AppendLine(sample);
        using var session = new ScreenSession(editor, operatorTheme: true);
        session.Click(sample);
        var (x, y) = session.Find(sample);
        var normal = CheckTextContrast(session.Driver.Screen[x, y].Style);
        session.Driver.SendKey('a', TerminalModifiers.Ctrl);
        session.Driver.Tick();
        var style = session.Driver.Screen[x, y].Style;
        var selected = CheckTextContrast(style);
        Assert.That(selected, Is.EqualTo(OperatorTheme.Palette.Selection).And.Not.EqualTo(normal));
        Assert.That(style.TextStyle.HasFlag(TextStyle.Bold), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OperatorThemeHighlightsSelectedRowsWithAndWithoutFocus(bool tree)
    {
        const string row = "Selected row";
        Visual items;
        if (tree)
        {
            var nodes = new TreeView { MaxHeight = 5 };
            nodes.Roots.Add(new TreeNode(new TextBlock(row)));
            nodes.Roots.Add(new TreeNode(new TextBlock("Other row")));
            items = nodes;
        }
        else
        {
            var list = new ListBox<string> { MaxHeight = 5 };
            list.Items.Add(row);
            list.Items.Add("Other row");
            items = list;
        }
        using var session = new ScreenSession(new VStack(items, new TextBox("Move focus")), operatorTheme: true);
        session.Click(row);
        var (x, y) = session.Find(row);
        var (nx, ny) = session.Find("Other row");
        var normal = CheckTextContrast(session.Driver.Screen[nx, ny].Style);
        var focused = CheckTextContrast(session.Driver.Screen[x, y].Style);
        Assert.That(focused, Is.EqualTo(OperatorTheme.Palette.Selection).And.Not.EqualTo(normal));
        session.Click("Move focus");
        var unfocused = CheckTextContrast(session.Driver.Screen[x, y].Style);
        Assert.That(unfocused, Is.Not.EqualTo(normal).And.Not.EqualTo(focused));
    }

    private static Color CheckTextContrast(Style style)
    {
        Assert.That(style.TryGetForeground(out Color foreground), Is.True);
        Assert.That(style.TryGetBackground(out Color background), Is.True);
        float a = foreground.GetRelativeLuminance(), b = background.GetRelativeLuminance();
        Assert.That((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05),
            Is.GreaterThanOrEqualTo(4.5), $"Foreground {foreground}, background {background}");
        return background;
    }

    [Test]
    public void ConfigEditorOpensPluginFileRejectsInvalidJsonAndCanSaveOrDiscard()
    {
        var root = Directory.CreateTempSubdirectory("vega-editor-");
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(root.FullName, "plugins", "Translator")).FullName;
            Directory.CreateDirectory(Path.Combine(root.FullName, "plugins", "PluginWithoutConfig"));
            string path = Path.Combine(folder, "languages.json");
            const string initial = "{\"lang\":\"en\"}";
            File.WriteAllText(path, initial);
            File.WriteAllText(Path.Combine(root.FullName, "server.json"), "{}");
            var menu = new MenuBar();
            menu.Items.Add(new MenuItem("Configs").Items(new MenuItem("Edit configurations", () =>
                new ConfigEditorWindow(root.FullName, 120, 32).Show())));
            using var session = new ScreenSession(new DockLayout(menu, new TextBlock("Dashboard"), null));
            session.Click("Configs");
            session.Click("Edit configurations");
            Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("PluginWithoutConfig"));
            session.Click("Translator");
            session.Driver.SendKey(TerminalKey.Right);
            session.Click("languages.json");
            session.Click(initial);
            session.Driver.SendKey('a', TerminalModifiers.Ctrl);
            session.Driver.SendText("{broken");
            session.Click("Save");
            Assert.That(session.Driver.Screen.ToString(), Does.Contain("Invalid JSON"));
            Assert.That(File.ReadAllText(path), Is.EqualTo(initial));
            session.Click("server.json");
            Assert.That(session.Driver.Screen.ToString(), Does.Contain("{broken"));
            session.Click("Cancel edits");
            session.Click(initial);
            session.Driver.SendKey('a', TerminalModifiers.Ctrl);
            session.Driver.SendText("{\"lang\":\"de\"}");
            session.Click("Save");
            Assert.That(File.ReadAllText(path), Is.EqualTo("{\"lang\":\"de\"}"));
            File.WriteAllText(path, "{\"lang\":\"fr\"}");
            session.Click("Save    Cancel");
            Assert.That(session.Driver.Screen.ToString(), Does.Contain("changed on disk"));
            session.Click("Cancel edits");
            session.Click("Close");
            Assert.That(File.ReadAllText(path), Is.EqualTo("{\"lang\":\"fr\"}"));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void DetailsMenuSwitchesLivePagesAndRemovesAnOpenPluginPage()
    {
        string message = "first line\nsecond line";
        var pages = new TestPages { Pages = [
            new("Projectiles", () => "Wooden Arrow", []),
            new("Arena / History", () => message, [new("Check arena", "arena status")])] };
        string? invoked = null;
        var workspace = new OperatorPageWorkspace(pages, _ => { }, (command, _) => invoked = command);
        var menu = new MenuBar();
        menu.Items.Add(workspace.Menu);
        var home = new TextBlock("System dashboard");
        var root = new DockLayout(menu, home, null);
        workspace.Changed += () => root.Content = workspace.View ?? home;
        workspace.Refresh();
        using var session = new ScreenSession(root);
        session.Click("Details");
        session.Click("Projectiles");
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Wooden Arrow"));
        session.Click("Details");
        session.Click("Arena / History");
        session.Click("Check arena");
        Assert.That(invoked, Is.EqualTo("arena status"));
        message = "Round completed";
        workspace.Refresh();
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain(message));
        pages.Pages = [];
        workspace.Refresh();
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("System dashboard"));
        session.Click("Details");
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Arena / History"));
    }

    [Test, NonParallelizable]
    public void ConsoleTabsIsolateLogsAndRetireThePreviousProcessGeneration()
    {
        var primary = InspectionPrimary();
        var arena = InspectionSandbox("arena", "Arena", Guid.NewGuid());
        var dungeon = InspectionSandbox("dungeon", "Dungeon", Guid.NewGuid());
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        dashboard.Desktop.SetVisible("logs", true);
        dashboard.Desktop.SetVisible("players", false);
        OperationsLogRecord Record(long sequence, string source, string text) =>
            new(sequence, DateTimeOffset.UtcNow, OperationsLogLevel.Information, source, text);
        var state = new SequencedSnapshotProvider().Capture() with
        {
            WorldContexts = [primary, arena, dungeon],
            Logs = [Record(1, "fixture", "primary-only"), Record(2, "sandbox:arena", "forwarded-copy")]
        };
        var filter = new OperationsLogFilter(Limit: 2_000);
        dashboard.Update(state, filter);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("primary-only").And.Contain("forwarded-copy"));
        session.Click("Main");
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("primary-only").And.Not.Contain("forwarded-copy"));
        session.Click("Arena");
        Assert.That(dashboard.CommandLine.IsEnabled, Is.False);
        var arenaTarget = dashboard.RequestedConsole(filter, true)!;
        Assert.That(arenaTarget.WorldId, Is.EqualTo(arena.Id));
        Assert.That(dashboard.RequestedConsole(filter, false), Is.Null);
        var arenaLogs = new SandboxInspectionSnapshot(arena.Id, arena.Sandbox!.InstanceId!.Value, WorldInspectionKind.Console,
            Logs: [Record(1, "fixture", "arena-only")]);
        dashboard.UpdateRemoteConsole(arenaTarget, arenaLogs, true);
        dashboard.UpdateRemoteConsole(arenaTarget, arenaLogs with { Logs = arenaLogs.Logs!.Select(r => r with { }).ToArray() }, true);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("arena-only").And.Not.Contain("primary-only"));
        Assert.That(session.Driver.Screen.ToString().Split("arena-only").Length, Is.EqualTo(2));

        dashboard.UpdateRemoteConsole(arenaTarget, arenaLogs with { Logs = [Record(999, "fixture", "arena-new")] }, true);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("arena-only").And.Contain("arena-new"));

        session.Click("Dungeon");
        var dungeonTarget = dashboard.RequestedConsole(filter, true)!;
        dashboard.UpdateRemoteConsole(arenaTarget, arenaLogs, true);
        dashboard.UpdateRemoteConsole(dungeonTarget, new(dungeon.Id, dungeon.Sandbox!.InstanceId!.Value, WorldInspectionKind.Console,
            Logs: [Record(1, "fixture", "dungeon-only")]), true);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("dungeon-only").And.Not.Contain("arena-only"));

        session.Click("Main");
        session.Driver.Tick();
        Assert.That(dashboard.CommandLine.IsEnabled, Is.True);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("primary-only").And.Not.Contain("dungeon-only"));
        session.Click("Arena");
        var restarted = InspectionSandbox("arena", "Arena", Guid.NewGuid());
        dashboard.Update(state with { WorldContexts = [primary, restarted, dungeon] }, filter);
        dashboard.UpdateRemoteConsole(arenaTarget, arenaLogs, true);
        session.Driver.Tick();
        Assert.That(dashboard.RequestedConsole(filter, true)?.InstanceId, Is.EqualTo(restarted.Sandbox!.InstanceId));
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("arena-only"));
        dashboard.Update(state with { WorldContexts = [primary, dungeon] }, filter);
        session.Driver.Tick();
        Assert.That(dashboard.CommandLine.IsEnabled, Is.True);
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Arena"));
    }

    [Test, NonParallelizable]
    public void DetailsWorldSubmenuReadsRemotePageWithoutReadingLocalNativePage()
    {
        int localReads = 0;
        var pages = new TestPages { Pages = [
            new("Projectiles", () => { localReads++; return "PrimaryArrow"; }, []) { InspectionKind = WorldInspectionKind.Projectiles }
        ] };
        WorldId? logs = null;
        var primary = InspectionPrimary();
        var arena = InspectionSandbox("arena", "Arena", Guid.NewGuid());
        var state = new SequencedSnapshotProvider().Capture() with { WorldContexts = [primary, arena] };
        var workspace = new OperatorPageWorkspace(pages, _ => { }, (_, _) => Assert.Fail("Remote command"), w => logs = w);
        var menu = new MenuBar();
        menu.Items.Add(workspace.Menu);
        var home = new TextBlock("Dashboard");
        var root = new DockLayout(menu, home, null);
        workspace.Changed += () => root.Content = workspace.View ?? home;
        workspace.Refresh(state);
        using var session = new ScreenSession(root);
        session.Click("Details");
        session.Click("Arena [arena]");
        session.Click("Projectiles");
        Assert.That(workspace.RemoteTarget?.WorldId, Is.EqualTo(arena.Id));
        Assert.That(localReads, Is.Zero);
        workspace.Refresh(state, new(arena.Id, arena.Sandbox!.InstanceId!.Value, WorldInspectionKind.Projectiles,
            Text: "RemoteArrow"), true);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("RemoteArrow").And.Not.Contain("PrimaryArrow"));
        workspace.Refresh(state with { WorldContexts = [primary] });
        session.Driver.Tick();
        Assert.That(workspace.RemoteTarget, Is.Null);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Dashboard"));
        Assert.That(logs, Is.Null);
    }

    private static WorldContextSnapshot InspectionPrimary() => new(WorldId.Primary, "Main", WorldContextKind.Primary,
        WorldContextSimulationState.Running, [], 0, "", default);

    private static WorldContextSnapshot InspectionSandbox(string id, string label, Guid generation)
    {
        var world = new WorldId(id);
        var descriptor = new SandboxDescriptor(world, label, "template.wld", "arena.wld",
            SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
            SandboxSscMode.Disabled, new HashSet<string>(), 7778, 1, default, "");
        return new(world, label, WorldContextKind.Sandbox, WorldContextSimulationState.Running, [], 0, "", default)
        {
            Sandbox = new(descriptor, SandboxLifecycleState.Ready, null, 123, null, null, null, 0, 0,
                new(0, 0, 0), 0, null, true) { InstanceId = generation }
        };
    }

    [Test]
    public void MenuAcceptsKeyboardAndMouseWhileCommandLineHasFocus()
    {
        int opened = 0;
        var command = new TextBox();
        var bar = new MenuBar();
        foreach (string name in new[] { "Worlds", "Players", "Console", "Settings", "Help" })
            bar.Items.Add(new MenuItem(name).Items(new MenuItem("Runtime settings", () => opened++)));
        using var session = new ScreenSession(new DockLayout(bar, command, null));
        OperatorMenuKeys.Bind(session.Driver.App, bar);
        session.Driver.App.Focus(command);
        session.Driver.SendKey('s', TerminalModifiers.Alt);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Runtime settings"));
        session.Driver.SendKey('r');
        Assert.That(opened, Is.EqualTo(1));
        session.Click("Settings");
        session.Click("Runtime settings");
        Assert.That(opened, Is.EqualTo(2));
    }

    [TestCase(72, 22)]
    [TestCase(120, 32)]
    [NonParallelizable]
    public void DashboardShortcutsRespectModalFocusAndRestoreConsole(int width, int height)
    {
        using var terminal = new TerminalInstance(new InMemoryTerminalBackend(new TerminalSize(width, height)));
        using var lifetime = new CancellationTokenSource();
        var snapshots = new SequencedSnapshotProvider();
        var snapshot = snapshots.Capture() with { WorldContexts = [InspectionPrimary()] };
        using var host = new TerminalUiHost(snapshots, new UnusedOperationsCommands(), new StructuredOperationsLogger([]),
            layoutPath: Path.Combine(TestContext.CurrentContext.WorkDirectory, "test-tui.json"),
            operators: new(null!, null, null!, null!, null, null, () => ".")
            { Rooms = new((_, _) => throw new AssertionException("Unexpected submission"), null!, null!) });
        var screen = new TerminalUiHost.DashboardScreen(host, lifetime, terminal);
        screen.BindControls();
        var driver = new TerminalAppDriver(screen.App);
        driver.Start();
        driver.Tick();
        screen.Refresh(snapshot);
        driver.Tick();
        screen.Refresh(snapshot);
        driver.Tick();
        Assert.That(driver.Screen.ToString(), Does.Contain(":7777").And.Contain("F6").And.Contain("TPS"));
        driver.SendKey(TerminalKey.F2);
        Assert.That(driver.App.FocusedElement, Is.InstanceOf<TextBox>());
        driver.SendText("Parkour");
        Assert.That(driver.Screen.ToString(), Does.Contain("Parkour"));
        driver.SendKey(TerminalKey.Tab); // room source
        driver.SendKey(TerminalKey.Tab); // X, with no stops in the template or file controls
        driver.SendText("125");
        driver.SendKey(TerminalKey.Tab);
        driver.SendText("230");
        Assert.That(driver.Screen.ToString(), Does.Contain("125").And.Contain("230"));
        driver.SendKey(TerminalKey.F7);
        Assert.That(driver.Screen.ToString(), Does.Contain("L1 / New room").And.Contain("Create room").And.Not.Contain("Log filter"));
        driver.SendKey(TerminalKey.Escape);
        driver.SendKey(TerminalKey.F4);
        Assert.That(driver.Screen.ToString(), Does.Contain("Player  ·  World"));
        driver.SendKey(TerminalKey.F6);
        Assert.That(driver.App.FocusedElement, Is.InstanceOf<PromptEditor>());
        driver.SendKey(TerminalKey.F7);
        Assert.That(driver.Screen.ToString(), Does.Contain("Log filter"));
        lifetime.Cancel();
        driver.Dispose();
        driver.App.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Test, NonParallelizable]
    public void RosterGroupsOnlyActualRoomsAndDoesNotCountTheSamePlayerTwice()
    {
        var player = new PlayerSnapshot(new(3), "Guest", false, 100, 100, 20, 20, default, false, 0)
            { SessionId = PlayerSessionId.New() };
        var layer = new VisibilityLayerSnapshot(VisibilityLayerId.New(), WorldId.Primary, "Hidden", "plugin",
            new HashSet<PlayerId> { player.Id }, new HashSet<SceneEntity>());
        var room = layer with { Id = VisibilityLayerId.New(), Name = "Parkour", RoomBounds = new(80, 60, 70, 40), RoomCapacity = 8 };
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop, true);
        dashboard.Update(new SequencedSnapshotProvider().Capture() with
        {
            WorldContexts = [InspectionPrimary()], Players = [player], VisibilityLayers = [layer, room]
        }, new());
        session.Driver.Tick();
        string text = session.Driver.Screen.ToString();
        Assert.That(text, Does.Contain("L1 Parkour").And.Contain("1/8").And.Not.Contain("Hidden"));
        Assert.That(text.Split("Guest").Length, Is.EqualTo(2));
        var (x, y) = session.Find("Guest");
        var (tx, ty) = session.Find("◆ Main");
        bool moved = false;
        dashboard.RoomMoveRequested += (source, from, to) => moved = source == player && from == room && to == null;
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(tx, ty, TerminalMouseKind.Up);
        Assert.That(moved, Is.True);
    }

    [TestCase(80, 22)]
    [TestCase(123, 48)]
    public void DesktopKeepsTheRosterAboveBothNetworkPlotsWhenResized(int width, int height)
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        session.Driver.Resize(width, height);
        dashboard.Update(new SequencedSnapshotProvider().Capture(), new());
        session.Driver.Tick();
        var panels = dashboard.Desktop.Children.OfType<Group>().Where(g => g.IsVisible)
            .ToDictionary(g => ((TextBlock)g.TopLeftText!).Text!);
        Assert.That(panels.Keys, Is.EquivalentTo(new[] { "Console", "Network", "Worlds / Players" }));
        Assert.That(panels["Console"].Bounds.Width, Is.EqualTo(width * 54 / 100));
        Assert.That(panels["Console"].Bounds.Height, Is.EqualTo(height));
        Assert.That(panels["Network"].Bounds.Y, Is.EqualTo(height * 67 / 100));
        Assert.That(panels["Worlds / Players"].Bounds.Y, Is.Zero);
        Assert.That(panels["Worlds / Players"].Bounds.Bottom, Is.EqualTo(panels["Network"].Bounds.Y));
        Assert.That(dashboard.CommandLine.Bounds.Bottom, Is.LessThanOrEqualTo(height));
        Assert.That(session.Find("L2").X, Is.GreaterThan(width / 2));
        Assert.That(session.Find("+ Bot").X, Is.GreaterThan(session.Find("L2").X));
    }

    [Test]
    public void OpeningAndClosingPanelsTilesTheDesktopWithoutOverlap()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        var desktop = dashboard.Desktop;
        var original = desktop.Layout.GetWindow("logs");
        desktop.SetVisible("performance", true);
        session.Driver.Tick();
        AssertTiles(4);
        desktop.SetVisible("performance", false);
        session.Driver.Tick();
        AssertTiles(3);
        Assert.That(desktop.Layout.GetWindow("logs"), Is.EqualTo(original));
        desktop.SetVisible("performance", true);
        session.Driver.Tick();
        desktop.SetVisible("modules", true);
        session.Driver.Tick();
        AssertTiles(5);
        session.Driver.Resize(123, 48);
        session.Driver.Tick();
        AssertTiles(5);

        void AssertTiles(int count)
        {
            var rectangles = desktop.Children.OfType<Group>().Where(group => group.IsVisible)
                .Select(group => new System.Drawing.Rectangle(group.Bounds.X, group.Bounds.Y, group.Bounds.Width, group.Bounds.Height)).ToArray();
            Assert.That(rectangles, Has.Length.EqualTo(count));
            for (int i = 0; i < rectangles.Length; i++)
                for (int j = i + 1; j < rectangles.Length; j++)
                    Assert.That(rectangles[i].IntersectsWith(rectangles[j]), Is.False);
        }
    }

    [TestCase(40, 12)]
    [TestCase(80, 20)]
    public void SmallDesktopOpensTemporaryFullWorkspaceWithoutChangingSavedTiles(int width, int height)
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        session.Driver.Resize(width, height);
        session.Driver.Tick();
        var desktop = dashboard.Desktop;
        foreach (string name in TerminalUiLayoutOptions.WindowNames.Where(name => !desktop.IsWindowEnabled(name)))
        {
            var before = desktop.Layout.Windows.ToArray();
            int count = desktop.Children.OfType<Group>().Count(group => group.IsVisible);
            desktop.SetVisible(name, true);
            session.Driver.Tick();
            if (desktop.Layout.GetWindow(name).Visible) continue;
            Assert.That(desktop.Children.OfType<Group>().Count(group => group.IsVisible), Is.EqualTo(1));
            Assert.That(desktop.Visible(name), Is.True);
            Assert.That(desktop.IsWindowEnabled(name), Is.True);
            Assert.That(desktop.Layout.Windows, Is.EquivalentTo(before));
            desktop.SetVisible(name, false);
            session.Driver.Tick();
            Assert.That(desktop.Children.OfType<Group>().Count(group => group.IsVisible), Is.EqualTo(count));
            Assert.That(desktop.IsWindowEnabled(name), Is.False);
            Assert.That(desktop.Layout.Windows, Is.EquivalentTo(before));
            return;
        }
        Assert.Fail("Opening every panel should eventually require a full-workspace view.");
    }

    [Test]
    public void FrontPanelCoversContentInPreviouslySavedOverlappingLayout()
    {
        var options = TerminalUiLayoutOptions.Default;
        var panels = options.Windows.ToDictionary(p => p.Key, p => p.Value with { Visible = false });
        panels["logs"] = panels["logs"] with { Visible = true };
        panels["modules"] = panels["logs"];
        var desktop = new OperatorDesktop(options with { Windows = panels });
        desktop.Add("logs", "Back", new TextBlock("BACKGROUND_MARKER"));
        desktop.Add("modules", "Front", new TextBlock("front"));
        using var session = new ScreenSession(desktop, operatorTheme: true);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Front").And.Not.Contain("BACKGROUND_MARKER"));
        desktop.SetVisible("modules", false);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("BACKGROUND_MARKER"));
    }

    [Test]
    public void EnterSubmitsACommandWithAFullRoster()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        var snapshot = new SequencedSnapshotProvider().Capture() with
        {
            Players = Enumerable.Range(0, 255).Select(slot =>
                new PlayerSnapshot(new(slot), $"Player {slot:D3}", false, 100, 100, 20, 20, new(0, 0), false, 0)
                    { SessionId = PlayerSessionId.New() }).ToArray()
        };
        dashboard.Update(snapshot, new());
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("255p"));
        string? command = null;
        dashboard.CommandRequested += input => command = input;
        session.Driver.App.Focus(dashboard.CommandLine);
        session.Driver.SendText("sandbox status arena");
        session.Driver.SendKey(TerminalKey.Enter);
        Assert.That(command, Is.EqualTo("sandbox status arena"));
        Assert.That(dashboard.CommandLine.Text, Is.Empty);
    }

    [Test]
    public void DragTitleSwapsPanelsAndDoubleClickRestoresSavedGeometry()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        var start = dashboard.Desktop.Layout.GetWindow("network");
        var target = dashboard.Desktop.Layout.GetWindow("players");
        var (x, y) = session.Find("Network");
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(x, session.Find("Worlds / Players").Y, TerminalMouseKind.Up);
        Assert.That(dashboard.Desktop.Layout.GetWindow("network"), Is.EqualTo(target));
        Assert.That(dashboard.Desktop.Layout.GetWindow("players"), Is.EqualTo(start));
        (x, y) = session.Find("Network");
        session.Driver.DoubleClick(x, y);
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Worlds / Players"));
        (x, y) = session.Find("Network");
        session.Driver.DoubleClick(x, y);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Worlds / Players"));
        Assert.That(dashboard.Desktop.Layout.GetWindow("network"), Is.EqualTo(target));
    }

    [Test]
    public void KeyboardArrangementCanResizeAndCancel()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        session.Driver.App.Focus(dashboard.CommandLine);
        var before = dashboard.Desktop.Layout;
        dashboard.Desktop.ArrangeFocused();
        session.Driver.SendKey(TerminalKey.Left, TerminalModifiers.Shift);
        Assert.That(dashboard.Desktop.Layout.GetWindow("logs").WidthPercent, Is.LessThan(before.GetWindow("logs").WidthPercent));
        session.Driver.SendKey(TerminalKey.Escape);
        Assert.That(dashboard.Desktop.Layout, Is.EqualTo(before));
    }

    [Test]
    public void DoubleClickCyclesAFeedSelector()
    {
        var select = new CyclingSelect<string>(["Chat ON", "Chat OFF"], 0);
        using var session = new ScreenSession(new VStack(select, new TextBox()));
        var (x, y) = session.Find("Chat ON");
        session.Driver.Click(x + 1, y);
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Chat OFF"));
        session.Driver.Click(x + 1, y);
        Assert.That(select.SelectedIndex, Is.EqualTo(1));
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Chat ON"));
    }

    [Test]
    public void NetworkWindowKeepsBothPacketDirectionsVisible()
    {
        var chart = new NetworkTrafficChartView();
        chart.SetSamples([new NetworkTrafficSample(10, 10000)]);
        var (inbound, outbound) = chart.GetBarHeightsForSmoke(0, 4);
        Assert.That(inbound, Is.GreaterThan(0).And.EqualTo(outbound));
        chart.SetSamples([new NetworkTrafficSample(0, 0)]);
        Assert.That(chart.GetBarHeightsForSmoke(0, 4), Is.EqualTo((0, 0)));
    }

    [Test]
    public void NetworkChartUsesSeparateFilledPlotsAndRetainsBurstsOnNarrowScreens()
    {
        var chart = new NetworkTrafficChartView();
        var samples = new NetworkTrafficSample[100];
        samples[1] = new(20, 10000);
        samples[99] = new(0, 20000);
        chart.SetSamples(samples);
        using var session = new ScreenSession(chart.View);
        session.Driver.Resize(41, 8);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("↓ IN").And.Contain("↑ OUT").And.Contain("20k KiB/s").And.Contain("≤ 50k KiB/s"));
        AssertPlots();
        session.Driver.Resize(25, 5);
        session.Driver.Tick();
        AssertPlots();
        chart.SetSamples([new(0, 0)]);
        session.Driver.Tick();
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("#"));

        void AssertPlots()
        {
            var screen = session.Driver.Screen;
            int middle = (screen.Width - 1) / 2;
            int incoming = 0, outgoing = 0;
            for (int y = 1; y < screen.Height; y++)
                for (int x = 0; x < screen.Width; x++)
                {
                    var cell = screen[x, y];
                    if (cell.Text != "#") continue;
                    Assert.That(cell.Style.TryGetBackground(out var background), Is.True);
                    if (x < middle)
                    {
                        Assert.That(background, Is.EqualTo(Color.Rgb(87, 223, 226)));
                        incoming++;
                    }
                    else
                    {
                        Assert.That(x, Is.GreaterThan(middle));
                        Assert.That(background, Is.EqualTo(Color.Rgb(247, 223, 91)));
                        outgoing++;
                    }
                }
            Assert.That(incoming, Is.GreaterThan(0));
            Assert.That(outgoing, Is.GreaterThan(0));
        }
    }

    [Test]
    public void PerformanceWindowFillsTpsColumnsWithBackgroundColorAndLeavesIdleSamplesEmpty()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        dashboard.Desktop.SetVisible("performance", true);
        var provider = new SequencedSnapshotProvider();
        for (int i = 0; i < 3; i++)
        {
            var sample = provider.Capture();
            dashboard.Update(sample with { Server = sample.Server with { OnlinePlayers = i == 2 ? 0 : 1 } }, new());
        }
        session.Driver.Tick();
        var screen = session.Driver.Screen;
        var green = Color.Rgb(82, 229, 132);
        bool Filled(int x, int y) => screen[x, y].Text == "#" &&
            screen[x, y].Style.TryGetBackground(out var background) && background == green;
        var (_, legendY) = session.Find("TPS —");
        Assert.That(Enumerable.Range(1, screen.Width - 2).Any(x =>
            Filled(x - 1, legendY + 1) && Filled(x, legendY + 1) && Filled(x, legendY + 2) &&
            !Filled(x + 1, legendY + 2)), Is.True);
    }

    [TestCase("Reload", "reload")]
    [TestCase("Unload", "unload")]
    public void ModuleContextActionTargetsTheRightClickedPlugin(string action, string verb)
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        dashboard.Desktop.SetVisible("modules", true);
        var state = new SequencedSnapshotProvider().Capture();
        var plugin = new ModuleOperationsSnapshot("Test Plugin", "1", ModuleLoadState.Loaded, [], TimeSpan.Zero) { IsHotReloadable = true };
        dashboard.Update(state with { Modules = [plugin with { Name = "BuiltIn", IsHotReloadable = false }, plugin],
            ModuleDirectory = state.ModuleDirectory with { IsHotReloadEnabled = true } }, new());
        session.Driver.Tick();
        string? command = null;
        dashboard.CommandRequested += text => command = text;
        foreach (var target in new[] { "BuiltIn", plugin.Name })
        {
            var (x, y) = session.Find(target);
            session.Driver.Click(x + 1, y, TerminalMouseButton.Right);
            session.Click(action);
            if (target == "BuiltIn")
            {
                Assert.That(command, Is.Null);
                session.Driver.SendKey(TerminalKey.Escape);
            }
        }
        Assert.That(command, Is.EqualTo($"plugin {verb} \"Test Plugin\""));
    }

    [Test]
    public void PlayerWindowFollowsOnlyTheSessionOpenedByTheOperator()
    {
        var player = new PlayerSnapshot(new(2), "Alice", false, 50, 100, 20, 20, new(10, 20), false, 0)
            { SessionId = PlayerSessionId.New() };
        var updated = player with { Life = 75 };
        Assert.That(PlayerDetailsWindow.FindSession(player, [updated]), Is.SameAs(updated));
        Assert.That(PlayerDetailsWindow.FindSession(player, [player with { SessionId = PlayerSessionId.New() }]), Is.Null);
        Assert.That(PlayerDetailsWindow.FindSession(player with { SessionId = null }, [player with { SessionId = null }]), Is.Null);
    }

    [TestCase("Start", false)]
    [TestCase("Restart", true)]
    [TestCase("Delete", false)]
    [NonParallelizable]
    public void WorldMenuRequestsSandboxLifecycleDirectly(string action, bool restart)
    {
        var id = new WorldId("arena");
        var descriptor = new SandboxDescriptor(id, "Arena", "template.wld", "arena.wld",
            SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null,
            SandboxSscMode.Disabled, new HashSet<string>(), 7778, 1, default, "");
        var world = new WorldContextSnapshot(id, "Arena", WorldContextKind.Sandbox,
            WorldContextSimulationState.Running, [], 0, "", default)
        {
            Sandbox = new(descriptor, SandboxLifecycleState.Ready, null, 123, null, null, null,
                0, 0, new(0, 0, 0), 0, null, true)
        };
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        var requests = new List<(WorldId, bool)>();
        SandboxStatus? deleteRequested = null;
        dashboard.SandboxStartRequested += (worldId, isRestart) => requests.Add((worldId, isRestart));
        dashboard.SandboxDeleteRequested += status => deleteRequested = status;
        dashboard.CommandRequested += command => Assert.Fail($"Unexpected command: {command}");
        using var session = new ScreenSession(dashboard.Desktop);
        dashboard.Update(new SequencedSnapshotProvider().Capture() with { WorldContexts = [world] }, new());
        session.Driver.Tick();

        var (x, y) = session.Find("Arena");
        session.Driver.Click(x + 1, y, TerminalMouseButton.Right);
        session.Click(action);
        if (action == "Delete")
        {
            Assert.That(deleteRequested, Is.EqualTo(world.Sandbox));
            Assert.That(requests, Is.Empty);
        }
        else Assert.That(requests, Is.EqualTo(new[] { (id, restart) }));
    }

    [Test, NonParallelizable]
    public void DragRemotePlayerToOtherSandboxAndPrimaryUsesExactWorldSession()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        var primary = new WorldContextSnapshot(WorldId.Primary, "Main", WorldContextKind.Primary,
            WorldContextSimulationState.Running, [], 0, "", default);
        var id = new WorldId("arena");
        var alice = new SandboxPlayerPresence(id, new(8), PlayerSessionId.New(), "RemoteAlice");
        var local = new PlayerSnapshot(new(8), "LocalAlice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { SessionId = PlayerSessionId.New() };
        WorldContextSnapshot Context(WorldId world, string name, SandboxPlayerPresence[] roster) =>
            primary with { Id = world, DisplayName = name, Kind = WorldContextKind.Sandbox,
                Sandbox = new(new(world, name, "template.wld", "arena.wld", SandboxPersistenceMode.Persistent,
                    8, new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>(), 7778, 1, default, ""),
                    SandboxLifecycleState.Ready, null, 123, null, null, null, roster.Length, 60, new(0, 0, 0), 0, null, true)
                { Players = roster } };
        var arena = Context(id, "Arena", [alice]);
        var second = Context(new("second"), "Second", []);
        var state = new SequencedSnapshotProvider().Capture() with
            { Players = [local], WorldContexts = [primary, arena, second], CanMovePlayersBetweenWorlds = true };
        var requests = new List<(SandboxPlayerPresence, WorldId)>();
        dashboard.PlayerMoveRequested += (p, w) => requests.Add((p, w));
        dashboard.PlayerDetailsRequested += _ => Assert.Fail("Remote player must not open local details.");
        dashboard.ModerationRequested += (_, _) => Assert.Fail("Remote player must not use local moderation.");
        dashboard.Update(state, new());
        session.Driver.Tick();
        var (x, y) = session.Find("RemoteAlice");
        var (tx, ty) = session.Find("Second");
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(tx, ty, TerminalMouseKind.Up);
        var (px, py) = session.Find("◆ Main");
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(px, py, TerminalMouseKind.Up);
        Assert.That(requests, Is.EqualTo(new[] { (alice, second.Id), (alice, WorldId.Primary) }));
        session.Mouse(x, y, TerminalMouseKind.Down);
        dashboard.Update(state with { WorldContexts = [primary, Context(id, "Arena", [alice with { SessionId = PlayerSessionId.New() }]), second] }, new());
        session.Driver.Tick();
        session.Mouse(px, py, TerminalMouseKind.Up);
        Assert.That(requests, Has.Count.EqualTo(2));
    }

    [Test, NonParallelizable]
    public void DragKeepsThePressedSessionUntilReleaseEvenWhenRowsChange()
    {
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        using var session = new ScreenSession(dashboard.Desktop);
        var arena = new WorldId("arena");
        var alice = new PlayerSnapshot(new(8), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
            { SessionId = PlayerSessionId.New() };
        var bob = alice with { Id = new(9), Name = "Bob", SessionId = PlayerSessionId.New() };
        var primary = new WorldContextSnapshot(WorldId.Primary, "Main", WorldContextKind.Primary,
            WorldContextSimulationState.Running, [], 0, "", default);
        var target = primary with { Id = arena, DisplayName = "Arena", Kind = WorldContextKind.Sandbox };
        var state = new SequencedSnapshotProvider().Capture() with
            { Players = [alice, bob], WorldContexts = [primary, target], CanMovePlayersBetweenWorlds = true };
        var moves = new List<(SandboxPlayerPresence, WorldId)>();
        dashboard.PlayerMoveRequested += (player, world) => moves.Add((player, world));
        dashboard.Update(state, new());
        session.Driver.Tick();
        var (x, y) = session.Find("Alice");
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(x, y + 1, TerminalMouseKind.Move);
        dashboard.Update(state with { Players = [bob, alice with { Name = "Zed" }] }, new());
        session.Driver.Tick();
        session.Mouse(x, y + 2, TerminalMouseKind.Up);
        Assert.That(moves, Is.EqualTo(new[] { (new SandboxPlayerPresence(alice.WorldId, alice.Id, alice.SessionId!.Value, alice.Name), arena) }));

        session.Mouse(x, y + 1, TerminalMouseKind.Down);
        dashboard.Update(state with { Players = [bob, alice with { SessionId = PlayerSessionId.New() }] }, new());
        session.Mouse(x, y + 2, TerminalMouseKind.Up);
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(0, y + 2, TerminalMouseKind.Up);
        Assert.That(moves, Has.Count.EqualTo(1));

        dashboard.Update(state with { CanMovePlayersBetweenWorlds = false,
            WorldContexts = [primary, target with { SimulationState = WorldContextSimulationState.Stopped }] }, new());
        session.Mouse(x, y, TerminalMouseKind.Down);
        session.Mouse(x, y + 2, TerminalMouseKind.Up);
        Assert.That(dashboard.Feedback.Text, Does.Contain("Start sandbox 'arena'"));
        Assert.That(moves, Has.Count.EqualTo(1));
    }

    [TestCase(false, "Arena.wld", "Other.trschem")]
    [TestCase(true, "Arena.trschem", "Other.wld")]
    public void SandboxFilePickerListsTheRequestedFileType(bool schematic, string name, string other)
    {
        DirectoryInfo worlds = Directory.CreateTempSubdirectory();
        string file = Path.Combine(worlds.FullName, name);
        string otherFile = Path.Combine(worlds.FullName, other);
        try
        {
            File.WriteAllBytes(file, []);
            File.WriteAllBytes(otherFile, []);
            string? selected = null;
            var browse = new Button("Browse").Click(() =>
                new WorldFilePicker(worlds.FullName, null, path => selected = path, schematic).Show());
            using var session = new ScreenSession(browse);
            session.Click("Browse");
            Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain(other));
            session.Click(name);
            session.Click("Open");
            Assert.That(selected, Is.EqualTo(file));
        }
        finally
        {
            File.Delete(file);
            File.Delete(otherFile);
            worlds.Delete();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void SandboxDialogSubmitsTheDisplayedFieldsToTheSupervisor(bool fromSchematic)
    {
        var submitted = new TaskCompletionSource<Vega.Contracts.Sandboxes.SandboxCreateRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        dashboard.SandboxCreateRequested += () => new SandboxCreateWindow((request, _) =>
        {
            submitted.TrySetResult(request);
            return ValueTask.FromResult(new Vega.Contracts.Sandboxes.SandboxOperationResult(Vega.Contracts.Sandboxes.SandboxOperationStatus.Applied));
        }, CancellationToken.None, TestContext.CurrentContext.WorkDirectory).Show();
        using var session = new ScreenSession(dashboard.Desktop);
        session.Click("+ World L2");
        void Create()
        {
            var (x, y) = session.Find("Cancel");
            var line = session.Driver.Screen.ToString().Split('\n')[y];
            session.Driver.Click(line.IndexOf("Create", StringComparison.Ordinal) + 1, y);
        }
        Create();
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Enter a world ID"));
        void Fill(string label, string value)
        {
            var (x, y) = session.Find(label);
            session.Driver.Click(x + 26, y);
            session.Driver.SendText(value);
        }
        Fill("World ID", "arena");
        Fill("Display name", "Test Arena");
        if (fromSchematic)
        {
            session.Click("World file");
            session.Click("Schematic");
            Fill("Schematic file", "schematics/my arena.trschem");
        }
        else Fill("Source .wld", "worlds/my source.wld");
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Port (optional)"));
        Create();
        Assert.That(submitted.Task.Wait(TimeSpan.FromSeconds(3)), Is.True, session.Driver.Screen.ToString());
        var request = submitted.Task.Result;
        Assert.That((request.WorldId, request.DisplayName, request.SourceWorldPath, request.PlayerCapacity, request.ListenerPort),
            Is.EqualTo(("arena", "Test Arena", fromSchematic ? null : "worlds/my source.wld", 8, (int?)null)));
        Assert.That(request.Schematic, Is.EqualTo(fromSchematic
            ? new Vega.Contracts.Sandboxes.SandboxSchematicBootstrap("schematics/my arena.trschem", 100, 100) : null));
    }

    [Test]
    [NonParallelizable]
    public void BotWindowCreatesFollowsAndRemovesTheExactActor()
    {
        var service = new BotWindowFixture();
        var player = new PlayerSnapshot(new(5), "Alice", false, 100, 100, 20, 20, new(100, 100), false, 0)
            { SessionId = PlayerSessionId.New(), WorldId = WorldId.Primary };
        var snapshot = new SequencedSnapshotProvider().Capture() with { Players = [player] };
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        dashboard.BotManagementRequested += () =>
        {
            var window = new BotManagementWindow(service, CancellationToken.None);
            window.Show();
            window.Update(snapshot);
        };
        using var session = new ScreenSession(dashboard.Desktop);
        session.Click("+ Bot");
        void WaitFor(string text)
        {
            Assert.That(SpinWait.SpinUntil(() => { session.Driver.Tick(); return session.Driver.Screen.ToString().Contains(text, StringComparison.Ordinal); },
                TimeSpan.FromSeconds(5)), Is.True, session.Driver.Screen.ToString());
        }
        WaitFor("Bot list refreshed.");
        session.Click("Create");
        WaitFor("Bot created.");
        Assert.That(service.LastName, Is.EqualTo("Bot"));
        Assert.That(service.LastPosition, Is.Null, "Blank position means world spawn.");
        var (_, row) = session.Find("Create");
        var line = session.Driver.Screen.ToString().Split('\n')[row];
        session.Driver.Click(line.IndexOf("Follow", StringComparison.Ordinal) + 1, row);
        WaitFor("Bot action applied.");
        Assert.That(service.LastFollow?.SessionId, Is.EqualTo(player.SessionId));
        Assert.That(service.LastFound, Is.EqualTo(service.Bot.Id));
        session.Click("Duel player");
        Assert.That(SpinWait.SpinUntil(() => { session.Driver.Tick(); return service.LastDuelPlayer is not null; }, TimeSpan.FromSeconds(5)), Is.True, session.Driver.Screen.ToString());
        WaitFor("Bot action applied.");
        Assert.That(service.LastDuelPlayer?.SessionId, Is.EqualTo(player.SessionId));
        Assert.That(service.LastDuelWeapon, Is.EqualTo(BotWeaponPolicy.Automatic));
        session.Click("Remove");
        WaitFor("No bots");
        Assert.That(service.Bot.IsRetired, Is.True);
    }

    private sealed class BotWindowFixture : IWorldBotService
    {
        public WorldId World => WorldId.Primary;
        public string? LastName { get; private set; }
        public PlayerPosition? LastPosition { get; private set; }
        public PlayerSnapshot? LastFollow { get; private set; }
        public PlayerSnapshot? LastDuelPlayer { get; private set; }
        public BotWeaponPolicy LastDuelWeapon { get; private set; }
        public Guid LastFound { get; private set; }
        public FixtureBot Bot { get; }
        public BotWindowFixture() => Bot = new FixtureBot(this);
        public ValueTask<IWorldBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default)
        { LastName = name; LastPosition = position; return ValueTask.FromResult<IWorldBot?>(Bot); }
        public ValueTask<IReadOnlyList<WorldBotSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<WorldBotSnapshot>>(LastName is null || Bot.IsRetired ? [] : [new(Bot.Id, World, 1, LastName, new(100, 100), false)]);
        public ValueTask<IWorldBot?> FindAsync(Guid id, CancellationToken cancellationToken = default)
        { LastFound = id; return ValueTask.FromResult<IWorldBot?>(id == Bot.Id && !Bot.IsRetired ? Bot : null); }
        public sealed class FixtureBot(BotWindowFixture owner) : IWorldBot
        {
            public Guid Id { get; } = Guid.NewGuid();
            public bool IsRetired { get; private set; }
            public void Dispose() => IsRetired = true;
            public ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<WorldBotSnapshot?>(null);
            public ValueTask<bool> MoveAsync(PlayerPosition position, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
            public ValueTask<bool> FollowAsync(PlayerSnapshot player, CancellationToken cancellationToken = default)
            { owner.LastFollow = player; return ValueTask.FromResult(true); }
            public ValueTask<bool> ConfigureAsync(WorldBotMode mode, PlayerSnapshot? target = null, BotMiningArea? area = null, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<BotInventoryItem>>([]);
        public ValueTask<bool> DuelAsync(Guid opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> DuelPlayerAsync(PlayerSnapshot opponent, BotWeaponPolicy weapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default)
            { owner.LastDuelPlayer = opponent; owner.LastDuelWeapon = weapon; return ValueTask.FromResult(!IsRetired); }
        public ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default) => ValueTask.FromResult(!IsRetired);
        public ValueTask<bool> StopAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        }
    }

    [Test]
    [NonParallelizable]
    public void RoomAndWorldDialogsUseSeparateSourcesAndSubmitOnlyTheIntendedAction()
    {
        var submitted = new TaskCompletionSource<OperatorRoomRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dashboard = new OperationsDashboardView(TerminalUiLayoutOptions.Default);
        dashboard.RoomCreateRequested += () => new RoomCreateWindow("MiniGames", (request, _) =>
        {
            submitted.TrySetResult(request);
            return ValueTask.FromResult("Created");
        }, default).Show();
        dashboard.SandboxCreateRequested += () => new SandboxCreateWindow((_, _) =>
            throw new AssertionException("No world submission expected"), default, TestContext.CurrentContext.WorkDirectory).Show();
        using var session = new ScreenSession(dashboard.Desktop, true);
        session.Click("+ Room L1");
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("MiniGames").And.Not.Contain("SSC"));
        session.Click("Existing area");
        session.Click("Schematic");
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("Schematic file").And.Not.Contain("Generate world"));
        session.Click("Schematic file");
        var (px, py) = session.Find("Room source");
        session.Driver.Click(px + 27, py);
        session.Click("Existing area");
        var (x, y) = session.Find("Room name");
        session.Driver.Click(x + 26, y);
        session.Driver.SendText("Training");
        var (left, top) = session.Find("Tile origin");
        session.Driver.Click(left + 29, top);
        session.Driver.SendText("125");
        session.Driver.Click(left + 41, top);
        session.Driver.SendText("230");
        session.Click("Create room");
        Assert.That(submitted.Task.Wait(TimeSpan.FromSeconds(3)), Is.True, session.Driver.Screen.ToString());
        Assert.That(submitted.Task.Result, Is.EqualTo(new OperatorRoomRequest("Training", new(125, 230, 80, 40), 8)));
        session.Driver.SendKey(TerminalKey.Escape);
        session.Click("+ World L2");
        session.Click("World file");
        session.Click("Generate world");
        Assert.That(session.Driver.Screen.ToString(), Does.Contain("World size").And.Contain("Difficulty").And.Contain("Seed"));
        Assert.That(session.Driver.Screen.ToString(), Does.Not.Contain("Source .wld"));
    }

    [Test]
    public void HiddenDashboardSkipsSnapshotsAndSamplesAgainOnRestore()
    {
        var provider = new SequencedSnapshotProvider();
        var backend = new InMemoryTerminalBackend(new TerminalSize(120, 32));
        using var terminal = new TerminalInstance(backend);
        using var ambient = Terminal.UseInstance(terminal);
        var directory = Directory.CreateTempSubdirectory("vega-hidden-dashboard-");
        try
        {
            using var host = new TerminalUiHost(provider, new UnusedOperationsCommands(),
                new StructuredOperationsLogger([]), layoutPath: Path.Combine(directory.FullName, "layout.json"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var samples = new List<int>();
            bool Visible()
            {
                samples.Add(provider.CaptureCount);
                if (samples.Count == 8) stop.Cancel();
                return samples.Count is 4 or 6;
            }

            host.RunScreen(Visible, stop.Token);

            // Each entry is the actual provider count before the next dashboard timer tick.
            // Both restores must refresh even if the empty-dashboard idle deadline has not passed.
            Assert.That(samples, Is.EqualTo(new[] { 0, 0, 0, 0, 1, 1, 2, 2 }));
            Assert.That(backend.GetOutText(), Does.Contain("log 2"));
        }
        finally { directory.Delete(true); }
    }

    [Test]
    public void PauseFreezesOnlyLogsWhileTelemetryKeepsRefreshing()
    {
        var provider = new SequencedSnapshotProvider();
        var viewModel = new OperationsDashboardViewModel(provider, new UnusedOperationsCommands());

        OperationsSnapshot first = viewModel.Refresh();
        viewModel.SetFollowing(false);
        OperationsSnapshot second = viewModel.Refresh();

        Assert.Multiple(() =>
        {
            Assert.That(provider.CaptureCount, Is.EqualTo(2));
            Assert.That(first.Server.TicksPerSecond, Is.EqualTo(59));
            Assert.That(second.Server.TicksPerSecond, Is.EqualTo(58));
            Assert.That(second.Logs.Select(static record => record.Text), Is.EqualTo(new[] { "log 1" }));
            Assert.That(viewModel.IsFollowing, Is.False);
        });
    }

    [Test]
    public void CapturedSnapshotDoesNotMutateDisplayedStateUntilUiAppliesIt()
    {
        var provider = new SequencedSnapshotProvider();
        var viewModel = new OperationsDashboardViewModel(provider, new UnusedOperationsCommands());

        OperationsSnapshot first = viewModel.Refresh();
        OperationsSnapshot captured = viewModel.Capture();
        captured = captured with { Server = captured.Server with { OnlinePlayers = 1 } };

        Assert.Multiple(() =>
        {
            Assert.That(provider.CaptureCount, Is.EqualTo(2));
            Assert.That(viewModel.Render(), Does.Contain($"PLAYERS {first.Server.OnlinePlayers}/16  TPS=—{Environment.NewLine}"));
        });

        OperationsSnapshot applied = viewModel.Apply(captured);

        Assert.That(applied.Server.TicksPerSecond, Is.EqualTo(58));
        Assert.That(viewModel.Render(), Does.Contain($"TPS={applied.Server.TicksPerSecond:F1} avg1m="));
    }

    [TestCase(71, 22, false)]
    [TestCase(72, 21, false)]
    [TestCase(72, 22, true)]
    [TestCase(160, 50, true)]
    public void DashboardRequiresUsableTerminalSize(int width, int height, bool expected)
    {
        Assert.That(TerminalUiHost.IsTerminalSizeUsable(width, height), Is.EqualTo(expected));
    }

    [Test]
    public void DirectLogControlsReuseTheViewModelFilterState()
    {
        var viewModel = new OperationsDashboardViewModel(
            new SequencedSnapshotProvider(),
            new UnusedOperationsCommands());

        viewModel.SetLogFilter(OperationsLogLevel.Warning, " network ", " peer ");

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.LogFilter.MinimumLevel, Is.EqualTo(OperationsLogLevel.Warning));
            Assert.That(viewModel.LogFilter.Source, Is.EqualTo("network"));
            Assert.That(viewModel.LogFilter.Text, Is.EqualTo("peer"));
            Assert.That(viewModel.ToggleFollowing(), Is.False);
        });

        viewModel.ClearLogFilters();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.LogFilter.MinimumLevel, Is.Null);
            Assert.That(viewModel.LogFilter.Source, Is.Null);
            Assert.That(viewModel.LogFilter.Text, Is.Null);
            Assert.That(viewModel.LogFilter.Limit, Is.EqualTo(2_000));
        });
    }

    private sealed class SequencedSnapshotProvider : IOperationsSnapshotProvider
    {
        public int CaptureCount { get; private set; }

        public OperationsSnapshot Capture(
            OperationsLogFilter? logFilter = null,
            OperationsSnapshotExposure exposure = OperationsSnapshotExposure.Redacted)
        {
            CaptureCount++;
            DateTimeOffset sampledAt = DateTimeOffset.UtcNow.AddSeconds(CaptureCount);
            double tps = 60 - CaptureCount;
            var server = new ServerDashboardSnapshot(
                "Vega",
                "1.0",
                sampledAt - TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1),
                RuntimeLifecycleStage.NetworkReady,
                "World",
                true,
                true,
                0,
                16,
                7777,
                tps,
                Array.Empty<string>())
            {
                TickRate = new TickRateStatisticsSnapshot(
                    tps,
                    tps,
                    tps,
                    sampledAt,
                    tps,
                    sampledAt,
                    CaptureCount)
            };

            return new OperationsSnapshot(
                server,
                Array.Empty<PlayerSnapshot>(),
                Array.Empty<ModuleOperationsSnapshot>(),
                [new OperationsLogRecord(
                    CaptureCount,
                    sampledAt,
                    OperationsLogLevel.Information,
                    "test",
                    $"log {CaptureCount}")],
                new RuntimeMetricsSnapshot(
                    new HostMetricsSnapshot(0, 0, TimeSpan.Zero, "test", 1, "test"),
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    1,
                    1,
                    sampledAt),
                new NetworkMetricsSnapshot(0, 0, 0, 0, sampledAt));
        }
    }

    private sealed class UnusedOperationsCommands : IOperationsCommandService
    {
        public ValueTask<OperationsActionResult> ExecuteAsync(
            string commandText,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
