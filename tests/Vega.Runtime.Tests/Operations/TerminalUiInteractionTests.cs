using NUnit.Framework;
using Terminal.Gui.Input;
using Terminal.Gui.Views;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Worlds;
using Vega.TerminalUI;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class TerminalUiInteractionTests
{
    // The live Terraria bootstrap exposes its embedded libraries before Terminal.Gui
    // scans configuration attributes. The test host skips that bootstrap.
    [OneTimeSetUp]
    public void ResolveEmbeddedLibraries() => System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += ResolveEmbedded;

    [OneTimeTearDown]
    public void StopResolvingEmbeddedLibraries() => System.Runtime.Loader.AssemblyLoadContext.Default.Resolving -= ResolveEmbedded;

    private static System.Reflection.Assembly? ResolveEmbedded(System.Runtime.Loader.AssemblyLoadContext context, System.Reflection.AssemblyName name)
    {
        var runtime = typeof(global::Terraria.Main).Assembly;
        string? resource = runtime.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith("." + name.Name + ".dll", StringComparison.OrdinalIgnoreCase));
        if (resource is null) return null;
        using var stream = runtime.GetManifestResourceStream(resource)!;
        return context.LoadFromStream(stream);
    }

    [Test]
    [NonParallelizable]
    public void OperatorCanNavigateMenusAfterStartupWithConsoleFocused()
    {
        using var app = Terminal.Gui.App.Application.Create().Init(Terminal.Gui.Drivers.DriverRegistry.Names.ANSI);
        app.Driver!.SetScreenSize(100, 30);
        using var window = new Window();
        var desktop = new Terminal.Gui.ViewBase.View { Y = 1, CanFocus = true };
        using var dashboard = new OperationsDashboardView(desktop, TerminalUiLayoutOptions.Default);
        var input = new TextField();
        var commandBar = new FrameView();
        commandBar.Add(input);
        dashboard.AttachConsoleControls(commandBar, new Label());
        int settingsOpened = 0;
        var menu = TerminalUiHost.CreateMenuBar(dashboard, () => { }, () => settingsOpened++, null,
            () => { }, () => { }, () => { }, () => { }, () => { });
        menu.Visible = false;
        window.Add(menu, desktop);
        var session = app.Begin(window)!;
        try
        {
            menu.Visible = true;
            app.LayoutAndDraw();
            input.SetFocus();
            app.Keyboard.RaiseKeyDownEvent(Key.S.WithAlt);
            app.LayoutAndDraw();
            Assert.That(menu.IsOpen(), Is.True, "Alt+S");
            app.Keyboard.RaiseKeyDownEvent(Key.R);
            Assert.That(settingsOpened, Is.EqualTo(1));
            app.Keyboard.RaiseKeyDownEvent(Key.F10);
            Assert.That(menu.IsOpen(), Is.True, "F10");
            app.Keyboard.RaiseKeyDownEvent(Key.Esc);
            Assert.That(menu.IsOpen(), Is.False);
            app.Keyboard.RaiseKeyDownEvent(Key.E.WithAlt);
            app.Keyboard.RaiseKeyDownEvent(Key.P);
            Assert.That(desktop.SubViews.Single(v => v.Title.Contains("Worlds / Players")).HasFocus, Is.True);
            app.Keyboard.RaiseKeyDownEvent(Key.E.WithAlt);
            app.Keyboard.RaiseKeyDownEvent(Key.P);
            Assert.That(desktop.SubViews.Single(v => v.Title.Contains("Worlds / Players")).Visible, Is.True);
            app.LayoutAndDraw();
            var viewEntry = menu.SubViews.Single(v => v.Title.Contains("View"));
            var hit = viewEntry.FrameToScreen().Location + new System.Drawing.Size(1, 0);
            app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = hit, Flags = MouseFlags.LeftButtonPressed });
            app.Mouse.RaiseMouseEvent(new Mouse { ScreenPosition = hit, Flags = MouseFlags.LeftButtonReleased });
            Assert.That(menu.IsOpen(), Is.True, "mouse click on View");
            app.Keyboard.RaiseKeyDownEvent(Key.U);
            Assert.That(desktop.SubViews.Single(v => v.Title.Contains("Modules")).Visible, Is.True);
        }
        finally { app.End(session); }
    }

    [Test, Platform("Win")]
    public void WindowsOperatorConsoleUsesDriverWithNativeMouseInput() =>
        Assert.That(TerminalUiHost.ProductionDriver, Is.EqualTo(Terminal.Gui.Drivers.DriverRegistry.Names.WINDOWS));

    [Test]
    [NonParallelizable]
    public void DefaultDesktopKeepsConsoleAndFixedHeightNetworkAtDifferentSizes()
    {
        using var app = Terminal.Gui.App.Application.Create().Init(Terminal.Gui.Drivers.DriverRegistry.Names.ANSI);
        app.Driver!.SetScreenSize(140, 55);
        Theme.Apply();
        using var window = new Terminal.Gui.Views.Window();
        var desktop = new Terminal.Gui.ViewBase.View { CanFocus = true };
        window.Add(desktop);
        using var dashboard = new OperationsDashboardView(desktop, TerminalUiLayoutOptions.Default);
        var command = new Terminal.Gui.Views.FrameView { Y = Terminal.Gui.ViewBase.Pos.AnchorEnd(3), Height = 3 };
        dashboard.AttachConsoleControls(command, new Terminal.Gui.Views.Label());
        var session = app.Begin(window)!;
        try
        {
            foreach (var (width, height) in new[] { (80, 22), (123, 48) })
            {
                desktop.Width = width;
                desktop.Height = height;
                app.LayoutAndDraw();
                var panels = desktop.SubViews.Where(view => view.Visible)
                    .ToDictionary(view => view.Title.TrimStart('\u25b6', ' '));
                Assert.That(panels.Keys, Is.EquivalentTo(new[] { "Console", "Network", "Worlds / Players" }));
                int split = width * 64 / 100;
                Assert.That(panels["Console"].Frame, Is.EqualTo(new System.Drawing.Rectangle(0, 0, split, height)));
                Assert.That(panels["Network"].Frame, Is.EqualTo(new System.Drawing.Rectangle(split, 0, width - split, 8)));
                Assert.That(panels["Worlds / Players"].Frame, Is.EqualTo(new System.Drawing.Rectangle(split, 8, width - split, height - 8)));
                Assert.That(command.SuperView, Is.SameAs(panels["Console"]));
                Assert.That(command.Frame.Bottom, Is.EqualTo(panels["Console"].Viewport.Height));
                Assert.That(dashboard.CaptureLayout().GetWindow(TerminalUiLayoutOptions.Network).HeightRows, Is.EqualTo(8));
                Assert.That(dashboard.CaptureLayout().GetWindow(TerminalUiLayoutOptions.Players).YRows, Is.EqualTo(8));
            }
            var baseScheme = command.SuperView!.SubViews.OfType<CyclingDropDownList>().First().GetScheme();
            Assert.That(baseScheme.Normal.Background, Is.EqualTo(new Terminal.Gui.Drawing.Color("#020806")));
            Assert.That(baseScheme.Normal.Foreground, Is.EqualTo(new Terminal.Gui.Drawing.Color("#B7EFC8")));
        }
        finally { app.End(session); }
    }

    [Test]
    public void NetworkWindowKeepsBothPacketDirectionsVisible()
    {
        using var chart = new NetworkTrafficChartView();
        chart.SetSamples([new NetworkTrafficSample(10, 10000)]);
        var (inbound, outbound) = chart.GetBarHeightsForSmoke(0, 4);
        Assert.That(inbound, Is.GreaterThan(0).And.EqualTo(outbound));
        chart.SetSamples([new NetworkTrafficSample(0, 0)]);
        Assert.That(chart.GetBarHeightsForSmoke(0, 4), Is.EqualTo((0, 0)));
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

    [Test, NonParallelizable]
    public void DragKeepsThePressedSessionUntilReleaseEvenWhenRowsChange()
    {
        using var app = Terminal.Gui.App.Application.Create().Init(Terminal.Gui.Drivers.DriverRegistry.Names.ANSI);
        app.Driver!.SetScreenSize(120, 32);
        using var window = new Window();
        var desktop = new Terminal.Gui.ViewBase.View { Width = Terminal.Gui.ViewBase.Dim.Fill(), Height = Terminal.Gui.ViewBase.Dim.Fill() };
        window.Add(desktop);
        using var dashboard = new OperationsDashboardView(desktop, TerminalUiLayoutOptions.Default);
        var session = app.Begin(window)!;
        try
        {
            var arena = new WorldId("arena");
            var alice = new PlayerSnapshot(new(8), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0)
                { SessionId = PlayerSessionId.New() };
            var bob = alice with { Id = new(9), Name = "Bob", SessionId = PlayerSessionId.New() };
            var primary = new WorldContextSnapshot(WorldId.Primary, "Main", WorldContextKind.Primary,
                WorldContextSimulationState.Running, [], 0, "", default);
            var target = primary with { Id = arena, DisplayName = "Arena", Kind = WorldContextKind.Sandbox };
            var state = new SequencedSnapshotProvider().Capture() with
                { Players = [alice, bob], WorldContexts = [primary, target], CanMovePlayersBetweenWorlds = true };
            var moves = new List<(PlayerSnapshot, WorldId)>();
            dashboard.PlayerMoveRequested += (player, world) => moves.Add((player, world));
            dashboard.Update(state, new());
            app.LayoutAndDraw();
            var roster = desktop.SubViews.Single(v => v.Title.Contains("Worlds / Players")).SubViews.OfType<ListView>().Single();
            var origin = roster.FrameToScreen().Location;
            Assert.That(roster.Viewport.Height, Is.GreaterThan(3));
            void MouseAt(int row, MouseFlags flags, int x = 2) => app.Mouse.RaiseMouseEvent(new Mouse
                { ScreenPosition = origin + new System.Drawing.Size(x, row), Flags = flags });

            MouseAt(1, MouseFlags.LeftButtonPressed);
            MouseAt(2, MouseFlags.LeftButtonPressed | MouseFlags.PositionReport);
            dashboard.Update(state with { Players = [bob, alice with { Name = "Zed" }] }, new());
            app.LayoutAndDraw();
            MouseAt(3, MouseFlags.LeftButtonReleased);
            Assert.That(moves, Is.EqualTo(new[] { (alice, arena) }));

            MouseAt(2, MouseFlags.LeftButtonPressed);
            dashboard.Update(state with { Players = [bob, alice with { SessionId = PlayerSessionId.New() }] }, new());
            MouseAt(3, MouseFlags.LeftButtonReleased);
            MouseAt(1, MouseFlags.LeftButtonPressed);
            MouseAt(3, MouseFlags.LeftButtonReleased, -3);
            Assert.That(moves, Has.Count.EqualTo(1));

            string? feedback = null;
            dashboard.FeedbackRequested += text => feedback = text;
            dashboard.Update(state with { CanMovePlayersBetweenWorlds = false,
                WorldContexts = [primary, target with { SimulationState = WorldContextSimulationState.Stopped }] }, new());
            MouseAt(1, MouseFlags.LeftButtonPressed);
            MouseAt(3, MouseFlags.LeftButtonReleased);
            Assert.That(feedback, Does.Contain("Start sandbox 'arena'"));
            Assert.That(moves, Has.Count.EqualTo(1));
        }
        finally { app.End(session); }
    }

    [Test]
    [NonParallelizable]
    public void SandboxDialogSubmitsTheDisplayedFieldsToTheSupervisor()
    {
        using var app = Terminal.Gui.App.Application.Create().Init(Terminal.Gui.Drivers.DriverRegistry.Names.ANSI);
        app.Driver!.SetScreenSize(80, 24);
        var submitted = new TaskCompletionSource<Vega.Contracts.Sandboxes.SandboxCreateRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dialog = new SandboxCreateWindow((request, _) =>
        {
            submitted.TrySetResult(request);
            return ValueTask.FromResult(new Vega.Contracts.Sandboxes.SandboxOperationResult(Vega.Contracts.Sandboxes.SandboxOperationStatus.Applied));
        }, CancellationToken.None);
        var session = app.Begin(dialog)!;
        try
        {
            app.LayoutAndDraw();
            var fields = dialog.SubViews.OfType<Terminal.Gui.Views.TextField>().Where(f => f.GetType() == typeof(Terminal.Gui.Views.TextField)).ToArray();
            fields[0].Text = "arena";
            fields[1].Text = "Test Arena";
            fields[2].Text = "worlds/my source.wld";
            fields[3].Text = "12";
            fields[4].Text = "7782";
            dialog.SubViews.OfType<CyclingDropDownList>().Last().TrySelectNextCyclic();
            dialog.SubViews.OfType<Terminal.Gui.Views.Button>().Single(b => b.Text.Contains("Create"))
                .InvokeCommand(Terminal.Gui.Input.Command.Accept);
            Assert.That(submitted.Task.Wait(TimeSpan.FromSeconds(3)), Is.True,
                string.Join(" | ", dialog.SubViews.OfType<Terminal.Gui.Views.Label>().Select(label => label.Text)));
            var request = submitted.Task.Result;
            Assert.That((request.WorldId, request.DisplayName, request.SourceWorldPath, request.PlayerCapacity, request.ListenerPort),
                Is.EqualTo(("arena", "Test Arena", "worlds/my source.wld", 12, 7782)));
            Assert.That(request.SscMode, Is.EqualTo(Vega.Contracts.Sandboxes.SandboxSscMode.Inherit));
        }
        finally { app.End(session); }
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

        Assert.Multiple(() =>
        {
            Assert.That(provider.CaptureCount, Is.EqualTo(2));
            Assert.That(viewModel.Render(), Does.Contain(first.Server.TicksPerSecond.ToString("F1")));
        });

        OperationsSnapshot applied = viewModel.Apply(captured);

        Assert.That(applied.Server.TicksPerSecond, Is.EqualTo(58));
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
            Assert.That(viewModel.LogFilter.Limit, Is.EqualTo(100));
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
