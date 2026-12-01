using System.Net;
using System.Net.Sockets;
using Vega.Core.Authorization;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Bans;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Core.Bans;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Commands.Administration;

public sealed class WorldBanAdmission(IConnectionAdmissionPolicy whitelist, IBanService bans, PlayerAccountSessionService accounts,
    CharacterNamePolicy? characterNames = null, IIpMetadataProvider? geoIp = null)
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
        if (active.Any(b => b.Subject.Kind == GlobalBanSubjectKind.Account &&
            (connection.TrustedTransferAccountId is not null || string.Equals(b.Subject.Value, playerName, StringComparison.OrdinalIgnoreCase))))
            account = (await accounts.IdentifyConnectionAsync(playerName, connection, token).ConfigureAwait(false))?.Name;
        var match = GlobalBanService.MatchActive(active, new(playerName, account, connection.ClientUuid, ip), now);
        if (match is not null)
            return PacketProcessingDecision.Reject("admission.banned") with { Disconnect = true, DisconnectMessage = GetText($"Banned: {match.Reason}") };
        if (characterNames is null) return PacketProcessingDecision.Allow;
        if (characterNames.Evaluate(playerName) is { Rejected: true } name)
            return PacketProcessingDecision.Reject("admission.character_name") with
            { Disconnect = true, DisconnectMessage = name.Reason ?? GetText("Character name rejected by server policy.") };
        bool local = ip is not null && IsLocalAddress(ip);
        string? country = ip is not null && !local && geoIp is not null && geoIp.TryLookup(ip.ToString(), out var metadata)
            ? metadata.CountryCode?.ToUpperInvariant() : null;
        var known = characterNames.HasAdmissionPolicies
            ? await accounts.IdentifyForAdmissionAsync(playerName, connection, token).ConfigureAwait(false) : null;
        var request = new PlayerAdmissionRequest(playerName, country, local, connection.Platform)
            { KnownAccount = known?.Name, KnownAccountPermissions = known?.HasPermission };
        if (characterNames.Evaluate(request) is { Rejected: true } rejected)
            return PacketProcessingDecision.Reject("admission.policy") with
            { Disconnect = true, DisconnectMessage = rejected.Reason ?? GetText("Connection rejected by server policy.") };
        return PacketProcessingDecision.Allow;
    }

    internal static bool IsLocalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
    }
}
