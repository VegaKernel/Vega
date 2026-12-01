using Vega.Contracts.Networking;

namespace Vega.Contracts.Players;

/// <summary>Additional admission restriction on the proposed native character name. Never changes account identity.</summary>
public readonly record struct CharacterNameDecision(bool Rejected, string? Reason = null)
{
    public static CharacterNameDecision Allow => default;
    public static CharacterNameDecision Reject(string? reason = null) => new(true, reason);
}

/// <summary>Detached pre-world connection facts. Never carries the raw address, client UUID or credentials.</summary>
/// <param name="CharacterName">Proposed native character name.</param>
/// <param name="CountryCode">Upper-case ISO 3166-1 alpha-2 code from the server's GeoIP database
/// (<c>config/GeoIP/GeoLite2-Country.mmdb</c>). Null when GeoIP is not installed, the address is local or unknown.</param>
/// <param name="IsLocalAddress">Loopback, private, link-local or unique-local address, e.g. a LAN test or a proxy on the same host.</param>
/// <param name="Platform">Client-reported platform; not an attestation.</param>
public sealed record PlayerAdmissionRequest(string CharacterName, string? CountryCode, bool IsLocalAddress, ClientPlatformInfo Platform)
{
    /// <summary>Account the server recognises by its remembered client UUID and address, i.e. the account automatic
    /// login will use. Null for unknown players and guests; they can still log in manually after entering.</summary>
    public string? KnownAccount { get; init; }

    internal Func<string, bool>? KnownAccountPermissions { get; init; }

    /// <summary>Whether the current group of <see cref="KnownAccount"/> grants the permission. False without a known account.
    /// Rejecting here keeps a locked server silent: the player never enters, so no join/leave messages are shown.</summary>
    public bool KnownAccountHasPermission(string permission) => KnownAccountPermissions?.Invoke(permission) == true;
}

/// <summary>Plugin admission verdict. Reject disconnects before the world is sent; the reason is shown to the client.</summary>
public readonly record struct AdmissionDecision(bool Rejected, string? Reason = null)
{
    public static AdmissionDecision Allow => default;
    public static AdmissionDecision Reject(string? reason = null) => new(true, reason);
}

public interface ICharacterNamePolicyEvents
{
    event Func<string, CharacterNameDecision>? BeforeCharacterName;

    /// <summary>Evaluated after whitelist, bans and character-name policies.</summary>
    event Func<PlayerAdmissionRequest, AdmissionDecision>? BeforeAdmission;
}
