using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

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
        var isolation = new CyclingSelect<string>(["Level 1", "Level 2"], 1);
        var source = new CyclingSelect<string>([GetText("World file"), GetText("Schematic"), GetText("Generate world")], 0);
        var size = new CyclingSelect<string>([GetText("Small"), GetText("Medium"), GetText("Large")], 0);
        var difficulty = new CyclingSelect<string>([GetText("Classic"), GetText("Expert"), GetText("Master"), GetText("Journey")], 0);
        var evil = new CyclingSelect<string>([GetText("Random"), GetText("Corruption"), GetText("Crimson")], 0);
        var seed = new TextBox();
        SandboxPersistenceMode[] persistenceModes = [SandboxPersistenceMode.Persistent, SandboxPersistenceMode.Temporary, SandboxPersistenceMode.External];
        var persistence = new CyclingSelect<string>(persistenceModes.Select(mode => GetText(mode.ToString())), 0);
        SandboxSscMode[] characterModes = [SandboxSscMode.Disabled, SandboxSscMode.Inherit, SandboxSscMode.Isolated, SandboxSscMode.CopyOnEnter];
        var ssc = new CyclingSelect<string>(characterModes.Select(mode => GetText(mode.ToString())), 0);
        var capacity = new TextBox("8");
        var building = new CyclingSelect<string>([GetText("On"), GetText("Off")], 0);
        var radius = new TextBox("0");
        Field(GetText("World ID"), id);
        Field(GetText("Display name"), name);
        Field(GetText("Isolation level"), isolation);
        Field(GetText("World source"), source);
        var worldRow = Field(GetText("Source .wld"), new DockLayout { Content = world, Bottom = new Button(GetText("Browse")).Click(() =>
            new WorldFilePicker(worldDirectory, world.Text, selected => { world.Text = selected; world.CaretIndex = selected.Length; }).Show()) });
        var schematicRow = Field(GetText("Schematic file"), new DockLayout { Content = schematic, Bottom = new Button(GetText("Browse schematic")).Click(() =>
            new WorldFilePicker(Path.GetFullPath("schematics"), schematic.Text, selected => { schematic.Text = selected; schematic.CaretIndex = selected.Length; }, schematic: true).Show()) });
        var originRow = Field(GetText("Tile origin (X Y)"), origin);
        var sizeRow = Field(GetText("World size"), size);
        var difficultyRow = Field(GetText("Difficulty"), difficulty);
        var evilRow = Field(GetText("World evil"), evil);
        var seedRow = Field(GetText("Seed"), seed);
        void RefreshSource()
        {
            worldRow.IsVisible = source.SelectedIndex == 0;
            schematicRow.IsVisible = originRow.IsVisible = source.SelectedIndex == 1;
            sizeRow.IsVisible = difficultyRow.IsVisible = evilRow.IsVisible = seedRow.IsVisible = source.SelectedIndex == 2;
            if (source.SelectedIndex != 0 && persistence.SelectedIndex == 2) persistence.SelectedIndex = 0;
        }
        source.SelectionChanged((_, _) => RefreshSource());
        RefreshSource();
        var persistenceRow = Field(GetText("Persistence"), persistence);
        var sscRow = Field("SSC", ssc);
        Field(GetText("Player capacity"), capacity);
        Field(GetText("Allow building"), building);
        Field(GetText("Spawn protection radius (0 = off)"), radius);
        var createButton = ActionButton(GetText("Create"), () =>
        {
            if (!int.TryParse(radius.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int tiles) || tiles is < 0 or > BuildProtectionState.MaximumSpawnRadius)
            { Feedback.Text = GetText("Enter a spawn radius from 0 to 1000 tiles."); return; }
            if (isolation.SelectedIndex == 0)
            { Feedback.Text = GetText("Level 1 scenes do not support independent world simulation. Select Level 2."); return; }
            if (!int.TryParse(capacity.Text?.Trim(), out int slots) || slots is < 1 or > 255)
            { Feedback.Text = GetText("Enter a capacity from 1 to 255."); return; }
            if (string.IsNullOrWhiteSpace(id.Text) || string.IsNullOrWhiteSpace(name.Text) ||
                source.SelectedIndex == 0 && string.IsNullOrWhiteSpace(world.Text) ||
                source.SelectedIndex == 1 && string.IsNullOrWhiteSpace(schematic.Text))
            { Feedback.Text = GetText("Enter a world ID, display name and the selected source."); return; }
            if (source.SelectedIndex != 0 && persistenceModes[persistence.SelectedIndex] == SandboxPersistenceMode.External)
            { Feedback.Text = GetText("Select Persistent or Temporary for generated worlds."); return; }

            SandboxSchematicBootstrap? placement = null;
            if (source.SelectedIndex == 1)
            {
                if (persistenceModes[persistence.SelectedIndex] == SandboxPersistenceMode.External)
                { Feedback.Text = GetText("Select Persistent or Temporary for a schematic."); return; }
                var coordinates = (origin.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (coordinates.Length != 2 || !int.TryParse(coordinates[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x) ||
                    !int.TryParse(coordinates[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y))
                { Feedback.Text = GetText("Enter two non-negative tile coordinates (X Y)."); return; }
                placement = new(schematic.Text!.Trim(), x, y);
            }
            var request = new SandboxCreateRequest(id.Text.Trim(), name.Text.Trim(), source.SelectedIndex == 0 ? world.Text!.Trim() : null,
                persistenceModes[persistence.SelectedIndex], slots, new(SandboxAccessMode.Public), null,
                characterModes[ssc.SelectedIndex], new HashSet<string>()) { Schematic = placement,
                    Generation = source.SelectedIndex == 2 ? new(size.SelectedIndex + 1, difficulty.SelectedIndex, evil.SelectedIndex - 1, seed.Text ?? "") : null,
                    BuildProtection = new(building.SelectedIndex == 1, tiles > 0, tiles == 0 ? 20 : tiles) };
            Submit(async () =>
            {
                var result = await create(request, stopping);
                if (result.IsSuccess && result.Sandbox?.State == SandboxLifecycleState.Stopped)
                    return GetText($"Sandbox '{request.WorldId}' is stopped. Right-click its world row and choose Start.");
                return result.Message ?? result.ErrorCode ?? result.Status.ToString();
            });
        });
        isolation.SelectionChanged((_, _) =>
        {
            bool process = isolation.SelectedIndex == 1;
            int selected = Math.Clamp(source.SelectedIndex, 0, process ? 2 : 1);
            source.Items.Clear();
            source.Items.AddRange(process ? [GetText("World file"), GetText("Schematic"), GetText("Generate world")] : [GetText("World file"), GetText("Schematic")]);
            source.SelectedIndex = selected;
            persistenceRow.IsVisible = sscRow.IsVisible = process;
            createButton.IsEnabled = process;
            Feedback.Text = process ? "" : GetText("Level 1 scenes do not support independent world simulation. Select Level 2.");
            RefreshSource();
        });
    }

}
