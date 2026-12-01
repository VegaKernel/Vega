namespace Vega.PluginSdk;

/// <summary>
/// Loads the named dependency assembly once into the server's shared, non-unloadable context instead of the plugin's
/// collectible context. Use it only for libraries that start static timers, threads or native resources (for example
/// SixLabors.ImageSharp), which otherwise keep an unloaded plugin in memory and require a server restart.
/// The plugin can still be reloaded; replacing the shared library itself requires a restart. If another plugin already
/// loaded a different major version or an older version, this plugin is rejected with an explicit error.
/// Usually generated from <c>&lt;PackageReference Include="..." VegaShared="true" /&gt;</c>.
/// </summary>
/// <param name="assemblyName">Simple assembly name, e.g. <c>SixLabors.ImageSharp</c>.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class VegaSharedDependencyAttribute(string assemblyName) : Attribute
{
    /// <summary>Simple name of the shared dependency assembly.</summary>
    public string AssemblyName { get; } = assemblyName;
}
