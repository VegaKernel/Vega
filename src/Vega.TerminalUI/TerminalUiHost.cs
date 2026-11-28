using System.Collections.Concurrent;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

public sealed record TerminalUiOperatorServices(IPlayerGodModeOperations Players, ISandboxControlService? Sandboxes,
    Func<PlayerSnapshot, WorldId, CancellationToken, ValueTask<CommandExecutionResult>> MovePlayer,
    Func<PlayerSnapshot, bool, CancellationToken, ValueTask<OperationsActionResult>> ModeratePlayer,
    Func<int, int, string>? SaveListenerDefaults);

public sealed class TerminalUiHost : IDisposable
{
    internal static readonly TimeSpan InputInterval = TimeSpan.FromMilliseconds(16);
    private const double TargetTicksPerSecond = 60d;
    private const double MinimumHealthyTicksPerSecond = TargetTicksPerSecond * 0.95d;
    private readonly OperationsDashboardViewModel viewModel;
    private readonly ICommandCatalog? commandCatalog;
    private readonly IOperationsCommandService commands;
    private readonly TerminalUiOperatorServices? operators;
    private readonly IOperationsLogger logger;
    private readonly IStartupProgressReader startupProgress;
    private readonly TerminalUiLayoutStore layoutStore;
    private readonly TerminalUiLayoutOptions layout;
    private readonly CancellationTokenSource shutdown = new();
    private readonly ManualResetEventSlim initialized = new(false);
    private Thread? uiThread;
    private int running;

    public TerminalUiHost(
        IOperationsSnapshotProvider snapshots,
        IOperationsCommandService commands,
        IOperationsLogger logger,
        IStartupProgressReader? startupProgress = null,
        IUnhandledOperationsCommandSink? unhandledCommands = null,
        ICommandCatalog? commandCatalog = null,
        string? layoutPath = null,
        TerminalUiOperatorServices? operators = null)
    {
        viewModel = new OperationsDashboardViewModel(snapshots, commands, unhandledCommands);
        this.commandCatalog = commandCatalog;
        this.commands = commands;
        this.operators = operators;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.startupProgress = startupProgress ?? WaitingStartupProgressReader.Instance;
        layoutStore = new TerminalUiLayoutStore(
            layoutPath ?? Path.Combine(AppContext.BaseDirectory, "config", "tui.json"),
            this.logger);
        layout = layoutStore.Load();
    }

    public bool IsRunning => Volatile.Read(ref running) != 0;

    public event Action<int>? Started;

    public event Action<bool>? Stopped;

    public bool TryStart(OperationsUiMode mode)
    {
        if (mode != OperationsUiMode.Terminal || uiThread is not null)
        {
            return false;
        }

        try
        {
            uiThread = new Thread(Run)
            {
                IsBackground = true,
                Name = "Vega Terminal UI"
            };
            uiThread.Start();
            initialized.Wait(TimeSpan.FromSeconds(5));
            return IsRunning;
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "terminal-ui",
                "Terminal UI could not be started; the server will continue in plain mode.",
                ex);
            return false;
        }
    }

    public void Dispose()
    {
        shutdown.Cancel();
        if (uiThread is { IsAlive: true } && Thread.CurrentThread != uiThread)
        {
            uiThread.Join(TimeSpan.FromSeconds(2));
        }

        initialized.Dispose();
        shutdown.Dispose();
    }

    private void Run()
    {
        OperationsDashboardView? dashboard = null;
        try
        {
            using IApplication app = Application.Create();
            app.Init(ProductionDriver);
            Application.MaximumIterationsPerSecond = 60;
            Theme.Apply();
            Volatile.Write(ref running, 1);
            Started?.Invoke(Environment.CurrentManagedThreadId);
            initialized.Set();
            using Window window = new()
            {
                Title = "Vega Operations",
                SchemeName = "Base"
            };
            var startup = new View { Width = Dim.Fill(), Height = Dim.Fill(), SchemeName = "Base" };
            var brand = new Label { Text = "VEGA\nSERVER RUNTIME · STARTUP", X = 3, Y = 1, Height = 2 };
            var startupWorld = new Label { X = 3, Y = 4, Width = Dim.Fill(3) };
            var startupStage = new Label { Text = "Loading Terraria world", X = 3, Y = 6, Width = Dim.Fill(3) };
            var progress = new ProgressBar
            {
                X = 3, Y = 8, Width = Dim.Fill(3),
                ProgressBarStyle = ProgressBarStyle.MarqueeContinuous, SyncWithTerminal = true,
                SchemeName = "Base"
            };
            var startupDetails = new Label { X = 3, Y = 10, Width = Dim.Fill(3) };
            startup.Add(brand, startupWorld, startupStage, progress, startupDetails);

            var desktop = new View
            {
                X = 0,
                Y = 1,
                Width = Dim.Fill(),
                Height = Dim.Fill(1),
                CanFocus = true,
                SchemeName = "Base",
                Visible = false
            };
            var results = new ConcurrentQueue<string>();
            dashboard = new OperationsDashboardView(desktop, layout);
            var terminalSizeWarning = new Label
            {
                Text = "Terminal too small for dashboard. Resize to at least 72x22.",
                X = Pos.Center(),
                Y = Pos.Center(),
                Visible = false,
                SchemeName = "Base"
            };

            var commandBar = new FrameView
            {
                X = 0,
                Y = Pos.AnchorEnd(3),
                Width = Dim.Fill(),
                Height = 3,
                CanFocus = true,
                SchemeName = "Accent"
            };
            var prompt = new Label { Text = ">", SchemeName = "Accent" };
            var command = new TextField
            {
                X = 2, Y = 0, Width = Dim.Fill(1), SchemeName = "Accent"
            };
            var commandSuggestions = new SingleWordSuggestionGenerator();
            if (command.Autocomplete is { } autocomplete)
            {
                autocomplete.SuggestionGenerator = commandSuggestions;
                autocomplete.SelectionKey = Key.Tab;
                autocomplete.MaxWidth = 48;
                autocomplete.MaxHeight = 8;
            }

            string[] lastCommandSuggestions = Array.Empty<string>();

            void RefreshCommandSuggestions()
            {
                if (commandCatalog is null)
                {
                    return;
                }

                string[] suggestions = commandCatalog
                    .SnapshotCommands()
                    .SelectMany(static descriptor => descriptor.Aliases.Prepend(descriptor.Name))
                    .Where(static name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (lastCommandSuggestions.SequenceEqual(suggestions, StringComparer.OrdinalIgnoreCase))
                {
                    return;
                }

                lastCommandSuggestions = suggestions;
                commandSuggestions.AllSuggestions = suggestions.ToList();
            }

            var result = new Label
            {
                X = 0,
                Y = Pos.AnchorEnd(4),
                Width = Dim.Fill(1),
                Text = "Ready. F1 shows keyboard help."
            };
            bool dashboardVisible = false;
            bool focusOnFirstLayout = true;

            void FocusCommandPalette()
            {
                if (dashboardVisible)
                {
                    dashboard.FocusWindow(TerminalUiLayoutOptions.Logs);
                    command.SetFocus();
                }
            }

            void FocusLogs()
            {
                if (dashboardVisible)
                {
                    dashboard.FocusWindow(TerminalUiLayoutOptions.Logs);
                }
            }

            void ToggleFollowing()
            {
                if (!dashboardVisible)
                {
                    return;
                }

                results.Enqueue(viewModel.ToggleFollowing()
                    ? "Log following enabled."
                    : "Log following paused; telemetry continues updating.");
            }

            void SaveLayout()
            {
                if (!dashboardVisible)
                {
                    return;
                }

                results.Enqueue(layoutStore.TrySave(dashboard.CaptureLayout())
                    ? "Window layout saved."
                    : "Window layout could not be saved; see logs.");
            }

            void ResetLayout()
            {
                if (!dashboardVisible)
                {
                    return;
                }

                dashboard.ResetLayout();
                SaveLayout();
            }

            void ShowHelp()
            {
                MessageBox.Query(
                    app,
                    "Vega keyboard",
                    "F1 Help\nF2 Focus logs\nF3 Log filter\nF5 Follow / pause logs\nCtrl+P Command palette\nTab Accept command suggestion / move focus\nCtrl+F5 Arrange focused window\nDouble-click title Maximize / restore\nRight-click Players / Modules Actions\nF10 Main menu\n\nLogs pause never freezes TPS, players, network or graphs.",
                    "OK");
            }

            void ShowLogFilter()
            {
                if (dashboardVisible)
                {
                    ShowLogFilterDialog(app);
                }
            }

            OperationsSnapshot? latestSnapshot = null;
            void ShowOperatorWindow(OperatorWindow dialog)
            {
                using (dialog) dialog.Show(app, () => latestSnapshot, shutdown.Token);
            }
            dashboard.PlayerDetailsRequested += player =>
                ShowOperatorWindow(new PlayerDetailsWindow(player, operators?.Players, shutdown.Token));
            dashboard.FeedbackRequested += results.Enqueue;
            if (operators is not null)
            {
                dashboard.ModerationRequested += (player, ban) => _ = Task.Run(async () =>
                {
                    try
                    {
                        var result = await operators.ModeratePlayer(player, ban, shutdown.Token).ConfigureAwait(false);
                        results.Enqueue(string.Join(" ", result.Messages));
                    }
                    catch (Exception ex) { results.Enqueue(ex.Message); }
                });
                dashboard.PlayerMoveRequested += (player, target) => _ = Task.Run(async () =>
                {
                    try
                    {
                        var moved = await operators.MovePlayer(player, target, shutdown.Token);
                        results.Enqueue(moved.Status == CommandExecutionStatus.Success ? $"Transferring {player.Name} to {target}."
                            : moved.ErrorCode == "sandbox.transfer.dimensions_required" ? "Player transfer requires a trusted Dimensions connection."
                            : moved.ErrorCode ?? moved.Status.ToString());
                    }
                    catch (Exception ex) { results.Enqueue(ex.Message); }
                });
            }
            dashboard.ConsoleLogLevelChanged += level =>
            {
                var filter = viewModel.LogFilter;
                if (level != filter.MinimumLevel) viewModel.SetLogFilter(level, filter.Source, filter.Text);
            };
            dashboard.CommandRequested += input => _ = ExecuteAsync(input, results, dashboard);

            command.Accepting += (_, eventArgs) =>
            {
                string input = command.Text;
                command.Text = string.Empty;
                eventArgs.Handled = true;
                _ = ExecuteAsync(input, results, dashboard);
            };

            commandBar.Add(prompt, command);
            dashboard.AttachConsoleControls(commandBar, result);

            Action? createSandbox = operators?.Sandboxes is { } control
                ? () => ShowOperatorWindow(new SandboxCreateWindow(control.CreateAsync, shutdown.Token))
                : null;
            dashboard.EnableSandboxCreation(createSandbox is not null);
            dashboard.SandboxCreateRequested += createSandbox;
            var menuBar = CreateMenuBar(
                dashboard,
                FocusCommandPalette,
                () => ShowOperatorWindow(new RuntimeSettingsWindow(commands, operators?.SaveListenerDefaults, shutdown.Token)),
                createSandbox,
                () => _ = ExecuteAsync("save", results, dashboard),
                SaveLayout,
                ResetLayout,
                ShowHelp,
                () => MessageBox.Query(
                    app,
                    "Vega Operations",
                    "Terminal operations dashboard for Vega.\nTarget server tick rate: 60 TPS.",
                    "OK"));
            menuBar.Visible = false;

            var statusInfo = new Shortcut
            {
                Title = "TPS --/60 · logs FOLLOW"
            };
            var statusBar = new StatusBar([
                CreateShortcut("Help", Key.F1, ShowHelp),
                CreateShortcut("Logs", Key.F2, FocusLogs),
                CreateShortcut("Filter", Key.F3, ShowLogFilter),
                CreateShortcut("Follow", Key.F5, ToggleFollowing),
                CreateShortcut("Command", Key.P.WithCtrl, FocusCommandPalette),
                statusInfo
            ])
            {
                SchemeName = "Menu",
                Visible = false
            };

            window.Add(menuBar, startup, desktop, terminalSizeWarning, statusBar);
            DateTimeOffset lastRefreshFailureLoggedAt = DateTimeOffset.MinValue;
            Task<OperationsSnapshot>? snapshotCapture = null;
            long nextCapture = 0, nextCatalogRefresh = 0;
            var previousSize = window.Viewport.Size;
            app.AddTimeout(InputInterval, () =>
            {
                if (shutdown.IsCancellationRequested)
                {
                    app.RequestStop(window);
                    return false;
                }

                try
                {
                    while (results.TryDequeue(out string? message))
                        result.Text = message;

                    long nowTicks = Environment.TickCount64;
                    bool fresh = snapshotCapture?.IsCompleted == true;
                    if (fresh)
                    {
                        var completed = snapshotCapture!;
                        snapshotCapture = null;
                        latestSnapshot = viewModel.Apply(completed.GetAwaiter().GetResult());
                    }
                    if (snapshotCapture is null && nowTicks >= nextCapture)
                    {
                        nextCapture = nowTicks + layout.RefreshIntervalMilliseconds;
                        snapshotCapture = Task.Run(viewModel.Capture);
                    }
                    var size = window.Viewport.Size;
                    if (!fresh && size == previousSize) return true;
                    previousSize = size;
                    if (nowTicks >= nextCatalogRefresh)
                    {
                        RefreshCommandSuggestions();
                        nextCatalogRefresh = nowTicks + 1000;
                    }
                    if (latestSnapshot is not OperationsSnapshot snapshot)
                    {
                        StartupProgressSnapshot current = startupProgress.Read();
                        startupStage.Text = current.Activity;
                        progress.Pulse();
                        return true;
                    }

                    if (!snapshot.Server.IsNetworkReady)
                    {
                        StartupProgressSnapshot current = startupProgress.Read();
                        startupStage.Text = current.Activity;
                        startupWorld.Text = $"WORLD  {snapshot.Server.WorldName}";
                        startupDetails.Text = $"{snapshot.Server.LifecycleStage} · elapsed {snapshot.Server.Uptime:mm\\:ss\\.f}";
                        if (current.Fraction is double fraction)
                        {
                            progress.ProgressBarStyle = ProgressBarStyle.Blocks;
                            progress.ProgressBarFormat = ProgressBarFormat.SimplePlusPercentage;
                            progress.Fraction = (float)fraction;
                        }
                        else
                        {
                            progress.ProgressBarStyle = ProgressBarStyle.MarqueeContinuous;
                            progress.ProgressBarFormat = ProgressBarFormat.Simple;
                            progress.Pulse();
                        }
                    }
                    else
                    {
                        if (!dashboardVisible)
                        {
                            dashboardVisible = true;
                            startup.Visible = false;
                            menuBar.Visible = true;
                            statusBar.Visible = true;
                        }

                        bool usableSize = IsTerminalSizeUsable(window.Viewport.Width, window.Viewport.Height);
                        terminalSizeWarning.Visible = !usableSize;
                        desktop.Visible = usableSize;
                        if (usableSize)
                        {
                            dashboard.Update(snapshot, viewModel.LogFilter);
                            statusInfo.Title = BuildStatus(snapshot, viewModel.IsFollowing, viewModel.LogFilter);
                            if (focusOnFirstLayout)
                            {
                                focusOnFirstLayout = false;
                                command.SetFocus();
                            }
                        }
                        else
                        {
                            statusInfo.Title = $"Terminal {window.Viewport.Width}x{window.Viewport.Height} · resize to >=72x22";
                        }
                    }

                }
                catch (Exception ex)
                {
                    results.Enqueue($"UI refresh recovered: {ex.Message}");
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (now - lastRefreshFailureLoggedAt >= TimeSpan.FromSeconds(5))
                    {
                        lastRefreshFailureLoggedAt = now;
                        logger.Log(
                            OperationsLogLevel.Warning,
                            "terminal-ui",
                            "Terminal UI refresh failed and was recovered; the server and UI loop remain running.",
                            ex);
                    }
                }

                return true;
            });
            app.Run(window);
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "terminal-ui",
                "Terminal UI initialization failed; server startup continues without it.",
                ex);
        }
        finally
        {
            if (dashboard is not null)
            {
                layoutStore.TrySave(dashboard.CaptureLayout());
                dashboard.Dispose();
            }

            Volatile.Write(ref running, 0);
            initialized.Set();
            Stopped?.Invoke(!shutdown.IsCancellationRequested);
        }
    }

    private async Task ExecuteAsync(
        string input,
        ConcurrentQueue<string> results,
        OperationsDashboardView dashboard)
    {
        try
        {
            if (dashboard.TryExecuteLayoutCommand(input, out string layoutMessage, out bool saveRequested))
            {
                if (saveRequested)
                {
                    layoutStore.TrySave(dashboard.CaptureLayout());
                }

                results.Enqueue(layoutMessage);
                return;
            }

            results.Enqueue(await viewModel
                .ExecutePaletteAsync(input, shutdown.Token)
                .ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            results.Enqueue($"Error: {ex.Message}");
            logger.Log(OperationsLogLevel.Error, "terminal-ui", "Command palette action failed.", ex);
        }
    }

    private void ShowLogFilterDialog(IApplication app)
    {
        OperationsLogFilter filter = viewModel.LogFilter;
        using Dialog dialog = new()
        {
            Title = "Log filter",
            Width = 68,
            Height = 16,
            SchemeName = "Base"
        };
        var levelLabel = new Label { Text = "Minimum level", X = 1, Y = 1 };
        var level = new OptionSelector<LogLevelSelection>
        {
            X = 18,
            Y = 1,
            Value = ToSelection(filter.MinimumLevel)
        };
        var sourceLabel = new Label { Text = "Source", X = 1, Y = 9 };
        var source = new TextField
        {
            X = 18,
            Y = 9,
            Width = Dim.Fill(2),
            Text = filter.Source ?? string.Empty
        };
        var textLabel = new Label { Text = "Contains", X = 1, Y = 10 };
        var text = new TextField
        {
            X = 18,
            Y = 10,
            Width = Dim.Fill(2),
            Text = filter.Text ?? string.Empty
        };
        var reset = new Button { Text = "_Reset" };
        var cancel = new Button { Text = "_Cancel" };
        var apply = new Button { Text = "_Apply" };
        dialog.Buttons = [reset, cancel, apply];
        reset.Accepted += (_, _) =>
        {
            viewModel.ClearLogFilters();
            app.RequestStop(dialog);
        };
        cancel.Accepted += (_, _) => app.RequestStop(dialog);
        apply.Accepted += (_, _) =>
        {
            viewModel.SetLogFilter(FromSelection(level.Value), source.Text, text.Text);
            app.RequestStop(dialog);
        };
        dialog.Add(levelLabel, level, sourceLabel, source, textLabel, text);
        app.Run(dialog);
    }

    internal static MenuBar CreateMenuBar(
        OperationsDashboardView dashboard,
        Action focusCommandPalette,
        Action runtimeSettings,
        Action? createSandbox,
        Action saveWorld,
        Action saveLayout,
        Action resetLayout,
        Action showHelp,
        Action showAbout) =>
        new([
            new MenuBarItem("_Actions", [
                new MenuItem("_Command palette", action: focusCommandPalette),
                new MenuItem("_Save world checkpoint", action: saveWorld),
                new MenuItem("Create sandbo_x…", action: createSandbox) { Enabled = createSandbox is not null }
            ]),
            new MenuBarItem("D_etails", [
                new MenuItem("_Overview", action: () => dashboard.FocusWindow(TerminalUiLayoutOptions.Overview)),
                new MenuItem("Worlds / _Players", action: () => dashboard.FocusWindow(TerminalUiLayoutOptions.Players)),
                new MenuItem("N_etwork", action: () => dashboard.FocusWindow(TerminalUiLayoutOptions.Network)),
                new MenuItem("_Logs", action: () => dashboard.FocusWindow(TerminalUiLayoutOptions.Logs))
            ]),
            new MenuBarItem("_Settings", [
                new MenuItem("_Runtime settings…", action: runtimeSettings)
            ]),
            new MenuBarItem("_View", [
                new MenuItem("_Overview", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Overview); }),
                new MenuItem("_Performance / TPS", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Performance); }),
                new MenuItem("_Memory", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Memory); }),
                new MenuItem("_Network", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Network); }),
                new MenuItem("P_layers", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Players); }),
                new MenuItem("Mod_ules", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Modules); }),
                new MenuItem("_Regions", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Regions); }),
                new MenuItem("Mo_deration", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Moderation); }),
                new MenuItem("Lo_gs", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Logs); }),
                new MenuItem("_Chat", action: () => { dashboard.ToggleWindowVisibility(TerminalUiLayoutOptions.Chat); }),
                new Line(),
                new MenuItem("_Save layout", action: saveLayout),
                new MenuItem("Rese_t layout", action: resetLayout)
            ]),
            new MenuBarItem("_Help", [
                new MenuItem("_Keyboard", action: showHelp),
                new MenuItem("_About", action: showAbout)
            ])
        ])
        {
            SchemeName = "Menu"
        };

    private static Shortcut CreateShortcut(string title, Key key, Action action) => new()
    {
        Title = title,
        Key = key,
        Action = action,
        BindKeyToApplication = true
    };

    internal static bool IsTerminalSizeUsable(int width, int height) => width >= 72 && height >= 22;

    // The .NET console driver accepts keys but misses native Windows mouse input records.
    internal static string? ProductionDriver => OperatingSystem.IsWindows() ? DriverRegistry.Names.WINDOWS : null;

    private static string BuildStatus(
        OperationsSnapshot snapshot,
        bool isFollowing,
        OperationsLogFilter filter)
    {
        double current = snapshot.Server.TickRate.Current;
        string tps = snapshot.Server.OnlinePlayers == 0 && current <= 0
            ? "IDLE"
            : current > 0 && current < MinimumHealthyTicksPerSecond
                ? $"LOW {current:F1}/{TargetTicksPerSecond:F0}"
                : $"{current:F1}/{TargetTicksPerSecond:F0}";
        string level = filter.MinimumLevel?.ToString() ?? "all";
        return $"TPS {tps} · avg {snapshot.Server.TickRate.AverageOneMinute:F1} · P {snapshot.Server.OnlinePlayers}/{snapshot.Server.MaximumPlayers} · {(isFollowing ? "FOLLOW" : "PAUSED")} {level}";
    }

    private static LogLevelSelection ToSelection(OperationsLogLevel? level) => level switch
    {
        OperationsLogLevel.Trace => LogLevelSelection.Trace,
        OperationsLogLevel.Debug => LogLevelSelection.Debug,
        OperationsLogLevel.Information => LogLevelSelection.Information,
        OperationsLogLevel.Warning => LogLevelSelection.Warning,
        OperationsLogLevel.Error => LogLevelSelection.Error,
        OperationsLogLevel.Critical => LogLevelSelection.Critical,
        _ => LogLevelSelection.All
    };

    private static OperationsLogLevel? FromSelection(LogLevelSelection? selection) => selection switch
    {
        LogLevelSelection.Trace => OperationsLogLevel.Trace,
        LogLevelSelection.Debug => OperationsLogLevel.Debug,
        LogLevelSelection.Information => OperationsLogLevel.Information,
        LogLevelSelection.Warning => OperationsLogLevel.Warning,
        LogLevelSelection.Error => OperationsLogLevel.Error,
        LogLevelSelection.Critical => OperationsLogLevel.Critical,
        _ => null
    };

    private enum LogLevelSelection
    {
        All,
        Trace,
        Debug,
        Information,
        Warning,
        Error,
        Critical
    }

    private sealed class WaitingStartupProgressReader : IStartupProgressReader
    {
        public static WaitingStartupProgressReader Instance { get; } = new();

        public StartupProgressSnapshot Read() => new(
            "Loading Terraria world",
            null,
            string.Empty,
            DateTimeOffset.UtcNow);
    }
}
