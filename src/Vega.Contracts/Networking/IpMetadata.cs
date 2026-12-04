namespace Vega.Contracts.Networking;

/// <summary>Detached local GeoIP country, continent and ASN metadata. A missing field means the corresponding database has no record.</summary>
public sealed record IpMetadata(
    string? Country,
    string? CountryCode,
    string? Continent,
    long? Asn,
    string? Organization);
