using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Sandboxes;

namespace Vega.TerminalUI;

internal sealed class SandboxCreateWindow : OperatorWindow
{
    internal SandboxCreateWindow(Func<SandboxCreateRequest, CancellationToken, ValueTask<SandboxOperationResult>> create, CancellationToken stopping, string worldDirectory) : base(GetText("Create sandbox"), 76)
    {
        var id = new TextBox();
        var name = new TextBox();
        var world = new TextBox();
        var schematic = new TextBox();
        var origin = new TextBox("100 100");
        SandboxPersistenceMode[] persistenceModes = [SandboxPersistenceMode.Persistent, SandboxPersistenceMode.Temporary, SandboxPersistenceMode.External];
        var persistence = new CyclingSelect<string>(persistenceModes.Select(mode => GetText(mode.ToString())), 0);
        SandboxSscMode[] characterModes = [SandboxSscMode.Disabled, SandboxSscMode.Inherit, SandboxSscMode.Isolated, SandboxSscMode.CopyOnEnter];
        var ssc = new CyclingSelect<string>(characterModes.Select(mode => GetText(mode.ToString())), 0);
        var capacity = new TextBox("8");
        var port = new TextBox();
        var building = new CyclingSelect<string>([GetText("On"), GetText("Off")], 0);
        var radius = new TextBox("0");
        Field(GetText("World ID"), id);
        Field(GetText("Display name"), name);
        Field(GetText("Source .wld"), new DockLayout { Content = world, Bottom = new Button(GetText("Browse")).Click(() =>
            new WorldFilePicker(worldDirectory, world.Text, selected => { world.Text = selected; world.CaretIndex = selected.Length; }).Show()) });
        Field(GetText("Schematic"), new DockLayout { Content = schematic, Bottom = new Button(GetText("Browse schematic")).Click(() =>
            new WorldFilePicker(Path.GetFullPath("schematics"), schematic.Text, selected => { schematic.Text = selected; schematic.CaretIndex = selected.Length; }, schematic: true).Show()) });
        Field(GetText("Tile origin (X Y)"), origin);
        Field(GetText("Persistence"), persistence);
        Field("SSC", ssc);
        Field(GetText("Player capacity"), capacity);
        Field(GetText("Port (optional)"), port);
        Field(GetText("Allow building"), building);
        Field(GetText("Spawn protection radius (0 = off)"), radius);
        ActionButton(GetText("Create"), () =>
        {
            if (!int.TryParse(radius.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int tiles) || tiles is < 0 or > 500)
            { Feedback.Text = GetText("Enter a spawn radius from 0 to 500 tiles."); return; }
            int? requestedPort = null;
            if ((port.Text ?? "").Trim().Length != 0)
            {
                if (!int.TryParse((port.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 1 or > 65535)
                { Feedback.Text = GetText("Enter a port from 1 to 65535."); return; }
                requestedPort = value;
            }
            if (!int.TryParse(capacity.Text?.Trim(), out int slots) || slots is < 1 or > 255)
            { Feedback.Text = GetText("Enter a capacity from 1 to 255."); return; }
            if (string.IsNullOrWhiteSpace(id.Text) || string.IsNullOrWhiteSpace(name.Text) ||
                string.IsNullOrWhiteSpace(world.Text) && string.IsNullOrWhiteSpace(schematic.Text))
            { Feedback.Text = GetText("Enter a world ID, display name and a .wld or .trschem file."); return; }

            SandboxSchematicBootstrap? placement = null;
            if (!string.IsNullOrWhiteSpace(schematic.Text))
            {
                if (persistenceModes[persistence.SelectedIndex] == SandboxPersistenceMode.External)
                { Feedback.Text = GetText("Select Persistent or Temporary for a schematic."); return; }
                var coordinates = (origin.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (coordinates.Length != 2 || !int.TryParse(coordinates[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(coordinates[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y))
                { Feedback.Text = GetText("Enter two non-negative tile coordinates (X Y)."); return; }
                placement = new(schematic.Text.Trim(), x, y);
            }
            var request = new SandboxCreateRequest(id.Text.Trim(), name.Text.Trim(), string.IsNullOrWhiteSpace(world.Text) ? null : world.Text.Trim(),
                persistenceModes[persistence.SelectedIndex], slots, new(SandboxAccessMode.Public), null,
                characterModes[ssc.SelectedIndex], new HashSet<string>(), requestedPort) { Schematic = placement, BuildProtection = new(building.SelectedIndex == 1, tiles > 0, tiles == 0 ? 20 : tiles) };
            Submit(async () =>
            {
                var result = await create(request, stopping);
                if (result.IsSuccess && result.Sandbox?.State == SandboxLifecycleState.Stopped)
                    return GetText($"Sandbox '{request.WorldId}' is stopped. Right-click its world row and choose Start.");
                return result.Message ?? result.ErrorCode ?? result.Status.ToString();
            });
        });
    }

}
