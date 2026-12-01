using Vega.Contracts.Players;

namespace Vega.Core.Authorization;

/// <summary>World-local name restrictions, evaluated on the bounded admission workers after built-in checks.</summary>
public sealed class CharacterNamePolicy : ICharacterNamePolicyEvents
{
    public event Func<string, CharacterNameDecision>? BeforeCharacterName;

    public CharacterNameDecision Evaluate(string name)
    {
        if (BeforeCharacterName is not { } handlers) return CharacterNameDecision.Allow;
        foreach (Func<string, CharacterNameDecision> handler in handlers.GetInvocationList())
        {
            CharacterNameDecision result;
            try { result = handler(name); }
            catch (Exception) { continue; }
            if (!result.Rejected) continue;
            return result.Reason is { Length: > 0 and <= 256 } reason && !reason.Any(char.IsControl)
                ? result : CharacterNameDecision.Reject();
        }
        return CharacterNameDecision.Allow;
    }
}
