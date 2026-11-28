using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Vega.TerminalUI;

internal sealed class WorldFilePicker : OperatorWindow
{
    private readonly ListBox<string> entries = new();
    private readonly TextBox location = new();
    private readonly Action<string> select;
    private string directory;

    private readonly string pattern;

    internal WorldFilePicker(string worldDirectory, string? initial, Action<string> select, bool schematic = false)
        : base(schematic ? GetText("Select schematic (.trschem)") : GetText("Select source world (.wld)"))
    {
        this.select = select;
        pattern = schematic ? "*.trschem" : "*.wld";
        directory = worldDirectory;
        Field(GetText("Directory"), location);
        Body.Children.Add(new ScrollViewer(entries).MinHeight(6).MaxHeight(12));
        ActionButton(GetText("Go"), () => Navigate(location.Text ?? directory));
        ActionButton(GetText("Open"), Open);
        entries.KeyDown((_, e) =>
        {
            if (e.Key == TerminalKey.Enter && !e.Handled) { e.Handled = true; Open(); }
        });
        entries.PointerPressed((_, e) =>
        {
            if (e.Button == TerminalMouseButton.Left && e.ClickCount == 2)
            {
                entries.SelectedIndex = entries.Scroll.OffsetY + e.UiY - entries.Bounds.Y;
                e.Handled = true;
                Open();
            }
        });
        if (File.Exists(initial))
            Navigate(Path.GetDirectoryName(Path.GetFullPath(initial))!);
        else
            Navigate(directory, createIfMissing: true);
    }

    private void Navigate(string path, bool createIfMissing = false)
    {
        try
        {
            var target = new DirectoryInfo(path);
            if (createIfMissing) target.Create();
            var children = target.EnumerateDirectories().Select(d => d.Name + Path.DirectorySeparatorChar)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Concat(target.EnumerateFiles(pattern).Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase)).ToList();
            if (target.Parent is not null) children.Insert(0, "..");
            directory = target.FullName;
            location.Text = directory;
            entries.Items.Clear();
            entries.Items.AddRange(children);
            entries.SelectedIndex = children.Count == 0 ? -1 : 0;
            Feedback.Text = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { Feedback.Text = ex.Message; }
    }

    private void Open()
    {
        if ((uint)entries.SelectedIndex >= (uint)entries.Items.Count) return;
        string path = Path.GetFullPath(Path.Combine(directory, entries.Items[entries.SelectedIndex]));
        if (Directory.Exists(path)) Navigate(path);
        else if (File.Exists(path)) { select(path); Dialog.Close(); }
    }
}
