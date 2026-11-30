namespace Vega.PluginSdk;

/// <summary>Declares the major and minor Vega plugin API versions required by the annotated plugin class.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ApiVersionAttribute(int major, int minor) : Attribute
{
    /// <summary>Gets the plugin API version supported by the host.</summary>
    public static Version Current { get; } = new(1, 0);

    /// <summary>Gets the plugin API version selected by the plugin author.</summary>
    public Version Version { get; } = new(major, minor);
}
