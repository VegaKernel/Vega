using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.HotReload.HealthyTestPlugin;

// An unrelated type must never determine the API of the entry point.
[ApiVersion(2, 0)]
internal sealed class Unrelated { }

[ApiVersion(1, 0)]
public sealed class HealthyTestPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("Vega.Test.HealthyPlugin", "1.0.0", []);

    protected override void Configure(IVegaPluginContext plugin)
    {
        plugin.Commands.Register(new Probe());
        if (File.Exists(Path.Combine(plugin.Storage.DataDirectory, "soak-mode")))
        {
            plugin.Players.OnJoined(_ => plugin.Tasks.Post("healthy-joined", static () => { }));
            plugin.Players.OnLeft(_ => plugin.Tasks.Post("healthy-left", static () => { }));
            plugin.Tasks.Every("healthy-periodic", TimeSpan.FromMilliseconds(5), static () => { });
        }
    }

    private sealed class Probe : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("healthyprobe", [], []);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }
}
