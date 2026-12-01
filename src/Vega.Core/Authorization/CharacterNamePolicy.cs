using Vega.Contracts.Players;

namespace Vega.Core.Authorization;

/// <summary>World-local admission restrictions, evaluated on the bounded admission workers after built-in checks.</summary>
public sealed class CharacterNamePolicy : ICharacterNamePolicyEvents
{
    public event Func<string, CharacterNameDecision>? BeforeCharacterName;
    public event Func<PlayerAdmissionRequest, AdmissionDecision>? BeforeAdmission;

    /// <summary>Lets admission skip the known-account lookup when no plugin needs it.</summary>
    public bool HasAdmissionPolicies => BeforeAdmission is not null;

    public CharacterNameDecision Evaluate(string name)
    {
        if (BeforeCharacterName is not { } handlers) return CharacterNameDecision.Allow;
        foreach (Func<string, CharacterNameDecision> handler in handlers.GetInvocationList())
        {
            CharacterNameDecision result;
            try { result = handler(name); }
            catch (Exception) { continue; }
            if (result.Rejected) return CharacterNameDecision.Reject(SafeReason(result.Reason));
        }
        return CharacterNameDecision.Allow;
    }

    /// <summary>Connection admission policies, after name policies. A failing handler is skipped (fail open).</summary>
    public AdmissionDecision Evaluate(PlayerAdmissionRequest request)
    {
        if (BeforeAdmission is not { } handlers) return AdmissionDecision.Allow;
        foreach (Func<PlayerAdmissionRequest, AdmissionDecision> handler in handlers.GetInvocationList())
        {
            AdmissionDecision result;
            try { result = handler(request); }
            catch (Exception) { continue; }
            if (result.Rejected) return AdmissionDecision.Reject(SafeReason(result.Reason));
        }
        return AdmissionDecision.Allow;
    }

    private static string? SafeReason(string? reason) =>
        reason is { Length: > 0 and <= 256 } && !reason.Any(char.IsControl) ? reason : null;
}
