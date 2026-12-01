namespace Vega.Core.Modules;

/// <summary>
/// A plugin is either <c>ServerPlugins/Name.dll</c> or <c>ServerPlugins/Name/Name.dll</c>. Any other DLL in a plugin
/// folder is a dependency of that plugin. Folders starting with '.' (e.g. <c>.data</c>) are never plugins.
/// </summary>
internal static class ServerPluginLayout
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static IEnumerable<string> EnumeratePlugins(string root) =>
        Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateDirectories(root)
                .Where(static folder => !Path.GetFileName(folder).StartsWith('.'))
                .Select(MainAssembly)
                .Where(File.Exists))
            .Select(Path.GetFullPath);

    /// <summary>Maps a changed file or plugin folder to the plugin it belongs to, or null when it is not plugin content.</summary>
    public static string? PluginForChange(string root, string changed)
    {
        string full = Path.GetFullPath(changed);
        string? parent = Path.GetDirectoryName(full);
        if (parent is null) return null;
        bool isDll = full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        if (SamePath(parent, root))
        {
            if (isDll) return full;
            // A whole plugin folder was created, removed or renamed.
            string name = Path.GetFileName(full);
            return name.StartsWith('.') || Path.HasExtension(name) ? null : MainAssembly(full);
        }
        if (!isDll || Path.GetDirectoryName(parent) is not { } grandParent || !SamePath(grandParent, root) ||
            Path.GetFileName(parent).StartsWith('.')) return null;
        // ponytail: any DLL change in a plugin folder reloads the plugin; deeper folders (runtimes/...) are not watched.
        return MainAssembly(parent);
    }

    private static string MainAssembly(string folder) => Path.Combine(folder, Path.GetFileName(folder) + ".dll");

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), PathComparison);
}
