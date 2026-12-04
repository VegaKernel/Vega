using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Administration;

public sealed class BroadcastCommand(IPlayerDirectory players, IPlayerMessenger messenger) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("broadcast", ["bc", "say"], ["vega.admin.broadcast"], Syntax: "broadcast <message>") { HelpText = "Broadcasts a message to everyone on the server." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        string message = string.Join(' ', invocation.Arguments);
        if (string.IsNullOrWhiteSpace(message) || message.Length > 512)
            return new(CommandExecutionStatus.InvalidUsage, "broadcast.usage");
        int delivered = 0;
        foreach (var player in players.SnapshotOnlinePlayers().Where(p => p.WorldId == invocation.WorldId))
        {
            token.ThrowIfCancellationRequested();
            if (players.TryGet(player.Id, out var current) && current is not null && current.SessionId == player.SessionId && current.WorldId == invocation.WorldId &&
                (await messenger.SendChatMessageAsync(player, ForPlayer(player.Id, $"[Server] {message}"), ChatColor.ForSeverity(MessageSeverity.Info), token).ConfigureAwait(false)).IsSuccess) delivered++;
        }
        return CommandExecutionResult.WithMessages(MessageDescriptor.Info("broadcast.sent", delivered).WithDefaultText("Broadcast delivered to {0} players."));
    }
}

public sealed class ClearCommand(IWorldEntityMaintenance entities, IWorldNpcService npcs, IGameThreadDispatcher dispatcher) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("clear", [], ["vega.world.clear"], Syntax: "clear <item|items|i|npc|npcs|n|projectile|projectiles|proj|p> [radius] [all]") { HelpText = "Clears nearby items, projectiles or NPCs." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        bool all = args.Count >= 2 && args[^1].Equals("all", StringComparison.OrdinalIgnoreCase);
        int count = args.Count - (all ? 1 : 0);
        int radius = 50;
        if (count is < 1 or > 2 || count == 2 && (!int.TryParse(args[1], out radius) || radius <= 0))
            return new(CommandExecutionStatus.InvalidUsage, "clear.usage");
        string kind = args[0].ToLowerInvariant() switch { "i" => "item", "n" => "npc", "p" or "proj" => "projectile", var value => value };
        if (kind is not ("item" or "items" or "projectile" or "projectiles" or "npc" or "npcs"))
            return new(CommandExecutionStatus.InvalidUsage, "clear.usage");
        if (all && !invocation.Principal.HasPermission("vega.world.clear.all"))
            return new(CommandExecutionStatus.Forbidden, "command.permission_denied");

        async Task<CommandExecutionResult> ApplyAsync()
        {
            token.ThrowIfCancellationRequested();
            (PlayerId, PlayerSessionId)? target = null;
            if (!invocation.Principal.IsServer)
            {
                if (invocation.Principal is not IPlayerCommandPrincipal { SessionId: { } session } player)
                    return CommandExecutionResult.Failed("clear.not_ready");
                target = (player.PlayerId, session);
            }
            if (entities.GetOrigin(invocation.WorldId, target) is not { } origin)
                return CommandExecutionResult.Failed("clear.not_ready");
            double pixels = radius * 16d;
            bool Within(PlayerPosition position)
            {
                double x = position.X - origin.X, y = position.Y - origin.Y;
                return x * x + y * y <= pixels * pixels;
            }

            if (kind is "npc" or "npcs")
            {
                var active = await npcs.SnapshotAsync(invocation.WorldId, token).ConfigureAwait(false);
                int removed = 0;
                foreach (var npc in active.Where(n => Within(n.Position)))
                {
                    token.ThrowIfCancellationRequested();
                    if ((await npcs.DespawnAsync(new(npc.Handle, invocation.Principal.Name), token).ConfigureAwait(false)).IsSuccess) removed++;
                }
                return Completed(kind, removed);
            }

            var snapshot = entities.Snapshot(invocation.WorldId);
            bool items = kind is "item" or "items";
            var result = entities.Remove(new(invocation.WorldId,
                items ? snapshot.Items.Where(i => Within(i.Position)).Select(i => i.Handle).ToArray() : [],
                items ? [] : snapshot.Projectiles.Where(p => Within(p.Position) && (all || !p.IsMinion && !p.IsSentry)).Select(p => p.Handle).ToArray()));
            return Completed(kind, items ? result.RemovedItems : result.RemovedProjectiles);
        }

        if (!dispatcher.IsGameThreadKnown) return CommandExecutionResult.Failed("clear.not_ready");
        if (dispatcher.IsGameThread) return await ApplyAsync().ConfigureAwait(false);
        var completion = new TaskCompletionSource<Task<CommandExecutionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryPost("world.clear", () => completion.TrySetResult(ApplyAsync())))
            return CommandExecutionResult.Failed("clear.queue_full");
        return await completion.Task.Unwrap().WaitAsync(token).ConfigureAwait(false);
    }

    private static CommandExecutionResult Completed(string kind, int removed) => CommandExecutionResult.WithMessages(
        MessageDescriptor.Success("clear.completed", removed, kind).WithDefaultText("Removed {0} {1}.") );
}
