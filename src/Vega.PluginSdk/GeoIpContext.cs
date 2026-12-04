using Vega.Contracts.Networking;

namespace Vega.PluginSdk;

/// <summary>Local country and autonomous-system lookup using the server's configured GeoIP databases.</summary>
public interface IPluginGeoIp
{
    /// <summary>True while this activation is active and at least one database is available.</summary>
    bool IsAvailable { get; }

    /// <summary>Looks up an IPv4 or IPv6 literal without DNS or network requests. Returns null if no record is available, the address is invalid or the activation is retired.</summary>
    IpMetadata? Lookup(string ipAddress);
}
