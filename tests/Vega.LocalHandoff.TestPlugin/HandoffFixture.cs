using Vega.Contracts.Modules;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.LocalHandoff.TestPlugin;

[ApiVersion(1, 0)]
public sealed class HandoffFixture : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("HandoffFixture", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        if (Sandboxes.CanControl)
        {
            Commands.Register("fixture-start", "fixture.start", async (cmd, token) =>
            {
                var id = new WorldId(cmd.Arguments.Count >= 1 ? cmd.Arguments[0] : "handoff");
                var mode = cmd.Arguments.Count == 2 && cmd.Arguments[1] == "client" ? SandboxSscMode.Disabled : SandboxSscMode.Inherit;
                var created = await Sandboxes.CreateAsync(new SandboxCreateRequest(id.Value, id.Value,
                    Path.Combine(AppContext.BaseDirectory, "worlds", "target.wld"), SandboxPersistenceMode.Temporary, 4,
                    new(SandboxAccessMode.Public), null, mode, new HashSet<string>()), token);
                if (!created.IsSuccess) return PluginReply.Error("fixture.create", created.ToString());
                var started = await Sandboxes.StartAsync(id, token);
                return started.IsSuccess ? PluginReply.Success("Fixture sandbox ready.") : PluginReply.Error("fixture.start", started.ToString());
            });
            Commands.Register("fixture-generate", "fixture.start", async (cmd, token) =>
            {
                var request = new SandboxCreateRequest("generated", "Generated fixture", null,
                    SandboxPersistenceMode.Persistent, 4, new(SandboxAccessMode.Public), null,
                    SandboxSscMode.Disabled, new HashSet<string>()) { Generation = new(1, 0, 1, "vega-generation-fixture") };
                var created = await Sandboxes.CreateAsync(request, token);
                if (!created.IsSuccess || created.Sandbox is not { State: SandboxLifecycleState.Stopped, ProcessId: null } status)
                    return PluginReply.Error("fixture.create", created.ToString());
                var started = await Sandboxes.StartAsync(status.Descriptor.WorldId, token);
                if (!started.IsSuccess) return PluginReply.Error("fixture.start", started.ToString());
                var removed = await Sandboxes.DestroyAsync(status.Descriptor.WorldId, token);
                return removed.IsSuccess && !File.Exists(status.Descriptor.InstanceWorldPath) && !File.Exists(status.Descriptor.SourceWorldPath)
                    ? PluginReply.Success("Fixture generated, started and deleted sandbox.") : PluginReply.Error("fixture.destroy", removed.ToString());
            });
        }

        Commands.Register("fixture-inventory", "fixture.transfer", async (cmd, token) =>
        {
            if (cmd.Player is not { } player) return PluginReply.Error("fixture.player", "Player required.");
            var inventory = await player.CaptureInventoryAsync(token);
            if (inventory is null) return PluginReply.Error("fixture.inventory", "Inventory unavailable.");
            if (cmd.Arguments.Count == 1 && cmd.Arguments[0] == "client")
                return player.Account is not null
                    ? PluginReply.Success("Authenticated client inventory available.") : PluginReply.Error("fixture.inventory", "Client character unavailable.");
            if (cmd.Arguments.Count == 1 && cmd.Arguments[0] == "set")
            {
                var changed = await player.ReplaceInventorySlotAsync(inventory, new(10, 9, 17), token);
                return changed.IsSuccess ? PluginReply.Success("Fixture item initialized.") : PluginReply.Error("fixture.inventory", changed.Status.ToString());
            }
            return inventory.Items.Any(item => item.Slot == 10 && item.ItemType == 9 && item.Stack == 17)
                ? PluginReply.Success("Fixture item preserved.") : PluginReply.Error("fixture.inventory", "The expected item was not restored.");
        }, allowServer: false);

        Commands.Register("fixture-transfer", "fixture.transfer", async (cmd, token) =>
        {
            if (cmd.Player is not { } player) return PluginReply.Error("fixture.player", "Player required.");
            var result = await Sandboxes.TransferAsync(player, WorldId.Primary, token);
            return result.Applied ? PluginReply.Success("Fixture transfer complete.") : PluginReply.Error(result.ErrorCode ?? "fixture.transfer", "Transfer failed.");
        }, allowServer: false);
    }
}
