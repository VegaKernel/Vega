using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Contracts.Commands;

/// <summary>A single resolved /userinfo target and the principal who will receive the reply.</summary>
public sealed record UserInfoQuery(WorldId WorldId, PlayerId TargetId, PlayerSessionId TargetSession,
    string TargetName, ICommandPrincipal Viewer);

/// <summary>An optional localized addition to one /userinfo reply.</summary>
public readonly record struct UserInfoLine(MessageDescriptor? Message);

/// <summary>World-local contribution point after native user information and visibility checks.</summary>
public interface IUserInfoContributions
{
    event Func<UserInfoQuery, UserInfoLine>? CollectLine;
}
