using Vega.Contracts.Modules;
using Vega.PluginSdk;

[assembly: VegaPluginApiGeneration(VegaPluginApiGenerationAttribute.Current)]

namespace Vega.LocalizedGreeting;

public sealed class GreetingPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("LocalizedGreeting", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure(IVegaPluginContext plugin)
    {
        plugin.Commands.Register("greet", "localizedgreeting.use", cmd =>
            cmd.Reply(GetString($"Hello, {cmd.Principal.Name}!")));
    }
}
