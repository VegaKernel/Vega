using System.Diagnostics;
using System.Reflection;
using System.Text;
using Vega.Runtime;

var processStartedAt = Stopwatch.GetTimestamp();

var assemblyCache = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
string[] assemblyDirectories =
[
    Path.Combine(AppContext.BaseDirectory, "libs"),
    Path.Combine(AppContext.BaseDirectory, "ServerPlugins")
];
string[] assemblyExtensions = [".dll", ".exe"];
System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += ResolveFromRuntimeDirectories;

// Install UTF-8 before the log sink captures stdout/stderr. Terraria switches the
// console code page during startup, but an existing TextWriter keeps its encoder.
Encoding? previousOutput = null;
if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected)
{
    try
    {
        var output = Console.OutputEncoding;
        if (output.CodePage != Encoding.UTF8.CodePage)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            previousOutput = output;
        }
    }
    catch (IOException) { } // The terminal may already be detached.
}

try { return RuntimeHost.Run(args, processStartedAt); }
finally
{
    if (previousOutput is not null)
    {
        try { Console.OutputEncoding = previousOutput; }
        catch (IOException) { }
    }
}

Assembly? ResolveFromRuntimeDirectories(System.Runtime.Loader.AssemblyLoadContext context, AssemblyName assemblyName)
{
    if (assemblyName.Name is null)
    {
        return null;
    }

    if (assemblyCache.TryGetValue(assemblyName.Name, out var cached))
    {
        return cached;
    }

    foreach (string directory in assemblyDirectories)
    {
        foreach (string extension in assemblyExtensions)
        {
            string path = Path.Combine(directory, assemblyName.Name + extension);
            if (!File.Exists(path))
            {
                continue;
            }

            Assembly assembly = context.LoadFromAssemblyPath(path);
            assemblyCache[assemblyName.Name] = assembly;
            return assembly;
        }
    }

    return null;
}
