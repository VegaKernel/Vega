namespace Vega.Contracts.Players;

/// <summary>Additional admission restriction on the proposed native character name. Never changes account identity.</summary>
public readonly record struct CharacterNameDecision(bool Rejected, string? Reason = null)
{
    public static CharacterNameDecision Allow => default;
    public static CharacterNameDecision Reject(string? reason = null) => new(true, reason);
}

public interface ICharacterNamePolicyEvents
{
    event Func<string, CharacterNameDecision>? BeforeCharacterName;
}
