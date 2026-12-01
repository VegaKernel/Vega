using System.Reflection;
using System.Runtime.Loader;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Modules;

/// <summary>
/// Process-wide, non-collectible home for plugin dependencies declared with VegaSharedDependencyAttribute.
/// The first plugin that needs a shared assembly loads it; later plugins reuse it when the major version matches and
/// the loaded version is not older than the one they were built against.
/// </summary>
internal static class SharedPluginDependencies
{
    private static readonly AssemblyLoadContext context = new("Vega.SharedPluginDependencies", isCollectible: false);
    private static readonly Dictionary<string, Assembly> loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock gate = new();

    // ponytail: a shared library's own dependencies resolve only from the default context; extend if a real library needs it.
    public static Assembly Load(AssemblyName requested, string? path, string plugin)
    {
        string name = requested.Name ?? throw new ArgumentException("Assembly name is required.", nameof(requested));
        lock (gate)
        {
            if (loaded.TryGetValue(name, out Assembly? existing))
            {
                Version have = existing.GetName().Version ?? new();
                Version want = requested.Version ?? new();
                if (have.Major == want.Major && have >= want) return existing;
                throw new FileLoadException(GetText(
                    $"Plugin '{plugin}' requires shared dependency {name} {want}, but {name} {have} is already loaded by another plugin. Restart the server to change a shared dependency."));
            }
            if (path is null || !File.Exists(path))
                throw new FileNotFoundException(GetText($"Shared dependency {name} of plugin '{plugin}' was not found next to the plugin."), path);
            // Read into memory so the plugin folder can still be replaced while the server runs.
            using var stream = new MemoryStream(File.ReadAllBytes(path), writable: false);
            Assembly assembly = context.LoadFromStream(stream);
            loaded[name] = assembly;
            return assembly;
        }
    }
}
