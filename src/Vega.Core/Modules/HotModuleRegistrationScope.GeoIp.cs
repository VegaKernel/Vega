using System.Net;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginGeoIp(HotModuleRegistrationScope owner, IIpMetadataProvider? provider,
        IPlayerDirectory? players, WorldId? world) : IPluginGeoIp
    {
        public bool IsAvailable => owner.executionGuard.AcceptsCallbacks && provider?.IsAvailable == true;

        public IpMetadata? Lookup(string ipAddress)
        {
            if (!IsAvailable) return null;
            IpMetadata? result = null;
            owner.executionGuard.TryInvoke("geoip.lookup", () => result = Read(ipAddress));
            return owner.executionGuard.AcceptsCallbacks ? result : null;
        }

        public IpMetadata? LookupPlayer(PlayerSnapshot player)
        {
            if (!IsAvailable) return null;
            IpMetadata? result = null;
            owner.executionGuard.TryInvoke("geoip.player", () =>
            {
                var address = CurrentAddress(player);
                if (address is null) return;
                var metadata = Read(address);
                if (CurrentAddress(player) == address) result = metadata;
            });
            return owner.executionGuard.AcceptsCallbacks ? result : null;
        }

        private IpMetadata? Read(string address) => provider!.TryLookup(address, out var metadata) ? metadata : null;

        private string? CurrentAddress(PlayerSnapshot expected) => CurrentPlayerIpAddress(players, world, expected);
    }

    // Shared by the explicit address API and GeoIP, so forwarding and session rules cannot drift.
    private static string? CurrentPlayerIpAddress(IPlayerDirectory? players, WorldId? hostedWorld, PlayerSnapshot expected)
    {
        if (expected.SessionId is not { } session ||
            (hostedWorld is { } world && expected.WorldId != world) || players is null ||
            !players.TryGet(expected.Id, out var current) || current is null ||
            current.SessionId != session || current.WorldId != expected.WorldId)
            return null;

        var connection = current.Connection;
        string? endpoint = connection is null ? current.RemoteEndpoint :
            connection.ForwardingProvenance == ConnectionForwardingProvenance.TrustedForwarder
                ? connection.EffectiveEndpoint
                : connection.TransportEndpoint ?? (connection.ForwardingProvenance == ConnectionForwardingProvenance.Direct
                    ? connection.EffectiveEndpoint ?? current.RemoteEndpoint : null);

        if (!IPAddress.TryParse(endpoint, out var address))
        {
            if (endpoint is null || !IPEndPoint.TryParse(endpoint, out var parsed)) return null;
            address = parsed.Address;
        }
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }
}
