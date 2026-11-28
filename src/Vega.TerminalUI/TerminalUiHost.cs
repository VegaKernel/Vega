using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Hosting;
using XenoAtom.Terminal.UI.Input;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

public sealed record TerminalUiOperatorServices(IPlayerGodModeOperations Players, ISandboxControlService? Sandboxes,
    Func<PlayerSnapshot, WorldId, CancellationToken, ValueTask<CommandExecutionResult>> MovePlayer,
    Func<PlayerSnapshot, bool, CancellationToken, ValueTask<OperationsActionResult>> ModeratePlayer,
    Func<int, int, string>? SaveListenerDefaults, Func<string> GetWorldDirectory);

public sealed class TerminalUiHost : IDisposable
{
    private const double TargetTicksPerSecond = 60d;
    private const double MinimumHealthyTicksPerSecond = TargetTicksPerSecond * 0.95d;
    private readonly OperationsDashboardViewModel viewModel;
    private readonly IOperatorPageSource? pages;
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
    private int disposed;

    public TerminalUiHost(
        IOperationsSnapshotProvider snapshots,
        IOperationsCommandService commands,
        IOperationsLogger logger,
        IStartupProgressReader? startupProgress = null,
        IUnhandledOperationsCommandSink? unhandledCommands = null,
        ICommandCatalog? commandCatalog = null,
        string? layoutPath = null,
        TerminalUiOperatorServices? operators = null, IOperatorPageSource? pages = null)
    {
        viewModel = new OperationsDashboardViewModel(snapshots, commands, unhandledCommands);
        this.commandCatalog = commandCatalog;
        this.commands = commands;
        this.operators = operators;
        this.pages = pages;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.startupProgress = startupProgress ?? WaitingStartupProgressReader.Instance;
        layoutStore = new TerminalUiLayoutStore(
            layoutPath ?? Path.Combine(AppContext.BaseDirectory, "config", "tui.json"),
            this.logger);
        layout = layoutStore.Load();
    }

    public bool IsRunning => Volatile.Read(ref running) == 1;

    public event Action<int>? Started;

    public event Action<bool>? Stopped;

    public bool TryStart(OperationsUiMode mode)
    {
        if (mode != OperationsUiMode.Terminal || uiThread is not null || Volatile.Read(ref disposed) != 0)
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
            if (!initialized.Wait(TimeSpan.FromSeconds(5)) && Interlocked.CompareExchange(ref running, -1, 0) == 0)
            {
                // Terraria will now read from stdin. A late UI initialization must not take it back.
                shutdown.Cancel();
                return false;
            }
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
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        if (uiThread is { IsAlive: true } && (Thread.CurrentThread == uiThread || !uiThread.Join(TimeSpan.FromSeconds(2))))
            return; // The UI thread still owns both signals until its finally block completes.

        initialized.Dispose();
        shutdown.Dispose();
    }

    private void Run()
    {
        var stopping = shutdown.Token;
        TerminalApp? app = null;
        OperationsDashboardView? dashboard = null;
        Task? sampler = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            dashboard = new OperationsDashboardView(layout);
            var startup = new TextBlock("VEGA\nLoading Terraria world");
            var status = new TextBlock();
            var warning = new TextBlock("Terminal too small for dashboard. Resize to at least 72x22.");
            var menu = new MenuBar();
            var progressBar = new ProgressBar { MaxWidth = 58, IsVisible = false };
            var startupScreen = new VStack(startup, progressBar);
            var shortcuts = new HStack();
            var screen = new DockLayout(menu, startupScreen, new HStack(shortcuts, status));
            menu.IsVisible = shortcuts.IsVisible = status.IsVisible = false;
            app = new TerminalApp(screen, options: new TerminalAppOptions { HostKind = TerminalHostKind.Fullscreen });
            app.Root.Style(OperatorTheme.Palette);
            OperationsSnapshot? latest = null;
            OperatorWindow? currentDialog = null;
            bool focusPending = true;
            var workspace = new OperatorPageWorkspace(pages, name => dashboard.Desktop.SetVisible(name, true),
                (input, output) => RunAction(() => viewModel.ExecutePaletteAsync(input, stopping).AsTask(), output));
            workspace.Changed += () =>
            {
                if (IsTerminalSizeUsable(app.Root.Bounds.Width, app.Root.Bounds.Height))
                    screen.Content = workspace.View ?? dashboard.Desktop;
            };
            workspace.Refresh();
            void ShowLogs() { workspace.Close(); dashboard.Desktop.SetVisible("logs", true); }

            void Open(OperatorWindow dialog)
            {
                currentDialog = dialog;
                dialog.Show();
                if (latest is not null) dialog.Update(latest);
            }
            void CommandFocus()
            {
                ShowLogs();
                app.Focus(dashboard.CommandLine);
            }
            void Follow() => dashboard.Feedback.Text = viewModel.ToggleFollowing() ? "Log following enabled." : "Log following paused.";
            void SaveLayout() => dashboard.Feedback.Text = layoutStore.TrySave(dashboard.Desktop.Layout) ? "Window layout saved." : "Window layout could not be saved.";
            void Help() => OperatorWindow.Message("Vega keyboard",
                "F1 Help\nF2 Logs   F3 Filter   F5 Follow / pause\nCtrl+P Command palette   Tab Complete\nF10 Main menu   Ctrl+F5 Arrange window: arrows swap, Shift+arrows resize, Enter accepts, Esc cancels\nDouble-click title to maximize. Drag titles to swap windows or borders to resize.\nRight-click players, worlds and modules for actions.");
            void Settings()
            {
                var dialog = new RuntimeSettingsWindow(commands, operators?.SaveListenerDefaults, stopping);
                Open(dialog);
                dialog.LoadSettings();
            }
            void Execute(string input)
            {
                if (dashboard.TryExecuteLayoutCommand(input, out var message, out bool save))
                {
                    if (save) SaveLayout(); else dashboard.Feedback.Text = message;
                    return;
                }
                RunAction(() => viewModel.ExecutePaletteAsync(input, stopping).AsTask());
            }
            void RunAction(Func<Task<string>> action, TextBlock? output = null)
            {
                _ = Task.Run(async () =>
                {
                    string result;
                    try { result = await action().ConfigureAwait(false); }
                    catch (Exception ex) { result = ex.Message; }
                    if (!stopping.IsCancellationRequested) app.Post(() =>
                    {
                        if (output is null) dashboard.ShowCommandResult(result);
                        else output.Text = result;
                    });
                });
            }
            void CreateSandbox()
            {
                if (operators?.Sandboxes is { } control) Open(new SandboxCreateWindow(control.CreateAsync, stopping, operators.GetWorldDirectory()));
            }

            void EditConfigs() => new ConfigEditorWindow(Path.GetDirectoryName(layoutStore.Path)!,
                app.Root.Bounds.Width, app.Root.Bounds.Height, latest?.Modules
                    .Where(m => m.IsHotReloadable || m.Name.StartsWith("Vega.Modules.", StringComparison.Ordinal))
                    .Select(m => m.Name)).Show();

            menu.Items.AddRange(
                new MenuItem("Actions").Items(new MenuItem("Command palette", CommandFocus),
                    new MenuItem("Save world checkpoint", () => Execute("save")),
                    new MenuItem("Create sandbox…", CreateSandbox) { IsEnabled = operators?.Sandboxes is not null }),
                workspace.Menu,
                new MenuItem("Settings").Items(new MenuItem("Runtime settings…", Settings)),
                new MenuItem("View").Items(TerminalUiLayoutOptions.WindowNames.Select(name =>
                    new MenuItem(WindowTitle(name), () => { workspace.Close(); dashboard.Desktop.SetVisible(name, !dashboard.Desktop.Layout.GetWindow(name).Visible); }))
                    .Concat([MenuItem.Separator(), new MenuItem("Save layout", SaveLayout), new MenuItem("Reset layout", () => { dashboard.Desktop.Reset(); SaveLayout(); })]).ToArray()),
                new MenuItem("Help").Items(new MenuItem("Keyboard", Help), new MenuItem("About", () =>
                    OperatorWindow.Message("Vega Operations", "Terminal operations dashboard for Vega. Target server tick rate: 60 TPS."))),
                new MenuItem("Configs").Items(new MenuItem("Edit configurations…", EditConfigs)));

            OperatorMenuKeys.Bind(app, menu);
            shortcuts.Children.AddRange(new Button("F1 Help").Click(Help),
                new Button("F2 Logs").Click(ShowLogs),
                new Button("F3 Filter").Click(() => Open(new LogFilterWindow(viewModel))),
                new Button("F5 Follow").Click(Follow), new Button("Ctrl+P").Click(CommandFocus));
            void Shortcut(string name, KeyGesture key, Action action) => screen.AddCommand(new Command
            {
                Id = "Vega." + name, LabelMarkup = name, Gesture = key,
                CanExecute = _ => menu.IsVisible, Execute = _ => action()
            });
            Shortcut("Help", new(TerminalKey.F1), Help);
            Shortcut("Logs", new(TerminalKey.F2), ShowLogs);
            Shortcut("Filter", new(TerminalKey.F3), () => Open(new LogFilterWindow(viewModel)));
            Shortcut("Follow", new(TerminalKey.F5), Follow);
            Shortcut("Arrange", new(TerminalKey.F5, TerminalModifiers.Ctrl), dashboard.Desktop.ArrangeFocused);
            Shortcut("Command", new(TerminalChar.CtrlP, TerminalModifiers.Ctrl), CommandFocus);
            Shortcut("Menu", new(TerminalKey.F10), () => menu.OpenMenu());
            dashboard.CommandLine.CompletionHandler((in PromptEditorCompletionRequest request) =>
            {
                string input = dashboard.CommandLine.Text ?? "";
                if (commandCatalog is null || input.Length == 0 || request.CaretIndex != input.Length || input.Any(char.IsWhiteSpace)) return default;
                var matches = commandCatalog.SnapshotCommands().SelectMany(c => c.Aliases.Prepend(c.Name))
                    .Where(n => n.StartsWith(input, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                return new(matches.Length > 0, matches, 0, input.Length);
            });
            dashboard.CommandRequested += Execute;
            dashboard.EnableSandboxCreation(operators?.Sandboxes is not null);
            dashboard.SandboxCreateRequested += CreateSandbox;
            dashboard.PlayerDetailsRequested += player => Open(new PlayerDetailsWindow(player, operators?.Players, stopping));
            dashboard.ConsoleLogLevelChanged += level => viewModel.SetLogFilter(level, viewModel.LogFilter.Source, viewModel.LogFilter.Text);
            if (operators is not null)
            {
                dashboard.ModerationRequested += (player, ban) => RunAction(async () =>
                    string.Join(" ", (await operators.ModeratePlayer(player, ban, stopping)).Messages));
                dashboard.PlayerMoveRequested += (player, world) => RunAction(async () =>
                {
                    var result = await operators.MovePlayer(player, world, stopping);
                    return result.Status == CommandExecutionStatus.Success ? $"Transferring {player.Name} to {world}."
                        : result.ErrorCode == "sandbox.transfer.dimensions_required" ? "Player transfer requires a trusted Dimensions connection."
                        : result.ErrorCode ?? result.Status.ToString();
                });
            }
            void Refresh(OperationsSnapshot captured)
            {
                latest = viewModel.Apply(captured);
                if (!latest.Server.IsNetworkReady)
                {
                    var progress = startupProgress.Read();
                    progressBar.IsVisible = progress.Fraction.HasValue;
                    progressBar.Value = Math.Clamp(progress.Fraction ?? 0, 0, 1);
                    startup.Text = $"VEGA\nSERVER RUNTIME · STARTUP\n\nWORLD  {latest.Server.WorldName}\n{progress.Activity} {progress.Fraction:P0}\n{latest.Server.LifecycleStage} · elapsed {latest.Server.Uptime:g}";
                    return;
                }
                menu.IsVisible = shortcuts.IsVisible = status.IsVisible = true;
                bool usable = IsTerminalSizeUsable(app.Root.Bounds.Width, app.Root.Bounds.Height);
                if (usable) workspace.Refresh();
                screen.Content = usable ? workspace.View ?? dashboard.Desktop : warning;
                status.Text = BuildStatus(latest, viewModel.IsFollowing, viewModel.LogFilter);
                if (usable && workspace.View is null)
                {
                    dashboard.Update(latest, viewModel.LogFilter);
                    if (focusPending) { app.Focus(dashboard.CommandLine); focusPending = false; }
                }
                if (currentDialog?.IsOpen == true) currentDialog.Update(latest);
                else currentDialog = null;
            }

            var token = lifetime.Token;
            app.Post(() =>
            {
                if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
                Started?.Invoke(Environment.CurrentManagedThreadId);
                initialized.Set();
            });
            sampler = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(layout.RefreshIntervalMilliseconds));
                int queued = 0;
                long nextWarning = 0;
                void Report(Exception ex)
                {
                    long now = Environment.TickCount64;
                    if (now < Interlocked.Read(ref nextWarning)) return;
                    Interlocked.Exchange(ref nextWarning, now + 5000);
                    logger.Log(OperationsLogLevel.Warning, "terminal-ui", "Dashboard refresh failed.", ex);
                }
                do
                {
                    if (Interlocked.Exchange(ref queued, 1) != 0) continue;
                    try
                    {
                        var snapshot = viewModel.Capture();
                        app.Post(() =>
                        {
                            try { Refresh(snapshot); }
                            catch (Exception ex) { Report(ex); }
                            finally { Volatile.Write(ref queued, 0); }
                        });
                    }
                    catch (Exception ex) { Report(ex); Volatile.Write(ref queued, 0); }
                } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
            }, token);
            app.Run(stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "terminal-ui", "Terminal UI stopped.", ex); }
        finally
        {
            lifetime.Cancel();
            try { sampler?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            if (dashboard is not null) layoutStore.TrySave(dashboard.Desktop.Layout);
            app?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Volatile.Write(ref running, 0);
            initialized.Set();
            Stopped?.Invoke(!stopping.IsCancellationRequested);
        }
    }

    private static string WindowTitle(string name) => name switch
    {
        "players" => "Worlds / Players", "performance" => "Performance / TPS", "logs" => "Logs",
        _ => char.ToUpperInvariant(name[0]) + name[1..]
    };

    internal static bool IsTerminalSizeUsable(int width, int height) => width >= 72 && height >= 22;

    private static string BuildStatus(
        OperationsSnapshot snapshot,
        bool isFollowing,
        OperationsLogFilter filter)
    {
        double current = snapshot.Server.TickRate.Current;
        string tps = "—";
        if (snapshot.Server.OnlinePlayers > 0)
        {
            string warning = current > 0 && current < MinimumHealthyTicksPerSecond ? "LOW " : "";
            tps = $"{warning}{current:F1}/{TargetTicksPerSecond:F0} · avg {snapshot.Server.TickRate.AverageOneMinute:F1}";
        }
        string level = filter.MinimumLevel?.ToString() ?? "all";
        return $"TPS {tps} · P {snapshot.Server.OnlinePlayers}/{snapshot.Server.MaximumPlayers} · {(isFollowing ? "FOLLOW" : "PAUSED")} {level}";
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
