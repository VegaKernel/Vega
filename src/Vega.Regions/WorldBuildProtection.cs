using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Contracts.Scenes;

namespace Vega.Regions;

/// <summary>World-local build policy layered ahead of ordinary region authorization.</summary>
public sealed class WorldBuildProtection
{
    public const string GlobalBypass = "vega.world.build.bypass";
    public const string SpawnBypass = "vega.world.spawn.bypass";
    private readonly Func<BuildProtectionState?> read;
    private readonly Action<BuildProtectionState> save;
    private readonly WorldId worldId;
    private readonly IPlayerAuthorizationService authorization;
    private readonly Func<WorldTilePosition?> spawnPosition;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private BuildProtectionState state;

    public WorldBuildProtection(Func<BuildProtectionState?> read, Action<BuildProtectionState> save, WorldId worldId, IPlayerAuthorizationService authorization, Func<WorldTilePosition?> spawnPosition)
    {
        this.read = read;
        this.save = save;
        this.worldId = worldId;
        this.authorization = authorization;
        this.spawnPosition = spawnPosition;
        state = read()?.Validate() ?? new();
    }

    public BuildProtectionState Current => Volatile.Read(ref state);
    public WorldId WorldId => worldId;

    public async ValueTask<bool> ReloadAsync(CancellationToken token = default)
    {
        if (!await writeGate.WaitAsync(0, token).ConfigureAwait(false)) throw new IOException(GetText("Build protection settings are busy."));
        try
        {
            var next = await Task.Run(read, token).ConfigureAwait(false);
            if (next is null) return false;
            next.Validate();
            token.ThrowIfCancellationRequested();
            Volatile.Write(ref state, next);
            return true;
        }
        finally { writeGate.Release(); }
    }

    internal bool AllowsUnownedEdit(SceneBounds bounds)
    {
        var settings = Current;
        if (settings.GlobalDisabled) return false;
        if (!settings.SpawnProtected) return true;
        if (spawnPosition() is not { } spawn) return false;
        int radius = settings.SpawnRadius;
        return bounds.Right <= (long)spawn.X - radius || bounds.X > (long)spawn.X + radius ||
            bounds.Bottom <= (long)spawn.Y - radius || bounds.Y > (long)spawn.Y + radius;
    }

    public PacketProcessingDecision Evaluate(WorldId world, PlayerId player, int startX, int startY, int endX, int endY)
    {
        if (world != worldId) return PacketProcessingDecision.Reject("packet.build.wrong_world");
        BuildProtectionState settings = Current;
        if (settings.GlobalDisabled && !authorization.HasPermission(player, GlobalBypass) && !authorization.HasPermission(player, "vega.admin.antibuild"))
            return PacketProcessingDecision.Reject("packet.build.disabled");
        if (!settings.SpawnProtected || authorization.HasPermission(player, SpawnBypass) || authorization.HasPermission(player, "vega.world.editspawn")) return PacketProcessingDecision.Allow;
        if (spawnPosition() is not { } spawn) return PacketProcessingDecision.Reject("packet.build.spawn_unavailable");
        int radius = settings.SpawnRadius;
        bool intersects = Math.Min(startX, endX) <= (long)spawn.X + radius && Math.Max(startX, endX) >= (long)spawn.X - radius &&
                          Math.Min(startY, endY) <= (long)spawn.Y + radius && Math.Max(startY, endY) >= (long)spawn.Y - radius;
        return intersects ? PacketProcessingDecision.Reject("packet.build.spawn_protected") : PacketProcessingDecision.Allow;
    }

    public async ValueTask<BuildProtectionState> ChangeAsync(Func<BuildProtectionState, BuildProtectionState> change, CancellationToken token = default)
    {
        if (!await writeGate.WaitAsync(0, token).ConfigureAwait(false)) throw new IOException(GetText("Build protection settings are busy."));
        try
        {
            var next = change(Current);
            next.Validate();
            await Task.Run(() => save(next), token).ConfigureAwait(false);
            Volatile.Write(ref state, next);
            return next;
        }
        finally { writeGate.Release(); }
    }


}

public sealed class WorldBuildProtectionCommand(WorldBuildProtection policy, bool spawn) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = spawn
        ? new("protectspawn", [], ["vega.world.protectspawn", "vega.world.editspawn"], Syntax: "protectspawn [on|off|status|radius <1..1000>]") { HelpText = "Toggles spawn protection." }
        : new("antibuild", [], ["vega.world.antibuild", "vega.admin.antibuild"], Syntax: "antibuild [on|off|status]") { HelpText = "Toggles build protection." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.WorldId != policy.WorldId) return CommandExecutionResult.Failed("build.wrong_world");
        var args = invocation.Arguments;
        string action = args.Count == 0 ? "toggle" : args[0].ToLowerInvariant();
        BuildProtectionState current = policy.Current;
        try
        {
            if (spawn && action == "radius" && args.Count == 2 &&
                int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int radius) && radius is >= 1 and <= BuildProtectionState.MaximumSpawnRadius)
                current = await policy.ChangeAsync(s => s with { SpawnRadius = radius }, token).ConfigureAwait(false);
            else if (args.Count <= 1 && action == "status") { }
            else if (args.Count <= 1 && action is "toggle" or "on" or "off")
                current = await policy.ChangeAsync(s => spawn
                    ? s with { SpawnProtected = action == "on" || action == "toggle" && !s.SpawnProtected }
                    : s with { GlobalDisabled = action == "on" || action == "toggle" && !s.GlobalDisabled }, token).ConfigureAwait(false);
            else return new(CommandExecutionStatus.InvalidUsage, "build.usage");
        }
        catch (IOException) { return CommandExecutionResult.Failed("build.save_failed"); }
        catch (UnauthorizedAccessException) { return CommandExecutionResult.Failed("build.save_failed"); }

        return CommandExecutionResult.WithMessages(spawn
            ? MessageDescriptor.Info("build.spawn_status", current.SpawnProtected, current.SpawnRadius).WithDefaultText("Spawn protection: {0}, radius {1} tiles.")
            : MessageDescriptor.Info("build.global_status", current.GlobalDisabled).WithDefaultText("Global build protection: {0}."));
    }
}
