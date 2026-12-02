using System.Net;
using Vega.Core.Authorization;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Bans;
using Vega.Contracts.Networking;
using Vega.Core.Bans;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Commands.Administration;

public sealed class WorldBanAdmission(IConnectionAdmissionPolicy whitelist, IBanService bans, PlayerAccountSessionService accounts,
    CharacterNamePolicy? characterNames = null)
{
    public async ValueTask<PacketProcessingDecision> EvaluateAsync(string playerName, ConnectionMetadataSnapshot connection, CancellationToken token)
    {
        var decision = whitelist.Evaluate(connection);
        if (decision.Kind != PacketDecisionKind.Allow) return decision;
        string? endpoint = connection.EffectiveEndpoint ?? connection.TransportEndpoint;
        IPAddress? ip = IPAddress.TryParse(endpoint, out var address) ? address :
            endpoint is not null && IPEndPoint.TryParse(endpoint, out var remote) ? remote.Address : null;
        var now = DateTimeOffset.UtcNow;
        var active = bans.SnapshotActive(now);
        string? account = null;
        // A guest transfer must obey the same account-ban lookup as an ordinary
        // unauthenticated connection; its guest marker must not hide a known UUID.
        var banIdentity = connection.TrustedTransferAccountId == $"guest:{playerName}"
            ? connection with { TrustedTransferAccountId = null } : connection;
        if (active.Any(b => b.Subject.Kind == GlobalBanSubjectKind.Account &&
            (banIdentity.TrustedTransferAccountId is not null || string.Equals(b.Subject.Value, playerName, StringComparison.OrdinalIgnoreCase))))
            account = (await accounts.IdentifyConnectionAsync(playerName, banIdentity, token).ConfigureAwait(false))?.Name;
        var match = GlobalBanService.MatchActive(active, new(playerName, account, connection.ClientUuid, ip), now);
        if (match is not null)
            return PacketProcessingDecision.Reject("admission.banned") with { Disconnect = true, DisconnectMessage = GetText($"Banned: {match.Reason}") };
        if (characterNames?.Evaluate(playerName) is { Rejected: true } rejected)
            return PacketProcessingDecision.Reject("admission.character_name") with
            { Disconnect = true, DisconnectMessage = rejected.Reason ?? GetText("Character name rejected by server policy.") };
        return PacketProcessingDecision.Allow;
    }
}
