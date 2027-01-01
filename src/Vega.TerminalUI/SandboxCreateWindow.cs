using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed class SandboxCreateWindow : OperatorWindow
{
    internal SandboxCreateWindow(Func<SandboxCreateRequest, CancellationToken, ValueTask<SandboxOperationResult>> create, CancellationToken stopping, string worldDirectory) : base(GetText("L2 / New world"), 76)
    {
        var id = new TextBox();
        var name = new TextBox();
        InitialFocus = name;
        var world = new TextBox();
        var schematic = new TextBox();
        var origin = new TextBox("100 100");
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
        Body.Children.Add(new TextBlock(GetText("Separate process with its own clock and saves.")).Wrap(true).Style(OperatorTheme.Muted));
        Field(GetText("Display name"), name);
        Field(GetText("World ID"), id);
        Field(GetText("World source"), source);
        var fields = new VStack();
        Body.Children.Add(fields);
        var worldRow = FieldRow(GetText("Source .wld"), FileField(world, worldDirectory, false));
        var schematicRow = FieldRow(GetText("Schematic file"), FileField(schematic, Path.GetFullPath("schematics"), true));
        var originRow = FieldRow(GetText("Tile origin (X Y)"), origin);
        var sizeRow = FieldRow(GetText("World size"), size);
        var difficultyRow = FieldRow(GetText("Difficulty"), difficulty);
        var evilRow = FieldRow(GetText("World evil"), evil);
        var seedRow = FieldRow(GetText("Seed"), seed);
        void RefreshSource()
        {
            // XenoAtom also traverses focusable descendants of hidden rows on Tab.
            fields.Children.Clear();
            switch (source.SelectedIndex)
            {
                case 0: fields.Children.Add(worldRow); break;
                case 1: fields.Children.AddRange(schematicRow, originRow); break;
                case 2: fields.Children.AddRange(sizeRow, difficultyRow, evilRow, seedRow); break;
            }
            if (source.SelectedIndex != 0 && persistence.SelectedIndex == 2) persistence.SelectedIndex = 0;
        }
        source.SelectionChanged((_, _) => RefreshSource());
        RefreshSource();
        Field(GetText("Persistence"), persistence);
        Field(GetText("SSC characters"), ssc);
        Field(GetText("Player capacity"), capacity);
        Field(GetText("Allow building"), building);
        Field(GetText("Spawn protection"), new HStack(radius.MinWidth(7).MaxWidth(7), new TextBlock(GetText(" tiles · 0 disables protection"))));
        Body.Children.Add(new TextBlock(GetText("Automatic port. Start the world manually.")).Wrap(true).Style(OperatorTheme.Muted));
        PrimaryAction(GetText("Create world"), () =>
        {
            if (!int.TryParse(radius.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int tiles) || tiles is < 0 or > BuildProtectionState.MaximumSpawnRadius)
            { Feedback.Text = GetText("Enter a spawn radius from 0 to 1000 tiles."); return; }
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
    }
}
