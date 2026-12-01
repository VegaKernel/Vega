using Vega.Contracts.Modules;
using Vega.Contracts.Messaging;
using Vega.PluginSdk;

namespace Vega.LocalizedGreeting;

[ApiVersion(1, 0)]
public sealed class GreetingPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("LocalizedGreeting", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure(IVegaPluginContext plugin)
    {
        plugin.Commands.Register("greet", "localizedgreeting.use", cmd =>
            cmd.Reply(GetString($"Hello, {cmd.Principal.Name}!")));
        plugin.Players.OnEnteredWorld(player =>
            plugin.Players.SendMessage(player, GetString($"Hello, {player.Name}!"), new ChatColor(100, 220, 255)));
    }
}
