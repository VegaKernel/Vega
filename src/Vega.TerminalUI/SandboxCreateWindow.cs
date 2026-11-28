using System.Globalization;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Sandboxes;

namespace Vega.TerminalUI;

internal sealed class SandboxCreateWindow : OperatorWindow
{
    internal SandboxCreateWindow(Func<SandboxCreateRequest, CancellationToken, ValueTask<SandboxOperationResult>> create, CancellationToken stopping, string worldDirectory) : base("Create sandbox", 76)
    {
        var id = new TextBox();
        var name = new TextBox();
        var world = new TextBox();
        var schematic = new TextBox();
        var origin = new TextBox("100 100");
        var persistence = new CyclingSelect<SandboxPersistenceMode>([SandboxPersistenceMode.Persistent, SandboxPersistenceMode.Temporary, SandboxPersistenceMode.External], 0);
        var ssc = new CyclingSelect<SandboxSscMode>([SandboxSscMode.Disabled, SandboxSscMode.Inherit, SandboxSscMode.Isolated, SandboxSscMode.CopyOnEnter], 0);
        var capacity = new TextBox("8");
        var port = new TextBox();
        Field("World ID", id);
        Field("Display name", name);
        Field("Source .wld", new DockLayout { Content = world, Bottom = new Button("Browse").Click(() =>
            new WorldFilePicker(worldDirectory, world.Text, selected => { world.Text = selected; world.CaretIndex = selected.Length; }).Show()) });
        Field("Schematic", new DockLayout { Content = schematic, Bottom = new Button("Browse schematic").Click(() =>
            new WorldFilePicker(Path.GetFullPath("schematics"), schematic.Text, selected => { schematic.Text = selected; schematic.CaretIndex = selected.Length; }, schematic: true).Show()) });
        Field("Tile origin (X Y)", origin);
        Field("Persistence", persistence);
        Field("SSC", ssc);
        Field("Player capacity", capacity);
        Field("Port (optional)", port);
        ActionButton("Create", () =>
        {
            int? requestedPort = null;
            if ((port.Text ?? "").Trim().Length != 0)
            {
                if (!int.TryParse((port.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 1 or > 65535)
                { Feedback.Text = "Enter a port from 1 to 65535."; return; }
                requestedPort = value;
            }
            if (!int.TryParse(capacity.Text?.Trim(), out int slots) || slots is < 1 or > 255)
            { Feedback.Text = "Enter a capacity from 1 to 255."; return; }
            if (string.IsNullOrWhiteSpace(id.Text) || string.IsNullOrWhiteSpace(name.Text) ||
                string.IsNullOrWhiteSpace(world.Text) && string.IsNullOrWhiteSpace(schematic.Text))
            { Feedback.Text = "Enter a world ID, display name and a .wld or .trschem file."; return; }

            SandboxSchematicBootstrap? placement = null;
            if (!string.IsNullOrWhiteSpace(schematic.Text))
            {
                if (persistence.Items[persistence.SelectedIndex] == SandboxPersistenceMode.External)
                { Feedback.Text = "Select Persistent or Temporary for a schematic."; return; }
                var coordinates = (origin.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (coordinates.Length != 2 || !int.TryParse(coordinates[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(coordinates[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y))
                { Feedback.Text = "Enter two non-negative tile coordinates (X Y)."; return; }
                placement = new(schematic.Text.Trim(), x, y);
            }
            var request = new SandboxCreateRequest(id.Text.Trim(), name.Text.Trim(), string.IsNullOrWhiteSpace(world.Text) ? null : world.Text.Trim(),
                persistence.Items[persistence.SelectedIndex], slots, new(SandboxAccessMode.Public), null,
                ssc.Items[ssc.SelectedIndex], new HashSet<string>(), requestedPort) { Schematic = placement };
            Submit(async () =>
            {
                var result = await create(request, stopping);
                if (result.IsSuccess && result.Sandbox?.State == SandboxLifecycleState.Stopped)
                    return $"Sandbox '{request.WorldId}' is stopped. Right-click its world row and choose Start.";
                return result.Message ?? result.ErrorCode ?? result.Status.ToString();
            });
        });
    }

}
