using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Hosting;
using XenoAtom.Terminal.UI.Input;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

public sealed partial class TerminalUiHost
{
    // These controls and subscriptions belong to one language-specific screen.
    private sealed class DashboardScreen
    {
        private const double TargetTicksPerSecond = 60d;
        private const double MinimumHealthyTicksPerSecond = TargetTicksPerSecond * 0.95d;

        private readonly TerminalUiHost host;
        private readonly CancellationTokenSource screenLifetime;
        private readonly CancellationToken serverStopping;
        private readonly OperationsDashboardView dashboard;
        private readonly OperatorPageWorkspace workspace;
        private readonly WorldInspectionSampler inspection;
        private readonly TextBlock startup = new(GetText("VEGA\nLoading Terraria world"));
        private readonly TextBlock status = new();
        private readonly TextBlock warning = new(GetText("Terminal too small for dashboard. Resize to at least 72x22."));
        private readonly MenuBar menu = new();
        private readonly ProgressBar progressBar = new() { MaxWidth = 58, IsVisible = false };
        private readonly HStack shortcuts = new();
        private readonly DockLayout root;
        private OperationsSnapshot? latest;
        private OperatorWindow? currentDialog;
        private bool focusPending = true;
        private long nextIdleCapture;

        internal TerminalApp App { get; }
        internal bool LanguageChanged { get; private set; }
        internal TerminalUiLayoutOptions Layout => dashboard.Desktop.Layout with { Language = host.layout.Language };

        internal DashboardScreen(TerminalUiHost host, CancellationTokenSource screenLifetime)
        {
            this.host = host;
            this.screenLifetime = screenLifetime;
            serverStopping = host.shutdown.Token;
            dashboard = new OperationsDashboardView(host.layout);
            dashboard.CommandLine.Text = host.commandDraft;
            root = new DockLayout(menu, new VStack(startup, progressBar), new HStack(shortcuts, status));
            menu.IsVisible = shortcuts.IsVisible = status.IsVisible = false;
            workspace = new OperatorPageWorkspace(host.pages, name => dashboard.Desktop.SetVisible(name, true),
                (input, output) => RunAction(() => host.viewModel.ExecutePaletteAsync(input, serverStopping).AsTask(), output),
                ShowWorldLogs);
            App = new TerminalApp(root, options: new TerminalAppOptions { HostKind = TerminalHostKind.Fullscreen });
            inspection = new(host.operators?.InspectSandbox, action => App.Post(action), screenLifetime.Token);
        }

        internal void BindControls()
        {
            OperatorTheme.Apply(App.Root);
            workspace.Changed += () =>
            {
                Volatile.Write(ref nextIdleCapture, 0);
                if (IsTerminalSizeUsable(App.Root.Bounds.Width, App.Root.Bounds.Height))
                    root.Content = workspace.View ?? dashboard.Desktop;
            };
            workspace.Refresh();
            BuildMenu();
            BindShortcuts();
            BindDashboardActions();
        }

        private void BuildMenu()
        {
            menu.Items.AddRange(
                new MenuItem(GetText("Actions")).Items(new MenuItem(GetText("Command palette"), FocusCommandLine),
                    new MenuItem(GetText("Save world checkpoint"), () => Execute("save")),
                    new MenuItem(GetText("Create sandbox…"), CreateSandbox) { IsEnabled = host.operators?.Sandboxes is not null },
                    new MenuItem(GetText("Manage bots…"), OpenBots) { IsEnabled = host.operators?.Bots is not null },
                    new MenuItem(GetText("Modules"), () => { workspace.Close(); dashboard.Desktop.SetVisible("modules", true); })),
                workspace.Menu,
                new MenuItem(GetText("Settings")).Items(new MenuItem(GetText("Runtime settings…"), OpenSettings)),
                new MenuItem(GetText("View")).Items(TerminalUiLayoutOptions.WindowNames.Select(name =>
                    new MenuItem(WindowTitle(name), () => { workspace.Close(); dashboard.Desktop.SetVisible(name, !dashboard.Desktop.IsWindowEnabled(name)); }))
                    .Concat([MenuItem.Separator(), new MenuItem(GetText("Save layout"), SaveLayout), new MenuItem(GetText("Reset layout"), () => { dashboard.Desktop.Reset(); SaveLayout(); })]).ToArray()),
                new MenuItem(GetText("Help")).Items(new MenuItem(GetText("Keyboard"), ShowKeyboardHelp), new MenuItem(GetText("About"), () =>
                    OperatorWindow.Message("Vega", GetText("Vega is a Terraria server with plugins and isolated worlds.")))),
                new MenuItem(GetText("Configs")).Items(new MenuItem(GetText("Edit configurations…"), EditConfigs)),
                TerminalUiLanguages.Menu(host.layout.Language, SelectLanguage));
        }

        private void OpenLogFilter() => OpenDialog(new LogFilterWindow(host.viewModel));

        private void OpenBots()
        {
            if (host.operators?.Bots is { } bots) OpenDialog(new BotManagementWindow(bots, serverStopping));
        }

        private void BindShortcuts()
        {
            OperatorMenuKeys.Bind(App, menu);
            shortcuts.Children.AddRange(new Button(GetText("F1 Help")).Click(ShowKeyboardHelp),
                new Button(GetText("F2 Logs")).Click(ShowLogs),
                new Button(GetText("F3 Filter")).Click(OpenLogFilter),
                new Button(GetText("F5 Follow")).Click(ToggleLogFollowing), new Button(GetText("Ctrl+P")).Click(FocusCommandLine));
            void Shortcut(string name, KeyGesture key, Action action) => root.AddCommand(new Command
            {
                Id = "Vega." + name, LabelMarkup = name, Gesture = key,
                CanExecute = _ => menu.IsVisible, Execute = _ => action()
            });
            Shortcut("Help", new(TerminalKey.F1), ShowKeyboardHelp);
            Shortcut("Logs", new(TerminalKey.F2), ShowLogs);
            Shortcut("Filter", new(TerminalKey.F3), OpenLogFilter);
            Shortcut("Follow", new(TerminalKey.F5), ToggleLogFollowing);
            Shortcut("Arrange", new(TerminalKey.F5, TerminalModifiers.Ctrl), dashboard.Desktop.ArrangeFocused);
            Shortcut("Command", new(TerminalChar.CtrlP, TerminalModifiers.Ctrl), FocusCommandLine);
            Shortcut("Menu", new(TerminalKey.F10), () => menu.OpenMenu());
        }

        private void BindDashboardActions()
        {
            dashboard.CommandLine.CompletionHandler((in PromptEditorCompletionRequest request) =>
            {
                string input = dashboard.CommandLine.Text ?? "";
                if (host.commandCatalog is null || input.Length == 0 || request.CaretIndex != input.Length || input.Any(char.IsWhiteSpace)) return default;
                var matches = host.commandCatalog.SnapshotCommands().SelectMany(c => c.Aliases.Prepend(c.Name))
                    .Where(n => n.StartsWith(input, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
                return new(matches.Length > 0, matches, 0, input.Length);
            });
            dashboard.CommandRequested += Execute;
            dashboard.EnableSandboxCreation(host.operators?.Sandboxes is not null);
            dashboard.SandboxCreateRequested += CreateSandbox;
            dashboard.EnableBotManagement(host.operators?.Bots is not null);
            dashboard.BotManagementRequested += OpenBots;
            if (host.operators?.Sandboxes is { } control)
            {
                dashboard.SandboxStartRequested += (id, restart) => RunAction(async () =>
                {
                    var result = await (restart ? control.RestartAsync(id, serverStopping) : control.StartAsync(id, serverStopping));
                    return result.Message ?? result.ErrorCode ?? result.Status.ToString();
                });
                dashboard.SandboxDeleteRequested += sandbox => OpenDialog(new SandboxDeleteWindow(sandbox, control, serverStopping));
            }
            dashboard.PlayerDetailsRequested += player => OpenDialog(new PlayerDetailsWindow(player, host.operators?.Players, serverStopping));
            dashboard.ConsoleLogLevelChanged += level => host.viewModel.SetLogFilter(level, host.viewModel.LogFilter.Source, host.viewModel.LogFilter.Text);
            if (host.operators is not null)
            {
                dashboard.ModerationRequested += (player, ban) => RunAction(async () =>
                    string.Join(" ", (await host.operators.ModeratePlayer(player, ban, serverStopping)).Messages));
                dashboard.PlayerMoveRequested += (player, world) => RunAction(async () =>
                {
                    var result = await host.operators.MovePlayer(player, world, serverStopping);
                    return result.Applied ? GetText($"Player {player.Name} transferred to {world}.")
                        : FormatError(result.ErrorCode ?? "sandbox.transfer.failed");
                });
            }
        }

        private void ShowLogs() { workspace.Close(); dashboard.Desktop.SetVisible("logs", true); }

        private void ShowWorldLogs(WorldId world)
        {
            ShowLogs();
            if (latest is not null) dashboard.SelectConsole(world, latest.WorldContexts);
        }

        private void OpenDialog(OperatorWindow dialog)
        {
            Volatile.Write(ref nextIdleCapture, 0);
            currentDialog = dialog;
            dialog.Show();
            if (latest is not null) dialog.Update(latest);
        }

        private void FocusCommandLine()
        {
            ShowWorldLogs(WorldId.Primary);
            App.Focus(dashboard.CommandLine);
        }

        private void ToggleLogFollowing()
        {
            bool following = host.viewModel.ToggleFollowing();
            dashboard.Feedback.Text = following ? GetText("Log following enabled.") : GetText("Log following paused.");
            if (latest is not null) status.Text = BuildStatus(latest, following, host.viewModel.LogFilter);
            Volatile.Write(ref nextIdleCapture, 0);
        }

        private void SaveLayout() => dashboard.Feedback.Text = host.layoutStore.TrySave(Layout) ? GetText("Window layout saved.") : GetText("Window layout could not be saved.");

        private static void ShowKeyboardHelp() => OperatorWindow.Message(GetText("Vega keyboard"),
            GetText("F1 Help\nF2 Logs   F3 Filter   F5 Follow / pause\nCtrl+P Command palette   Tab Complete\nF10 Main menu   Ctrl+F5 Arrange window: arrows swap, Shift+arrows resize, Enter accepts, Esc cancels\nDouble-click title to maximize. Drag titles to swap windows or borders to resize.\nRight-click players, worlds and modules for actions."));

        private void OpenSettings()
        {
            var dialog = new RuntimeSettingsWindow(host.commands, host.operators?.SaveListenerDefaults, host.operators?.ChangeListenerPort, serverStopping);
            OpenDialog(dialog);
            dialog.LoadSettings();
        }

        private void Execute(string input)
        {
            if (dashboard.TryExecuteLayoutCommand(input, out var message, out bool save))
            {
                if (save) SaveLayout(); else dashboard.Feedback.Text = message;
                return;
            }
            RunAction(() => host.viewModel.ExecutePaletteAsync(input, serverStopping).AsTask());
        }

        private void RunAction(Func<Task<string>> action, TextBlock? output = null)
        {
            _ = Task.Run(async () =>
            {
                string result;
                try { result = await action().ConfigureAwait(false); }
                catch (Exception ex) { result = ex.Message; }
                if (!screenLifetime.IsCancellationRequested) App.Post(() =>
                {
                    if (output is null) dashboard.ShowCommandResult(result);
                    else output.Text = result;
                });
            });
        }

        private void CreateSandbox()
        {
            if (host.operators?.Sandboxes is { } control) OpenDialog(new SandboxCreateWindow(control.CreateAsync, serverStopping, host.operators.GetWorldDirectory()));
        }

        private void EditConfigs() => new ConfigEditorWindow(Path.GetDirectoryName(host.layoutStore.Path)!,
            App.Root.Bounds.Width, App.Root.Bounds.Height).Show();

        private void SelectLanguage(string? next)
        {
            if (next == host.layout.Language) return;
            var updated = dashboard.Desktop.Layout with { Language = next };
            if (!host.layoutStore.TrySave(updated))
            {
                dashboard.Feedback.Text = GetText("Could not save the interface language.");
                return;
            }
            host.layout = updated;
            host.commandDraft = dashboard.CommandLine.Text ?? string.Empty;
            LanguageChanged = true;
            screenLifetime.Cancel();
        }

        internal bool IsCaptureDue => Environment.TickCount64 >= Volatile.Read(ref nextIdleCapture);

        internal void Refresh(OperationsSnapshot captured)
        {
            latest = host.viewModel.Apply(captured);
            if (!latest.Server.IsNetworkReady)
            {
                inspection.Poll(null);
                var progress = host.startupProgress.Read();
                progressBar.IsVisible = progress.Fraction.HasValue;
                progressBar.Value = Math.Clamp(progress.Fraction ?? 0, 0, 1);
                startup.Text = GetText($"VEGA\nSERVER RUNTIME · STARTUP\n\nWORLD  {latest.Server.WorldName}\n{progress.Activity} {progress.Fraction:P0}\n{latest.Server.LifecycleStage} · elapsed {latest.Server.Uptime:g}");
                return;
            }
            menu.IsVisible = shortcuts.IsVisible = status.IsVisible = true;
            bool usable = IsTerminalSizeUsable(App.Root.Bounds.Width, App.Root.Bounds.Height);
            if (usable)
            {
                bool onDashboard = workspace.View is null;
                if (onDashboard) dashboard.Update(latest, host.viewModel.LogFilter);
                var target = onDashboard ? dashboard.RequestedConsole(host.viewModel.LogFilter, host.viewModel.IsFollowing)
                    : workspace.RemoteTarget;
                if (target is not null && !latest.WorldContexts.Any(w => w.Id == target.WorldId &&
                    w.Sandbox?.InstanceId == target.InstanceId && WorldConsoleTabs.IsLive(w))) target = null;
                var remote = inspection.Poll(target);
                workspace.Refresh(latest, remote, inspection.Completed);
                root.Content = workspace.View ?? dashboard.Desktop;
                if (workspace.View is null)
                {
                    if (!onDashboard) dashboard.Update(latest, host.viewModel.LogFilter);
                    dashboard.UpdateRemoteConsole(target, remote, inspection.Completed);
                    if (focusPending) { App.Focus(dashboard.CommandLine); focusPending = false; }
                }
            }
            else { inspection.Poll(null); root.Content = warning; }
            status.Text = BuildStatus(latest, host.viewModel.IsFollowing, host.viewModel.LogFilter);
            if (currentDialog?.IsOpen == true) currentDialog.Update(latest);
            else currentDialog = null;
            // Only the empty primary dashboard can sample telemetry at 1 Hz. Input is event-driven.
            if (host.layout.RefreshIntervalMilliseconds < 1000 && latest.Server.OnlinePlayers == 0 &&
                latest.WorldContexts.Count <= 1 && workspace.View is null && currentDialog is null)
                Volatile.Write(ref nextIdleCapture, Environment.TickCount64 + 1000);
        }

        private static string WindowTitle(string name) => name switch
        {
            "players" => GetText("Worlds / Players"), "performance" => GetText("Performance / TPS"), "logs" => GetText("Logs"),
            _ => GetText(char.ToUpperInvariant(name[0]) + name[1..])
        };

        private static string BuildStatus(
            OperationsSnapshot snapshot,
            bool isFollowing,
            OperationsLogFilter filter)
        {
            double current = snapshot.Server.TickRate.Current;
            string tps = "—";
            if (snapshot.Server.OnlinePlayers > 0)
            {
                string warning = current > 0 && current < MinimumHealthyTicksPerSecond ? GetText("LOW ") : "";
                tps = GetText($"{warning}{current:F1}/{TargetTicksPerSecond:F0} · avg {snapshot.Server.TickRate.AverageOneMinute:F1}");
            }
            string level = filter.MinimumLevel is { } minimum ? GetText(minimum.ToString()) : GetText("all");
            return GetText($"TPS {tps} · P {snapshot.Server.OnlinePlayers}/{snapshot.Server.MaximumPlayers} · {(isFollowing ? GetText("FOLLOW") : GetText("PAUSED"))} {level}");
        }
    }
}
