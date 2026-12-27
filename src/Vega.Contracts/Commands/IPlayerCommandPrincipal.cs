using Vega.Contracts.Players;

namespace Vega.Contracts.Commands;

public interface IPlayerCommandPrincipal : ICommandCulturePrincipal
{
    PlayerId PlayerId { get; }

    PlayerSessionId? SessionId => null;

    string PlayerName { get; }

    string? AccountName { get; }

    /// <summary>True only for a direct, ready gameplay session eligible to defer a requested command.</summary>
    bool CanDeferCommands => false;
}
