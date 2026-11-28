using System.Globalization;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Vega.Contracts.Sandboxes;

namespace Vega.TerminalUI;

internal sealed class SandboxCreateWindow : OperatorWindow
{
    internal SandboxCreateWindow(Func<SandboxCreateRequest, CancellationToken, ValueTask<SandboxOperationResult>> create, CancellationToken stopping) : base("Create sandbox", 76, 24)
    {
        var id = Field(1, "");
        var name = Field(2, "");
        var world = Field(4, "");
        world.Width = Dim.Fill(14);
        var persistence = Choices(6, "Persistent", "Temporary", "External");
        var ssc = Choices(7, "Disabled", "Inherit", "Isolated", "CopyOnEnter");
        var capacity = Field(9, "8");
        var port = Field(10, "");
        Add(LabelAt(1, "World ID"), id, LabelAt(2, "Display name"), name,
            LabelAt(4, "Source .wld"), world, LabelAt(6, "Persistence"), persistence,
            LabelAt(7, "SSC"), ssc, LabelAt(9, "Player capacity"), capacity, LabelAt(10, "Port (optional)"), port);
        var browse = ActionButton(0, 4, "_Browse", () =>
        {
            using var picker = new OpenDialog { Title = "Select source world (.wld)", OpenMode = OpenMode.File, MustExist = true };
            App!.Run(picker);
            if (!picker.Canceled) world.Text = picker.Path;
        });
        browse.X = Pos.AnchorEnd(13);
        ActionButton(19, 12, "_Create", () =>
        {
            int? requestedPort = null;
            if (port.Text.Trim().Length != 0)
            {
                if (!int.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 1 or > 65535)
                { Feedback.Text = "Enter a port from 1 to 65535."; return; }
                requestedPort = value;
            }
            if (!int.TryParse(capacity.Text.Trim(), out int slots) || slots is < 1 or > 255)
            { Feedback.Text = "Enter a capacity from 1 to 255."; return; }
            if (string.IsNullOrWhiteSpace(id.Text) || string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(world.Text))
            { Feedback.Text = "Enter a world ID, display name and source .wld path."; return; }

            var request = new SandboxCreateRequest(id.Text.Trim(), name.Text.Trim(), world.Text.Trim(),
                Enum.Parse<SandboxPersistenceMode>(persistence.Text), slots, new(SandboxAccessMode.Public), null,
                Enum.Parse<SandboxSscMode>(ssc.Text), new HashSet<string>(), requestedPort);
            Submit(async () =>
            {
                var result = await create(request, stopping);
                if (result.IsSuccess && result.Sandbox?.State == SandboxLifecycleState.Stopped)
                    return $"Sandbox '{request.WorldId}' is stopped. Right-click its world row and choose Start.";
                return result.Message ?? result.ErrorCode ?? result.Status.ToString();
            });
        });
    }

    private static TextField Field(int y, string text) => new() { X = 19, Y = y, Width = Dim.Fill(2), Text = text };
}
