using Vega.Contracts.Players;

namespace Vega.Contracts.Authorization;

/// <summary>
/// Resolves effective authorization for a connected player session.
/// Group storage and inheritance remain separate concerns owned by <see cref="IAuthorizationService"/>.
/// </summary>
public interface IPlayerAuthorizationService
{
    bool HasPermission(PlayerId playerId, string permission);
    /// <summary>True only while an existing session is waiting for a fresh permission snapshot.</summary>
    bool IsAwaitingRefresh(PlayerId playerId, PlayerSessionId sessionId) => false;
    /// <summary>Returns the assigned account or temporary group before any session elevation.</summary>
    string? GetAssignedGroupName(PlayerId playerId, PlayerSessionId sessionId) => null;
    string? GetEffectiveGroupName(PlayerId playerId) => null;
}
