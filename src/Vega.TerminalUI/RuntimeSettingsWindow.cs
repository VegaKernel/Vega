using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal sealed class RuntimeSettingsWindow : OperatorWindow
{
    private readonly TextBlock status = new();
    private readonly TextBlock settings = new();
    private Action<ServerDashboardSnapshot>? initializeFields;
    private readonly Action<string> execute;

    internal RuntimeSettingsWindow(IOperationsCommandService commands, Func<int, int, string>? saveListener,
        Func<int, string>? changeListenerPort, CancellationToken stopping) : base(GetText("Runtime settings"))
    {
        Body.Children.Add(status);
        Body.Children.Add(new ScrollViewer(settings).MinHeight(5).MaxHeight(8));
        execute = action => Submit(async () =>
        {
            var result = await commands.ExecuteAsync("config " + action, stopping);
            return result.Messages.Count > 0 ? string.Join(Environment.NewLine, result.Messages) : result.ErrorCode ?? result.Status.ToString();
        });
        if (saveListener is not null)
        {
            var port = new TextBox();
            var slots = new TextBox();
            Field(GetText("Port"), port);
            Field(GetText("Max players"), slots);
            initializeFields = server => { port.Text = server.ListenerPort.ToString(); slots.Text = server.MaximumPlayers.ToString(); };
            var apply = new Button(GetText("Apply port now")).Click(() =>
            {
                if (!int.TryParse(port.Text, out int value) || value is < 1 or > 65535)
                { Feedback.Text = GetText("Enter a port from 1 to 65535."); return; }
                if (changeListenerPort is not null) Submit(() => Task.FromResult(changeListenerPort(value)));
            });
            apply.IsEnabled = changeListenerPort is not null;
            var save = new Button(GetText("Save for restart")).Click(() =>
            {
                if (!int.TryParse(port.Text, out int value) || !int.TryParse(slots.Text, out int maximum))
                { Feedback.Text = GetText("Enter the port and maximum players."); return; }
                Submit(() => Task.FromResult(saveListener(value, maximum)));
            });
            Body.Children.Add(new HStack(apply, save));
        }
        foreach (string action in new[] { "show", "validate", "reload" })
            ActionButton(action switch { "show" => GetText("Show"), "validate" => GetText("Validate"), _ => GetText("Reload") }, () => execute(action));
    }

    internal void LoadSettings() => execute("show");

    protected override void ShowResult(string text)
    {
        settings.Text = text;
        Feedback.Text = "";
    }

    internal override void Update(OperationsSnapshot snapshot)
    {
        initializeFields?.Invoke(snapshot.Server);
        initializeFields = null;
        status.Text = GetText($"Port: {snapshot.Server.ListenerPort}   Players: {snapshot.Server.OnlinePlayers}/{snapshot.Server.MaximumPlayers}");
    }
}
