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

        private string? CurrentAddress(PlayerSnapshot expected)
        {
            if (expected.SessionId is null || expected.WorldId != world || players is null ||
                !players.TryGet(expected.Id, out var current) || current is null ||
                current.SessionId != expected.SessionId || current.WorldId != world)
                return null;
            var endpoint = current.Connection?.EffectiveEndpoint ?? current.RemoteEndpoint;
            if (IPAddress.TryParse(endpoint, out var address)) return address.ToString();
            return endpoint is not null && IPEndPoint.TryParse(endpoint, out var parsed) ? parsed.Address.ToString() : null;
        }
    }
}
