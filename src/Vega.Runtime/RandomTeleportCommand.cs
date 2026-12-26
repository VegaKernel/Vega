using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Terraria.Players;

namespace Vega.Runtime;

internal sealed class RandomTeleportCommand(TerrariaPlayerBoundary players) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("rtp", [], ["randomtp"], AllowServer: false, Syntax: "rtp");

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count != 0) return new(CommandExecutionStatus.InvalidUsage, "rtp.usage");
        if (invocation.Principal is not IPlayerCommandPrincipal { SessionId: { } session } principal ||
            !players.TryGet(principal.PlayerId, out var player) || player?.SessionId != session || player.WorldId != invocation.WorldId)
            return CommandExecutionResult.Failed("player.not_found");
        var result = await players.ToRandomPositionAsync(player, token).ConfigureAwait(false);
        return result.IsSuccess
            ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("rtp.done").WithDefaultText("Teleported to a random location."))
            : CommandExecutionResult.Failed(result.ErrorCode ?? "player.teleport_failed");
    }
}
