using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Contracts.Commands;

/// <summary>The operations supported by the built-in /user command.</summary>
public enum UserCommandAction { Help, Add, Delete, Password, Group }

/// <summary>A parsed /user request. TargetGroup is set only for add and group; passwords and raw arguments are never exposed.</summary>
public readonly record struct UserCommandContext(WorldId WorldId, UserCommandAction Action,
    string ActorName, bool IsServer, PlayerId? PlayerId, PlayerSessionId? SessionId,
    string? TargetAccount, string? TargetGroup);

/// <summary>The outcome of an accepted request, including a restrictive veto or failed operation.</summary>
public readonly record struct UserCommandCompleted(UserCommandContext Command, CommandExecutionStatus Status, string? ErrorCode);

/// <summary>World-local host events for the built-in /user command. Plugin registrations belong to their activation.</summary>
public interface IUserCommandEvents
{
    event Func<UserCommandContext, CommandPolicyDecision>? Before;
    event Action<UserCommandCompleted>? Completed;
}
