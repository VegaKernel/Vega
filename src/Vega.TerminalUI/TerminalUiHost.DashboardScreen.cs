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
    // Only the UI thread reads controls. The background sampler uses the last visible layout.
    private volatile bool moderationVisible;
    public bool IsModerationVisible => moderationVisible;

    // These controls and subscriptions belong to one language-specific screen.
    internal sealed class DashboardScreen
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
        private readonly TextBlock status = new(), endpoint = new(), serverName = new();
        private readonly ZStack header, footer;
        private bool? compact;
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

        internal DashboardScreen(TerminalUiHost host, CancellationTokenSource screenLifetime, TerminalInstance? terminal = null)
        {
            this.host = host;
            this.screenLifetime = screenLifetime;
            serverStopping = host.shutdown.Token;
            dashboard = new OperationsDashboardView(host.layout);
            dashboard.CommandLine.Text = host.commandDraft;
            header = Bar(new HStack(new TextBlock(" ◆ Vega ").Style(OperatorTheme.Brand), serverName, menu), endpoint);
            footer = Bar(shortcuts, status);
            root = new DockLayout(header, new VStack(startup, progressBar), footer);
            menu.IsVisible = header.IsVisible = footer.IsVisible = false;
            workspace = new OperatorPageWorkspace(host.pages, name => dashboard.Desktop.SetVisible(name, true),
                (input, output) => RunAction(() => host.viewModel.ExecutePaletteAsync(input, serverStopping).AsTask(), output),
                ShowWorldLogs);
            var background = new ZStack { root };
            background.Children.Add(new ModalShade { HorizontalAlignment = Align.Stretch, VerticalAlignment = Align.Stretch }.IsVisible(() => !root.HasFocusWithin && OperatorMenuKeys.InDialog(root.App?.FocusedElement, includePopups: false)));
            App = new TerminalApp(background, terminal, options: new TerminalAppOptions { HostKind = TerminalHostKind.Fullscreen });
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

        private static ZStack Bar(Visual left, TextBlock right) => new ZStack
        {
            new Canvas(ctx => ctx.FillRect(0, 0, ctx.Bounds.Width, 1, new System.Text.Rune(' '),
                Style.None.WithBackground(OperatorTheme.Bar))),
            new Grid().Columns(new ColumnDefinition { Width = GridLength.Star(1) }, new ColumnDefinition { Width = GridLength.Auto })
                .Cell(left, 0, 0).Cell(right.Style(OperatorTheme.Brand), 0, 1)
        }.MaxHeight(1);

        private void BuildMenu()
        {
            serverName.Style(OperatorTheme.Brand);
            var view = new MenuItem(GetText("View")).Items(TerminalUiLayoutOptions.WindowNames.Select(name =>
                new MenuItem(WindowTitle(name), () => { workspace.Close(); dashboard.Desktop.SetVisible(name, !dashboard.Desktop.IsWindowEnabled(name)); }))
                .Concat([MenuItem.Separator(), new MenuItem(GetText("Save layout"), SaveLayout), new MenuItem(GetText("Reset layout"), () => { dashboard.Desktop.Reset(); SaveLayout(); })]).ToArray());
            menu.Items.AddRange(
                new MenuItem(GetText("Worlds")).Items(new MenuItem(GetText("Worlds / Players"), () => ShowRoster(false)),
                    new MenuItem(GetText("L1 / New room"), CreateRoom) { IsEnabled = host.operators?.Rooms != null },
                    new MenuItem(GetText("L2 / New world"), CreateSandbox) { IsEnabled = host.operators?.Sandboxes != null },
                    new MenuItem(GetText("Save world checkpoint"), () => Execute("save")), workspace.Menu),
                new MenuItem(GetText("Players")).Items(new MenuItem(GetText("Players"), () => ShowRoster(true)),
                    new MenuItem(GetText("Manage bots…"), OpenBots) { IsEnabled = host.operators?.Bots != null }),
                new MenuItem(GetText("Console")).Items(new MenuItem(GetText("Command palette"), FocusCommandLine),
                    new MenuItem(GetText("Logs"), ShowLogs), new MenuItem(GetText("Filter"), OpenLogFilter),
                    new MenuItem(GetText("Auto-scroll"), ToggleLogFollowing),
                    new MenuItem(GetText("Modules"), () => { workspace.Close(); dashboard.Desktop.SetVisible("modules", true); }), view),
                new MenuItem(GetText("Settings")).Items(new MenuItem(GetText("Runtime settings…"), OpenSettings),
                    new MenuItem(GetText("Edit configurations…"), EditConfigs), TerminalUiLanguages.Menu(host.layout.Language, SelectLanguage)),
                new MenuItem(GetText("Help")).Items(new MenuItem(GetText("Keyboard"), ShowKeyboardHelp), new MenuItem(GetText("About"), () =>
                    OperatorWindow.Message("Vega", GetText("Vega is a Terraria server with plugins and isolated worlds.")))));
        }

        private void ShowRoster(bool players)
        {
            workspace.Close();
            dashboard.Desktop.SetVisible("players", true);
            dashboard.ShowPlayers(players);
        }

        private void CreateRoom()
        {
            if (host.operators?.Rooms is { } rooms)
                OpenDialog(new RoomCreateWindow(latest?.Server.WorldName ?? GetText("Primary world"), rooms.Create, serverStopping,
                    latest?.VisibilityLayers.Where(r => r.RoomBounds != null).ToArray() ?? []));
        }

        private void Back()
        {
            if (workspace.View != null) workspace.Close();
            else if (!dashboard.Desktop.Restore()) dashboard.ShowPlayers(false);
        }

        private void OpenLogFilter() => OpenDialog(new LogFilterWindow(host.viewModel));

        private void OpenBots()
        {
            if (host.operators?.Bots is { } bots) OpenDialog(new BotManagementWindow(bots, serverStopping));
        }

        private void BindShortcuts()
        {
            OperatorMenuKeys.Bind(App, menu);
            void Shortcut(string name, KeyGesture key, Action action) => root.AddCommand(new Command
            {
                Id = "Vega." + name, LabelMarkup = name, Gesture = key,
                CanExecute = target => menu.IsVisible && !OperatorMenuKeys.InDialog(target), Execute = _ => action()
            });
            Shortcut("Help", new(TerminalKey.F1), ShowKeyboardHelp);
            Shortcut("Room", new(TerminalKey.F2), CreateRoom);
            Shortcut("World", new(TerminalKey.F3), CreateSandbox);
            Shortcut("Players", new(TerminalKey.F4), () => ShowRoster(true));
            Shortcut("Console", new(TerminalKey.F6), FocusCommandLine);
            Shortcut("Filter", new(TerminalKey.F7), OpenLogFilter);
            Shortcut("Back", new(TerminalKey.Escape), Back);
            Shortcut("Follow", new(TerminalKey.F5), ToggleLogFollowing);
            Shortcut("Arrange", new(TerminalKey.F5, TerminalModifiers.Ctrl), dashboard.Desktop.ArrangeFocused);
            Shortcut("Command", new(TerminalChar.CtrlP, TerminalModifiers.Ctrl), FocusCommandLine);
            Shortcut("Menu", new(TerminalKey.F10), () => menu.OpenMenu());
        }

        private void UpdateBars(OperationsSnapshot snapshot)
        {
            int width = App.Root.Bounds.Width;
            bool narrow = width < 109;
            if (compact != narrow)
            {
                compact = narrow;
                shortcuts.Children.Clear();
                shortcuts.Spacing = narrow ? 1 : 3;
                void Key(string key, string caption, Action action) =>
                    shortcuts.Children.Add(new Button(narrow ? key : key + " " + caption).Click(action));
                Key("F1", GetText("Help"), ShowKeyboardHelp);
                Key("F2", GetText("Room L1"), CreateRoom);
                Key("F3", GetText("World L2"), CreateSandbox);
                Key("F4", GetText("Players"), () => ShowRoster(true));
                Key("F6", GetText("Console"), FocusCommandLine);
                Key("Esc", GetText("Back"), Back);
                serverName.IsVisible = !narrow;
            }
            string name = snapshot.Server.WorldName ?? snapshot.Server.ServerName;
            serverName.Text = "│ " + (name.Length > 16 ? name[..15] + "…" : name) + " ";
            endpoint.Text = narrow ? $" :{snapshot.Server.ListenerPort} " :
                $" ● {GetText("Online")}  :{snapshot.Server.ListenerPort}  {DateTime.Now:HH:mm} ";
            status.Text = BuildStatus(snapshot);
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
            dashboard.ToggleFollowRequested += ToggleLogFollowing;
            dashboard.EnableRoomCreation(host.operators?.Rooms != null);
            dashboard.RoomCreateRequested += CreateRoom;
            if (host.operators?.Rooms is { } rooms)
            {
                dashboard.RoomRemoveRequested += room => RunAction(() => rooms.Close(room.Id, serverStopping).AsTask());
                dashboard.RoomMoveRequested += (player, from, to) => RunAction(() =>
                    rooms.Move(player, from?.Id, to?.Id, serverStopping).AsTask());
            }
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
            dashboard.SetFollowing(following);
            Volatile.Write(ref nextIdleCapture, 0);
        }

        private void SaveLayout() => dashboard.Feedback.Text = host.layoutStore.TrySave(Layout) ? GetText("Window layout saved.") : GetText("Window layout could not be saved.");

        private static void ShowKeyboardHelp() => OperatorWindow.Message(GetText("Vega keyboard"),
            GetText("F2 Room L1   F3 World L2   F4 Players\nF5 Follow / pause   F6 Console   F7 Filter\nF10 Menu   Ctrl+P Command   Tab Complete   Esc Back\nCtrl+F5 Arrange windows. Arrows swap, Shift+arrows resize.\nDouble-click a title to maximize. Right-click a row for actions.\nDrag a player to a world or an operator room to move them."));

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
                host.moderationVisible = false;
                inspection.Poll(null);
                var progress = host.startupProgress.Read();
                progressBar.IsVisible = progress.Fraction.HasValue;
                progressBar.Value = Math.Clamp(progress.Fraction ?? 0, 0, 1);
                startup.Text = GetText($"VEGA\nSERVER RUNTIME · STARTUP\n\nWORLD  {latest.Server.WorldName}\n{progress.Activity} {progress.Fraction:P0}\n{latest.Server.LifecycleStage} · elapsed {latest.Server.Uptime:g}");
                return;
            }
            menu.IsVisible = header.IsVisible = footer.IsVisible = true;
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
            host.moderationVisible = usable && workspace.View is null && dashboard.Desktop.Visible(TerminalUiLayoutOptions.Moderation);
            UpdateBars(latest);
            dashboard.SetFollowing(host.viewModel.IsFollowing);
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

        private static string BuildStatus(OperationsSnapshot snapshot)
        {
            double current = snapshot.Server.TickRate.Current;
            int online = snapshot.Server.OnlinePlayers + snapshot.WorldContexts.Sum(w => w.Sandbox?.OnlinePlayers ?? 0);
            string tps = snapshot.Server.OnlinePlayers == 0 ? "—" :
                (current > 0 && current < MinimumHealthyTicksPerSecond ? "! " : "") + current.ToString("F1");
            return $" {online} {GetText("online")}   TPS {tps} ";
        }
    }
}
