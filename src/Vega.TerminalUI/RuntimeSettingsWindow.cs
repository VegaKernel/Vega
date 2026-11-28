using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Terminal.Gui.Editor;
using Terminal.Gui.Editor.Document;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal sealed class RuntimeSettingsWindow : OperatorWindow
{
    private readonly Label status = LabelAt(0);
    private readonly Editor settings = new()
    {
        X = 1, Y = 2, Width = Dim.Fill(1), Height = 6, ReadOnly = true,
        GutterOptions = GutterOptions.None, Document = new TextDocument(string.Empty),
        ViewportSettings = ViewportSettingsFlags.HasScrollBars
    };

    internal RuntimeSettingsWindow(IOperationsCommandService commands, Func<int, int, string>? saveListener, CancellationToken stopping) : base("Runtime settings")
    {
        Add(status, settings);
        if (saveListener is not null)
        {
            var port = new TextField { X = 7, Y = 9, Width = 7 };
            var slots = new TextField { X = 33, Y = 9, Width = 6 };
            Add(LabelAt(9, "Port"), port, new Label { X = 18, Y = 9, Text = "Max players" }, slots);
            ActionButton(41, 9, "Save for restart", () =>
            {
                if (!int.TryParse(port.Text, out int value) || !int.TryParse(slots.Text, out int maximum))
                { Feedback.Text = "Enter the port and maximum players."; return; }
                Submit(() => Task.FromResult(saveListener(value, maximum)));
            });
            initializeFields = server => { port.Text = server.ListenerPort.ToString(); slots.Text = server.MaximumPlayers.ToString(); };
        }
        void Run(string action) => Submit(async () =>
        {
            var result = await commands.ExecuteAsync("config " + action, stopping);
            return result.Messages.Count > 0 ? string.Join(Environment.NewLine, result.Messages) : result.ErrorCode ?? result.Status.ToString();
        });
        ActionButton(1, 11, "_Show", () => Run("show"));
        ActionButton(14, 11, "_Validate", () => Run("validate"));
        ActionButton(32, 11, "_Reload", () => Run("reload"));
        Run("show");
    }

    protected override void ShowResult(string text)
    {
        settings.Document!.Text = text;
        settings.SetNeedsDraw();
        Feedback.Text = "";
    }

    private Action<ServerDashboardSnapshot>? initializeFields;

    protected override void UpdateState(OperationsSnapshot snapshot)
    {
        initializeFields?.Invoke(snapshot.Server);
        initializeFields = null;
        status.Text = $"Port: {snapshot.Server.ListenerPort}   Players: {snapshot.Server.OnlinePlayers}/{snapshot.Server.MaximumPlayers}";
    }
}
