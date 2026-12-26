using System.Reflection;
using System.Runtime.Loader;
using Vega.Contracts.Modules;
using Vega.PluginSdk;
using Vega.PluginSerialization;
using System.Text.Json;

namespace Vega.Core.Modules;

internal sealed class ServerPluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver resolver;
    private readonly IReadOnlyDictionary<string, Assembly> sharedAssemblies;
    private readonly string pluginDirectory;

    public ServerPluginLoadContext(string pluginPath)
        : base($"Vega.ServerPlugin:{Path.GetFileNameWithoutExtension(pluginPath)}", isCollectible: true)
    {
        resolver = new AssemblyDependencyResolver(pluginPath);
        Assembly contractsAssembly = typeof(IHotReloadableVegaModule).Assembly;
        Assembly pluginSdkAssembly = typeof(VegaPlugin).Assembly;
        sharedAssemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase)
        {
            [contractsAssembly.GetName().Name!] = contractsAssembly,
            [pluginSdkAssembly.GetName().Name!] = pluginSdkAssembly,
        };
        pluginDirectory = Path.GetDirectoryName(pluginPath)!;
    }

    internal IPluginJson CreateJsonSerializer()
    {
        var assembly = LoadFromAssemblyPath(typeof(PluginJsonSerializer).Assembly.Location);
        var implementation = assembly.GetType(typeof(PluginJsonSerializer).FullName!, throwOnError: true)!;
        return (IPluginJson)Activator.CreateInstance(implementation, new PluginJsonSerializer())!;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // A private copy isolates serializer reflection caches and lets plugin DTOs
        // and their JSON attributes share the same assembly identity.
        if (assemblyName.Name == "System.Text.Json")
            return LoadFromAssemblyPath(typeof(JsonSerializer).Assembly.Location);
        // HTTP JSON extensions expose JsonTypeInfo<T> and JsonSerializerOptions
        // in their signatures. They must resolve to the plugin's own JSON types.
        if (assemblyName.Name == "System.Net.Http.Json")
            return LoadFromAssemblyPath(typeof(System.Net.Http.Json.HttpContentJsonExtensions).Assembly.Location);

        if (assemblyName.Name is not null
            && sharedAssemblies.TryGetValue(assemblyName.Name, out Assembly? sharedAssembly))
        {
            return sharedAssembly;
        }

        string? path = resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null && assemblyName.Name is not null)
        {
            string adjacent = Path.Combine(pluginDirectory, assemblyName.Name + ".dll");
            if (File.Exists(adjacent))
            {
                path = adjacent;
            }
        }
        if (path is null)
        {
            return null;
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return LoadFromStream(stream);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
