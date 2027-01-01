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
    /// <summary>The host verified a usable client UUID and an effective address from a direct or trusted connection.
    /// Neither value is a credential. The policy never receives their raw values.</summary>
    public bool HasConnectionIdentity { get; init; }
    /// <summary>Both values exactly match the account's last recorded sign-in. Not proof of a second factor.</summary>
    public bool MatchesLastConnection { get; init; }
    /// <summary>The saved client UUID matches and a known IPv4 address shares the first two octets.
    /// A second-factor policy hint only. This never authorizes passwordless login.</summary>
    public bool MatchesKnownIpv4Network { get; init; }
}

/// <summary>A policy can veto this binding. Allow continues the host's normal validation.</summary>
public readonly record struct AuthenticationPolicyDecision(bool Rejected)
{
    /// <summary>Optional display hint for this rejected attempt. Cancel when the Telegram request ends.</summary>
    public CancellationToken TelegramConfirmation { get; init; }
    public static AuthenticationPolicyDecision Allow => default;
    public static AuthenticationPolicyDecision Reject => new(true);
}

/// <summary>Host boundary after identity verification and before recording or granting a login.</summary>
public interface IAuthenticationPolicyEvents
{
    event Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision>? BeforeAuthentication;
}
