using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.Contracts.Scenes;
using Vega.PluginSdk;
using Vega.Contracts.Operations;

namespace Vega.HotReload.TestPlugin;

[ApiVersion(1, 0)]
public sealed class TestHotModule : VegaPlugin
{
    private string? stopGate;
    private string? startFailure;
    private readonly string? stagingProbe = AppContext.GetData(
        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(TestHotModule).Assembly)!.Name!) as string;
    private readonly VegaModuleDescriptor descriptor = new("Vega.Test.HotPlugin", "1.0.0", ["Vega.Contracts"]);

    public TestHotModule() => Probe("constructor");

    public override VegaModuleDescriptor Descriptor
    {
        get { Probe("descriptor"); return descriptor; }
    }

    protected override ValueTask DisposePluginAsync()
    {
        Probe("dispose");
        return ValueTask.CompletedTask;
    }

    private void Probe(string phase)
    {
        if (stagingProbe is null) return;
        string gate = Path.Combine(stagingProbe, phase);
        File.AppendAllText(gate + ".calls", "1");
        while (File.Exists(gate)) Thread.Sleep(10);
    }

    protected override void Configure()
    {
        var plugin = Context;
        string gate = Path.Combine(plugin.Storage.DataDirectory, "hold-start");
        while (File.Exists(gate)) Thread.Sleep(10);
        plugin.Commands.Register(new ProbeCommand());
        if (File.Exists(Path.Combine(plugin.Storage.DataDirectory, "configure-failure")))
            throw new InvalidOperationException("Test configuration rejected.");
        plugin.Commands.Register(new FaultProbeCommand());
        plugin.Services.Register<ProbeMessage, ProbeMessage>("probe", 1, (request, _) => ValueTask.FromResult(new ProbeMessage(request.Value + 1)));
        plugin.Commands.Register(new ServiceProbeCommand(plugin.Services.Bind<ProbeMessage, ProbeMessage>(new("Vega.Test.HotPlugin", "probe", 1))));
        if (plugin.Rest.IsAvailable)
            plugin.Rest.RegisterQuery("probe", _ => ValueTask.FromResult(new PluginRestReply<ProbeMessage>(PluginRestStatus.Success, new(42))));
        stopGate = Path.Combine(plugin.Storage.DataDirectory, "hold-stop");
        startFailure = Path.Combine(plugin.Storage.DataDirectory, "start-failure");
        plugin.Commands.Register(new StallProbeCommand(Path.Combine(plugin.Storage.DataDirectory, "hold-command")));
        string startGate = Path.Combine(plugin.Storage.DataDirectory, "hold-start-io");
        if (File.Exists(startGate))
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = plugin.Tasks.RunIoAsync(async _ =>
            {
                started.TrySetResult();
                while (File.Exists(startGate)) await Task.Delay(10);
                return true;
            }, static _ => { });
            if (!started.Task.Wait(TimeSpan.FromSeconds(2))) throw new TimeoutException("Test IO did not start.");
        }
        if (File.Exists(Path.Combine(plugin.Storage.DataDirectory, "soak-mode")))
        {
            plugin.Tasks.Post(() => plugin.Log.Write(OperationsLogLevel.Error, "stale callback ran"), name: "hold-until-retired");
            _ = plugin.Tasks.RunIoAsync(async token =>
            {
                plugin.Log.Write(OperationsLogLevel.Information, "soak I/O started");
                try { await Task.Delay(Timeout.Infinite, token); return true; }
                finally { plugin.Log.Write(OperationsLogLevel.Information, "soak I/O stopped"); }
            }, _ => plugin.Log.Write(OperationsLogLevel.Error, "canceled result applied"));
            var stopping = new ManualResetEventSlim();
            var worker = new Thread(() =>
            {
                plugin.Log.Write(OperationsLogLevel.Information, "soak thread started");
                stopping.Wait();
                plugin.Log.Write(OperationsLogLevel.Information, "soak thread exited");
            }) { IsBackground = true, Name = "Vega test plugin worker" };
            plugin.Resources.OnCleanup(() =>
            {
                stopping.Set();
                if (!worker.Join(TimeSpan.FromSeconds(3))) throw new TimeoutException("Owned worker did not exit.");
                stopping.Dispose();
            });
            worker.Start();
            plugin.Players.OnJoined(_ => plugin.Tasks.Post(static () => { }, name: "faulty-joined"));
            plugin.Players.OnLeft(_ => plugin.Tasks.Post(static () => { }, name: "faulty-left"));
            plugin.Tasks.Every(TimeSpan.FromMilliseconds(5), static () => { }, name: "faulty-periodic");
        }
        if (plugin.World.FakeProvider.IsAvailable)
        {
            var provider = plugin.World.FakeProvider.CreateGlobal("reload-probe", new SceneBounds(10, 10, 4, 2),
                SceneTileArea.Fill(4, 2, new SceneTile(21, Flags: SceneTileFlags.Active)));
            if (plugin.World.FakeProvider.SupportsVirtualChests)
                provider.CreateVirtualChest(0, 0, "reload chest", [new(0, 1, 1, 0)]);
            if (plugin.World.FakeProvider.SupportsVirtualSigns)
                provider.CreateVirtualSign(2, 0, "reload sign");
            plugin.World.FakeProvider.CreateVisibilityLayer("reload-visibility", []).AssignNpc(7);
        }
    }

    protected override ValueTask OnStartedAsync(CancellationToken cancellationToken) => File.Exists(startFailure)
        ? ValueTask.FromException(new InvalidOperationException("Test-only startup failure.")) : ValueTask.CompletedTask;

    protected override ValueTask OnStoppingAsync(CancellationToken cancellationToken)
    {
        // Test-only non-cooperative synchronous stop, released by the host fixture.
        string cancellationGate = stopGate + "-cancel";
        if (File.Exists(cancellationGate))
        {
            using var registration = cancellationToken.Register(() =>
            {
                while (File.Exists(cancellationGate)) Thread.Sleep(10);
            });
            while (File.Exists(cancellationGate)) Thread.Sleep(10);
        }
        if (File.Exists(stopGate + "-throw")) throw new StopProbeException();
        while (File.Exists(stopGate)) Thread.Sleep(10);
        if (stopGate is not null) Storage.SaveJson("stop-state.json", "stopped");
        return ValueTask.CompletedTask;
    }

    private sealed class StopProbeException() : Exception("Test plugin stop failed.");

    private sealed class ProbeCommand : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("hotprobe", [], []);

        public ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }

    private sealed class FaultProbeCommand : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("hotfault", [], []);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Test-only plugin callback fault.");
    }

    private sealed class ServiceProbeCommand(PluginService<ProbeMessage, ProbeMessage> service) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("hotservice", [], []);
        public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
        {
            // Exercise the HTTP extension signature with a source-generated, plugin-owned JsonTypeInfo.
            using var content = new StringContent("""{"Value":41}""");
            var request = await content.ReadFromJsonAsync(ProbeJson.Default.ProbeMessage, cancellationToken);
            var result = await service.CallAsync(request!, cancellationToken);
            return result.Value?.Value == 42 ? CommandExecutionResult.Success : CommandExecutionResult.Failed("service.probe");
        }
    }

    private sealed class StallProbeCommand(string gate) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("hotstall", [], []);
        public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
        {
            File.WriteAllText(gate + ".entered", "1");
            while (File.Exists(gate)) await Task.Delay(10);
            return CommandExecutionResult.Success;
        }
    }
}

internal sealed record ProbeMessage(int Value);

[JsonSerializable(typeof(ProbeMessage))]
internal sealed partial class ProbeJson : JsonSerializerContext;
