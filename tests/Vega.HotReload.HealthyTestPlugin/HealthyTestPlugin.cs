using System.Text.Json.Serialization;
using Vega.Contracts.Commands;
using Vega.Contracts.Cluster;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace Vega.HotReload.HealthyTestPlugin;

// An unrelated type must never determine the API of the entry point.
[ApiVersion(2, 0)]
internal sealed class Unrelated { }

[ApiVersion(1, 0)]
public sealed partial class HealthyTestPlugin : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("Vega.Test.HealthyPlugin", "1.0.0", []);

    protected override void Configure()
    {
        var plugin = Context;
        // A plugin-defined DTO must not be retained by the host serializer cache.
        var config = plugin.Configuration.Use("healthy-config.json", static () => new HealthySettings(), type: HealthyJson.Default.HealthySettings);
        config.Save(config.Current);
        plugin.Storage.SaveJson("healthy-storage.json", config.Current, HealthyJson.Default.HealthySettings);
        _ = plugin.Storage.LoadJson("healthy-storage.json", static () => new HealthySettings(), type: HealthyJson.Default.HealthySettings);
        plugin.Commands.Register(new Probe());
        if (Sandboxes.Messages.IsAvailable)
        {
            var topic = Sandboxes.Messages.Topic<string>("fixture-ipc");
            topic.Subscribe((message, _) =>
            {
                Log.Info($"IPC fixture received from {message.Sender}: {message.Payload}");
                return ValueTask.CompletedTask;
            });
            Commands.Register("ipcfixture", "", async (cmd, token) =>
            {
                if (cmd.Arguments.Count != 1) return cmd.Usage();
                var delivery = await topic.SendAsync(new ServerId(cmd.Arguments[0]), "ready", token);
                return delivery.IsDelivered ? cmd.Success("IPC fixture delivered.") : cmd.Error("IPC fixture failed.");
            });
        }
        if (plugin.Sandboxes.CanControl && File.Exists(Path.Combine(plugin.Storage.DataDirectory, "start-smoke-arena")))
        {
            _ = plugin.Tasks.RunIoAsync(token => plugin.Sandboxes.StartAsync(new Vega.Contracts.Worlds.WorldId("arena"), token),
                result => plugin.Log.Write(Vega.Contracts.Operations.OperationsLogLevel.Information,
                    $"Smoke arena SDK start: {result.Status} {result.Message}"));
        }
        if (File.Exists(Path.Combine(plugin.Storage.DataDirectory, "soak-mode")))
        {
            plugin.Players.OnJoined(_ => plugin.Tasks.Post(static () => { }, name: "healthy-joined"));
            plugin.Players.OnLeft(_ => plugin.Tasks.Post(static () => { }, name: "healthy-left"));
            plugin.Tasks.Every(TimeSpan.FromMilliseconds(5), static () => { }, name: "healthy-periodic");
        }
        if (File.Exists(Path.Combine(plugin.Storage.DataDirectory, "npc-probe")))
        {
            Commands.Register("npcfixture", "", async (cmd, token) =>
            {
                var world = await World.Environment.CaptureAsync(token);
                if (world is null) return cmd.Error("World not ready.");
                var position = new PlayerPosition(world.SpawnTileX * 16, world.SpawnTileY * 16);
                var mob = await World.Npcs.SpawnAsync(3, position, cancellationToken: token);
                var town = await World.Npcs.SpawnAsync(22, position, cancellationToken: token);
                return mob.IsSuccess && town.IsSuccess ? cmd.Success("NPC fixture created.") : cmd.Error("NPC fixture spawn failed.");
            });
            Commands.Register("npcstate", "", async (cmd, token) =>
            {
                var entities = await World.Npcs.SnapshotAsync(token);
                return cmd.Success($"NPC fixture: zombies={entities.Count(n => n.NetId == 3)} guides={entities.Count(n => n.NetId == 22)}");
            });
        }
    }

    private sealed record HealthySettings(int Value = 1);

    private sealed class Probe : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("healthyprobe", [], []);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }
    [JsonSerializable(typeof(HealthySettings))]
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    private partial class HealthyJson : JsonSerializerContext { }
}
