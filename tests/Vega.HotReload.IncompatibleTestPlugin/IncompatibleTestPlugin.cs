using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.HotReload.IncompatibleTestPlugin;

[ApiVersion(1, 0)]
public abstract class CompatibleBase : VegaPlugin { }

[ApiVersion(1, 1)]
public sealed class IncompatibleTestPlugin : CompatibleBase
{
    public IncompatibleTestPlugin() => throw new InvalidOperationException("Incompatible plugin constructor must not run.");
    public override VegaModuleDescriptor Descriptor { get; } = new("Vega.Test.IncompatiblePlugin", "1.0.0", []);
    protected override void Configure(IVegaPluginContext plugin) => throw new NotSupportedException();
}
