using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Scenes;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Vega.TerminalUI;

internal sealed class RoomCreateWindow : OperatorWindow
{
    internal RoomCreateWindow(string parent, Func<OperatorRoomRequest, CancellationToken, ValueTask<string>> create,
        CancellationToken stopping, VisibilityLayerSnapshot[]? templates = null) : base(GetText("L1 / New room"), 76)
    {
        var name = new TextBox();
        InitialFocus = name;
        templates ??= [];
        var sources = new List<string> { GetText("Existing area"), GetText("Schematic") };
        if (templates.Length > 0) sources.Add(GetText("Room template"));
        var source = new CyclingSelect<string>(sources, 0);
        var template = new CyclingSelect<string>(templates.Select(t => $"{t.Owner} · {t.Name}"), templates.Length == 0 ? -1 : 0);
        var file = new TextBox();
        var x = new TextBox();
        var y = new TextBox();
        var width = new TextBox("80");
        var height = new TextBox("40");
        var capacity = new TextBox("8");
        Body.Children.Add(new TextBlock(GetText("Shares time, physics and resources with the parent world.")).Wrap(true).Style(OperatorTheme.Muted));
        Field(GetText("Room name"), name);
        Field(GetText("Parent world"), new TextBlock(parent));
        Field(GetText("Room source"), source);
        var fields = new VStack();
        Body.Children.Add(fields);
        var templateRow = FieldRow(GetText("Room template"), template);
        var path = FieldRow(GetText("Schematic file"), FileField(file, Path.GetFullPath("schematics"), true));
        var origin = FieldRow(GetText("Tile origin (X Y)"), new HStack(new TextBlock("X "), x.MinWidth(8).MaxWidth(8), new TextBlock("  Y "), y.MinWidth(8).MaxWidth(8)));
        var dimensions = FieldRow(GetText("Size in tiles"), new HStack(width.MinWidth(8).MaxWidth(8), new TextBlock(" × "), height.MinWidth(8).MaxWidth(8)));
        Field(GetText("Player capacity"), capacity);
        var note = new TextBlock().Wrap(true);
        Body.Children.Add(note);
        source.SelectionChanged((_, _) => Refresh());
        Refresh();
        PrimaryAction(GetText("Create room"), () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Trim().Length > 48 || name.Text.Any(char.IsControl))
            { Feedback.Text = GetText("Enter a room name of up to 48 characters."); return; }
            if (!int.TryParse(capacity.Text, out int limit) || limit is < 1 or > 255)
            { Feedback.Text = GetText("Enter a capacity from 1 to 255."); return; }
            if (!int.TryParse(x.Text, out int left) || !int.TryParse(y.Text, out int top) || left < 0 || top < 0)
            { Feedback.Text = GetText("Enter two non-negative tile coordinates (X Y)."); return; }
            int w = 0, h = 0;
            if (source.SelectedIndex == 0 && (!int.TryParse(width.Text, out w) || !int.TryParse(height.Text, out h) || w < 4 || h < 5))
            { Feedback.Text = GetText("Choose a playable area at least 4 × 5 tiles, 40 tiles from the map edges."); return; }
            if (source.SelectedIndex == 1 && string.IsNullOrWhiteSpace(file.Text))
            { Feedback.Text = GetText("Select a .trschem file."); return; }
            var request = new OperatorRoomRequest(name.Text.Trim(), new(left, top, w, h), limit,
                source.SelectedIndex == 1 ? file.Text!.Trim() : null,
                source.SelectedIndex == 2 ? templates[template.SelectedIndex].Id : null);
            Submit(() => create(request, stopping).AsTask());
        });

        void Refresh()
        {
            fields.Children.Clear();
            if (source.SelectedIndex == 1) fields.Children.Add(path);
            if (source.SelectedIndex == 2) fields.Children.Add(templateRow);
            fields.Children.Add(origin);
            if (source.SelectedIndex == 0) fields.Children.Add(dimensions);
            note.Text = source.SelectedIndex == 0
                ? GetText("Reserves a free area until closed or the server stops. Tiles stay in place.")
                : source.SelectedIndex == 2
                ? GetText("Copies the layout only, without the game mode. World tiles will be replaced permanently.")
                : GetText("Creating this room overwrites world tiles. Closing it will not undo the paste.");
        }
    }
}
