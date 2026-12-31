using Vega.Contracts.Modules;
using Vega.Contracts.Players;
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
        if (World.Current.Value == "generated") Log.Info("Fixture backend plugin activated.");
        if (Sandboxes.CanControl)
        {
            Commands.Register("fixture-start", "fixture.start", async (cmd, token) =>
            {
                var id = new WorldId(cmd.Arguments.Count >= 1 ? cmd.Arguments[0] : "handoff");
                var mode = cmd.Arguments.Contains("client") ? SandboxSscMode.Disabled : SandboxSscMode.Inherit;
                int seats = cmd.Arguments.Contains("single") ? 1 : 4;
                var created = await Sandboxes.CreateAsync(new SandboxCreateRequest(id.Value, id.Value,
                    Path.Combine(AppContext.BaseDirectory, "worlds", "target.wld"), SandboxPersistenceMode.Temporary, seats,
                    new(SandboxAccessMode.Public), null, mode, new HashSet<string>()), token);
                if (!created.IsSuccess) return PluginReply.Error("fixture.create", created.ToString());
                var started = await Sandboxes.StartAsync(id, token);
                return started.IsSuccess ? PluginReply.Success("Fixture sandbox ready.") : PluginReply.Error("fixture.start", started.ToString());
            });
            Commands.Register("fixture-race", "fixture.start", async (cmd, token) =>
            {
                var contenders = Players.Online;
                if (contenders.Count != 2) return PluginReply.Error("fixture.race", "Expected two players.");
                var moves = await Task.WhenAll(contenders.Select(p => Sandboxes.TransferAsync(p, new("handoff"), token).AsTask()));
                foreach (var move in moves) Log.Info($"Seat race result: {move.Applied} {move.ErrorCode}");
                return moves.Count(move => move.Applied) == 1 && !moves.Any(move => move.IsPending)
                    ? PluginReply.Success("One seat assigned.")
                    : PluginReply.Error("fixture.race", "Unexpected transfer outcomes.");
            });
            Commands.Register("fixture-generate", "fixture.start", async (cmd, token) =>
            {
                var request = new SandboxCreateRequest("generated", "Generated fixture", null,
                    SandboxPersistenceMode.Persistent, 4, new(SandboxAccessMode.Public), null,
                    SandboxSscMode.Disabled, new HashSet<string> { "Pvp" })
                {
                    Generation = new(1, 0, 1, "vega-generation-fixture"),
                    ServerPlugins = new HashSet<string> { "Vega.LocalHandoff.TestPlugin" }
                };
                var id = new WorldId(request.WorldId);
                if (cmd.Arguments.Count == 1)
                {
                    var applied = cmd.Arguments[0] switch
                    {
                        "create" => await Sandboxes.CreateAsync(request, token),
                        "start" => await Sandboxes.StartAsync(id, token),
                        "restart" => await Sandboxes.RestartAsync(id, token),
                        "reset" => await Sandboxes.ResetAsync(id, cancellationToken: token),
                        "destroy" => await Sandboxes.DestroyAsync(id, token),
                        _ => new SandboxOperationResult(SandboxOperationStatus.Rejected)
                    };
                    return applied.IsSuccess ? PluginReply.Success($"Fixture generation {cmd.Arguments[0]} complete.")
                        : PluginReply.Error("fixture.generation", applied.ToString());
                }
                var created = await Sandboxes.CreateAsync(request, token);
                if (!created.IsSuccess || created.Sandbox is not { State: SandboxLifecycleState.Stopped, ProcessId: null } status ||
                    File.Exists(status.Descriptor.InstanceWorldPath) || status.Descriptor.Generation != request.Generation)
                    return PluginReply.Error("fixture.create", created.ToString());
                var started = await Sandboxes.StartAsync(id, token);
                if (!started.IsSuccess || !File.Exists(status.Descriptor.InstanceWorldPath)) return PluginReply.Error("fixture.start", started.ToString());
                var removed = await Sandboxes.DestroyAsync(id, token);
                return removed.IsSuccess && !File.Exists(status.Descriptor.InstanceWorldPath) && !File.Exists(status.Descriptor.SourceWorldPath)
                    ? PluginReply.Success("Fixture generated, started and deleted sandbox.") : PluginReply.Error("fixture.destroy", removed.ToString());
            });
        }

        Commands.Register("fixture-account-only", "fixture.account-only", (_, _) =>
            ValueTask.FromResult(PluginReply.Success("Account-only command executed.")));

        Commands.Register("fixture-inventory", "fixture.transfer", async (cmd, token) =>
        {
            if (cmd.Player is not { } player) return PluginReply.Error("fixture.player", "Player required.");
            var inventory = await player.CaptureInventoryAsync(token);
            if (inventory is null) return PluginReply.Error("fixture.inventory", "Inventory unavailable.");
            // The non-SSC fixture uses the ordinary administrative inventory
            // API exactly once, before any handoff. The bot receives the
            // native slot sync and must later publish its own current inventory.
            if (cmd.Arguments.Count == 1 && cmd.Arguments[0] == "seed-client")
            {
                var replacements = new InventorySlotReplacement[]
                {
                    new(4, 3507, 1, 5, Favorited: true), // Sharp Copper Shortsword
                    new(10, 9, 17),                    // Wood
                    new(22, 23, 34)                     // Gel
                };
                foreach (var replacement in replacements)
                {
                    var changed = await player.ReplaceInventorySlotAsync(inventory, replacement, token);
                    if (!changed.IsSuccess || changed.Snapshot is not { } updated)
                        return PluginReply.Error("fixture.inventory", changed.Status.ToString());
                    inventory = updated;
                }
                return PluginReply.Success("Fixture client inventory initialized.");
            }
            if (cmd.Arguments.Count > 0 && cmd.Arguments[0] is "guest" or "client")
            {
                bool guest = cmd.Arguments[0] == "guest";
                if (guest ? player.Account is not null || player.HasPermission("fixture.account-only") : player.Account is null)
                    return PluginReply.Error("fixture.identity", "Unexpected account identity.");
                // The stock tbot smoke intentionally verifies identity only; the
                // stronger mode requires a client that retains its own inventory.
                if (cmd.Arguments.Count != 2 || cmd.Arguments[1] != "verify")
                    return PluginReply.Success("Client identity preserved.");
                var items = inventory.Items.Where(item => item.ItemType > 0 && item.Stack > 0).OrderBy(item => item.Slot).ToArray();
                if (!items.Any(item => item is { Slot: 4, ItemType: 3507, Stack: 1, Prefix: 5, Favorited: true }) ||
                    !items.Any(item => item is { Slot: 10, ItemType: 9, Stack: 17, Prefix: 0, Favorited: false }) ||
                    !items.Any(item => item is { Slot: 22, ItemType: 23, Stack: 34, Prefix: 0, Favorited: false }))
                    return PluginReply.Error("fixture.inventory", "Fixture client inventory was not preserved.");
                string canonical = string.Join(';', items.Select(item => $"{item.Slot}:{item.ItemType}:{item.Stack}:{item.Prefix}:{item.Favorited}"));
                string fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical)));
                return PluginReply.Success($"CLIENT-INVENTORY {items.Length} {fingerprint}");
            }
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
