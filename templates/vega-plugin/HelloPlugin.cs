using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.PluginTemplate;

[ApiVersion(1, 0)]
public sealed class HelloPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new(
        "Vega.PluginTemplate",
        "1.0.0",
        ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        Commands.Register("hello", "vega.plugin-template.hello",
            command => command.Success($"Hello, {command.Principal.Name}!"), aliases: ["hi"]);
        Players.OnEnteredWorld(player => player.SendMessage("Hello from Vega.PluginTemplate!"));
        Log.Info("Hello plugin configured.");
    }
}
