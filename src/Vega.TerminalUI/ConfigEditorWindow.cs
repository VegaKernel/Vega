using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;

namespace Vega.TerminalUI;

internal sealed class ConfigEditorWindow
{
    private readonly string root;
    private readonly string groupOptions;
    private readonly TreeView tree = new();
    private readonly TextArea editor = new() { IsEnabled = false, AcceptTab = false, WordWrap = false };
    private readonly TextBlock title = new(GetText("Select a JSON file")), status = new();
    private TreeNode? current;
    private string original = "", initialEditorText = "";
    private readonly Dialog dialog = new() { IsModal = true, Padding = 1, Title = new TextBlock(GetText("Configuration files")) };

    internal ConfigEditorWindow(string directory, int width, int height, IEnumerable<string>? installedPlugins = null)
    {
        root = Path.GetFullPath(directory);
        groupOptions = Path.GetFullPath(Path.Combine(root, "..", "data", "ControlGroupOption.json"));
        dialog.Width = width - 2;
        dialog.Height = height - 2;
        var buttons = new HStack(new Button(GetText("Save")).Click(Save), new Button(GetText("Cancel edits")).Click(Cancel),
            new Button(GetText("Close")).Click(Close));
        var right = new DockLayout(title, new ScrollViewer(editor), new VStack(status, buttons));
        dialog.Content = new Grid()
            .Columns(new ColumnDefinition { Width = GridLength.Star(1) }, new ColumnDefinition { Width = GridLength.Star(2) })
            .Rows(new RowDefinition { Height = GridLength.Star(1) })
            .Cell(new ScrollViewer(tree), 0, 0).Cell(right, 0, 1);
        var server = new TreeNode(new TextBlock(GetText("Server"))) { IsExpanded = true };
        var plugins = new TreeNode(new TextBlock(GetText("Plugins"))) { IsExpanded = true };
        tree.Roots.Add(server);
        tree.Roots.Add(plugins);
        var pluginNodes = new SortedDictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);
        TreeNode Plugin(string name)
        {
            if (!pluginNodes.TryGetValue(name, out var node))
                pluginNodes[name] = node = new TreeNode(new TextBlock(name));
            return node;
        }
        try
        {
            if (Directory.Exists(root))
            {
                CheckPath(root);
                foreach (string name in installedPlugins ?? []) Plugin(name);
                foreach (var path in Directory.EnumerateFiles(root, "*.json").Order(StringComparer.OrdinalIgnoreCase))
                    AddFile(Path.GetFileName(path).Equals("auto-world-cleaner.json", StringComparison.OrdinalIgnoreCase)
                        ? Plugin("Vega.Modules.AutoWorldCleaner") : server, path);
                foreach (var path in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (IsLink(path)) continue;
                    if (Path.GetFileName(path).Equals("plugins", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var folder in Directory.EnumerateDirectories(path))
                            if (!IsLink(folder)) Fill(Plugin(Path.GetFileName(folder)), folder);
                    }
                    else AddDirectory(server, path);
                }
                if (File.Exists(groupOptions) && !IsLink(Path.GetDirectoryName(groupOptions)!))
                    AddFile(Plugin("ControlGroupOption"), groupOptions);
            }
        }
        catch (Exception ex) when (FileError(ex)) { status.Text = ex.Message; }
        foreach (var node in pluginNodes.Values) plugins.Children.Add(node);

        // TreeView updates its selection in its own key/pointer handler.
        tree.PointerReleased((_, _) => SelectFile());
        tree.KeyDown((_, _) => tree.App?.Post(SelectFile));
        dialog.KeyDown((_, e) =>
        {
            if (e.Key != TerminalKey.Escape || e.Handled) return;
            e.Handled = true;
            Close();
        });
    }

    internal void Show() => dialog.Show();

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static bool FileError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private void Fill(TreeNode parent, string path)
    {
        foreach (string directory in Directory.EnumerateDirectories(path).Order(StringComparer.OrdinalIgnoreCase))
            if (!IsLink(directory)) AddDirectory(parent, directory);
        foreach (string file in Directory.EnumerateFiles(path, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            AddFile(parent, file);
    }

    private void AddDirectory(TreeNode parent, string path)
    {
        var node = new TreeNode(new TextBlock(Path.GetFileName(path)));
        Fill(node, path);
        if (node.Children.Count > 0) parent.Children.Add(node);
    }

    private static void AddFile(TreeNode parent, string path)
    {
        if (!IsLink(path)) parent.Children.Add(new TreeNode(new TextBlock(Path.GetFileName(path))) { Data = path });
    }

    private void CheckPath(string path)
    {
        string boundary = path == groupOptions ? Path.GetDirectoryName(groupOptions)! : root;
        for (var entry = path; entry is not null; entry = Path.GetDirectoryName(entry))
        {
            if (IsLink(entry)) throw new IOException(GetText("Configuration path is a symbolic link."));
            if (entry == boundary) return;
        }
        throw new IOException(GetText("File is outside the configuration directory."));
    }

    private bool Dirty => current is not null && editor.Text != initialEditorText;

    private void SelectFile()
    {
        var selected = tree.SelectedNode;
        if (selected?.Data is not string path || selected == current) return;
        if (Dirty)
        {
            tree.TrySelectNode(current!);
            status.Text = GetText("Save or cancel the current edits first.");
            return;
        }
        try
        {
            CheckPath(path);
            original = File.ReadAllText(path);
            current = selected;
            editor.IsEnabled = true;
            editor.Text = original;
            initialEditorText = editor.Text ?? "";
            title.Text = Path.GetRelativePath(root, path);
            status.Text = "";
        }
        catch (Exception ex) when (FileError(ex))
        {
            current = null;
            editor.IsEnabled = false;
            editor.Text = original = initialEditorText = "";
            title.Text = Path.GetRelativePath(root, path);
            status.Text = ex.Message;
        }
    }

    private void Save()
    {
        if (current?.Data is not string path) return;
        string draft = editor.Text ?? "";
        try
        {
            using var json = JsonDocument.Parse(draft);
            CheckPath(path);
            if (File.ReadAllText(path) != original)
            {
                status.Text = GetText("File changed on disk. Cancel edits to reload.");
                return;
            }
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string saved = original.Contains("\r\n", StringComparison.Ordinal) ? draft.ReplaceLineEndings("\r\n") : draft;
            try
            {
                File.WriteAllText(temporary, saved);
                File.Replace(temporary, path, null);
            }
            finally { File.Delete(temporary); }
            original = saved;
            initialEditorText = draft;
            status.Text = GetText("Saved.");
        }
        catch (JsonException ex) { status.Text = GetText($"Invalid JSON at line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}."); }
        catch (Exception ex) when (FileError(ex)) { status.Text = ex.Message; }
    }

    private void Cancel()
    {
        if (current?.Data is not string path) return;
        try
        {
            CheckPath(path);
            editor.Text = original = File.ReadAllText(path);
            initialEditorText = editor.Text ?? "";
            status.Text = GetText("Edits cancelled.");
        }
        catch (Exception ex) when (FileError(ex))
        {
            editor.Text = original;
            status.Text = ex.Message;
        }
    }

    private void Close()
    {
        if (Dirty) status.Text = GetText("Save or cancel the current edits first.");
        else dialog.Close();
    }
}
