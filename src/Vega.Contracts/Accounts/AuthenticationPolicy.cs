using Vega.Contracts.Players;

namespace Vega.Contracts.Accounts;

/// <summary>The verified source of an attempted account binding.</summary>
public enum PlayerAuthenticationMethod { Password, UuidReconnect, TrustedTransfer, Registration }

/// <summary>World-local authentication metadata. The session and account are fixed by the host.</summary>
public readonly record struct PlayerAuthenticationAttempt(PlayerId PlayerId, PlayerSessionId SessionId,
    AccountId AccountId, string AccountName, PlayerAuthenticationMethod Method)
{
    /// <summary>Permanent group of the verified account, excluding temporary roles.</summary>
    public string GroupName { get; init; } = string.Empty;
    /// <summary>Account revision that the host will compare when recording this login.</summary>
    public long AccountRevision { get; init; }
}

/// <summary>A policy can veto this binding. Allow continues the host's normal validation.</summary>
public readonly record struct AuthenticationPolicyDecision(bool Rejected)
{
    public static AuthenticationPolicyDecision Allow => default;
    public static AuthenticationPolicyDecision Reject => new(true);
}

/// <summary>Host boundary after identity verification and before recording or granting a login.</summary>
public interface IAuthenticationPolicyEvents
{
    event Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision>? BeforeAuthentication;
}
