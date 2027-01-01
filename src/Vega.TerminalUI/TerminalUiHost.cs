using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

public sealed record OperatorRoomRequest(string Name, SceneBounds Bounds, int Capacity, string? Schematic = null,
    VisibilityLayerId? Template = null);

public sealed record TerminalRoomActions(
    Func<OperatorRoomRequest, CancellationToken, ValueTask<string>> Create,
    Func<VisibilityLayerId, CancellationToken, ValueTask<string>> Close,
    Func<PlayerSnapshot, VisibilityLayerId?, VisibilityLayerId?, CancellationToken, ValueTask<string>> Move);

public sealed record TerminalUiOperatorServices(IPlayerGodModeOperations Players, ISandboxControlService? Sandboxes,
    Func<SandboxPlayerPresence, WorldId, CancellationToken, ValueTask<SandboxPlayerTransferResult>> MovePlayer,
    Func<PlayerSnapshot, bool, CancellationToken, ValueTask<OperationsActionResult>> ModeratePlayer,
    Func<int, int, string>? SaveListenerDefaults, Func<int, string>? ChangeListenerPort, Func<string> GetWorldDirectory)
{
    public Func<WorldId, Guid, SandboxInspectionRequest, CancellationToken, ValueTask<SandboxInspectionSnapshot?>>? InspectSandbox { get; init; }
    public TerminalRoomActions? Rooms { get; init; }
    public IWorldBotService? Bots { get; init; }
}

public sealed partial class TerminalUiHost : IDisposable
{
    private readonly OperationsDashboardViewModel viewModel;
    private readonly IOperatorPageSource? pages;
    private readonly ICommandCatalog? commandCatalog;
    private readonly IOperationsCommandService commands;
    private readonly TerminalUiOperatorServices? operators;
    private readonly IOperationsLogger logger;
    private readonly IStartupProgressReader startupProgress;
    private readonly TerminalUiLayoutStore layoutStore;
    private TerminalUiLayoutOptions layout;
    private string commandDraft = string.Empty;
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
        TerminalUiOperatorServices? operators = null, IOperatorPageSource? pages = null,
        OperationsLogLevel initialLogLevel = OperationsLogLevel.Information)
    {
        viewModel = new OperationsDashboardViewModel(snapshots, commands, unhandledCommands, initialLogLevel);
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
                ServerText("Terminal UI could not be started; the server will continue in plain mode."),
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
        try
        {
            var windowIsVisible = ConsoleWindowVisibility.CreateProbe();
            while (!shutdown.IsCancellationRequested && RunScreen(windowIsVisible, shutdown.Token)) { }
        }
        finally
        {
            Volatile.Write(ref running, 0);
            initialized.Set();
            Stopped?.Invoke(!shutdown.IsCancellationRequested);
        }
    }

    internal bool RunScreen(Func<bool> windowIsVisible, CancellationToken stopping)
    {
        using var language = UseDisplayLanguage(layout.Language);
        using var screenLifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        DashboardScreen? screen = null;
        Task? refreshLoop = null;
        try
        {
            screen = new DashboardScreen(this, screenLifetime);
            screen.BindControls();
            screen.App.Post(NotifyStarted);
            var token = screenLifetime.Token;
            refreshLoop = Task.Run(() => RefreshDashboardAsync(screen, windowIsVisible, token), token);
            screen.App.Run(token);
        }
        catch (OperationCanceledException) when (screenLifetime.IsCancellationRequested) { }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "terminal-ui", ServerText("Terminal UI stopped."), ex); }
        finally
        {
            screenLifetime.Cancel();
            try { refreshLoop?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            if (screen is not null)
            {
                if (!screen.LanguageChanged) layoutStore.TrySave(screen.Layout);
                screen.App.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        return screen?.LanguageChanged == true;
    }

    private void NotifyStarted()
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        Started?.Invoke(Environment.CurrentManagedThreadId);
        initialized.Set();
    }

    private async Task RefreshDashboardAsync(DashboardScreen screen, Func<bool> windowIsVisible, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(layout.RefreshIntervalMilliseconds));
        int refreshPending = 0;
        bool wasHidden = false;
        long nextWarning = 0;
        void LogRefreshFailure(Exception ex)
        {
            long now = Environment.TickCount64;
            if (now < Interlocked.Read(ref nextWarning)) return;
            Interlocked.Exchange(ref nextWarning, now + 5000);
            logger.Log(OperationsLogLevel.Warning, "terminal-ui", ServerText("Dashboard refresh failed."), ex);
        }
        do
        {
            if (!windowIsVisible())
            {
                wasHidden = true;
                continue;
            }
            if ((!wasHidden && !screen.IsCaptureDue) || Interlocked.Exchange(ref refreshPending, 1) != 0) continue;
            wasHidden = false;
            try
            {
                var snapshot = viewModel.Capture();
                screen.App.Post(() =>
                {
                    try { screen.Refresh(snapshot); }
                    catch (Exception ex) { LogRefreshFailure(ex); }
                    finally { Volatile.Write(ref refreshPending, 0); }
                });
            }
            catch (Exception ex) { LogRefreshFailure(ex); Volatile.Write(ref refreshPending, 0); }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    internal static bool IsTerminalSizeUsable(int width, int height) => width >= 72 && height >= 22;

    private sealed class WaitingStartupProgressReader : IStartupProgressReader
    {
        public static WaitingStartupProgressReader Instance { get; } = new();

        public StartupProgressSnapshot Read() => new(
            GetText("Loading Terraria world"),
            null,
            string.Empty,
            DateTimeOffset.UtcNow);
    }
}
