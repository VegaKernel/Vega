using System.Text;
using Terraria.ID;
using Terraria.Localization;
using Vega.Contracts.Players;
using Vega.Terraria.Networking;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerBoundary
{
    public ValueTask<PlayerOperationResult> SetStatusTextAsync(PlayerSnapshot player, string text, bool shadows = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(text);
        // Bound the encoded UI payload independently of the client's packet buffer limit.
        if (Encoding.UTF8.GetByteCount(text) > 8192)
            return ValueTask.FromResult(PlayerOperationResult.Failed("player.status_text_too_large"));
        return DispatchAsync("player.status-text", () =>
        {
            if (!TryGetSessionPlayer(player, out _) ||
                global::Terraria.Netplay.Clients[player.Id.Slot].State != (int)TerrariaConnectionState.FullyConnected)
                return PlayerOperationResult.NotFound();
            // StatusMax=0 does not add to the vanilla transfer counter; flags 1/3 hide percent and optionally add shadows.
            global::Terraria.NetMessage.SendData(MessageID.StatusTextSize, player.Id.Slot,
                text: NetworkText.FromLiteral(text), number: 0, number2: shadows ? 3f : 1f);
            return PlayerOperationResult.Applied();
        }, "player.status_text_failed", cancellationToken);
    }
}
