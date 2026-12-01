using Vega.Contracts.Commands;

namespace Vega.PluginSdk;

public partial interface IPluginCommandEvents
{
    /// <summary>Whether this host exposes typed policies and observations for the built-in /user command.</summary>
    bool UserCommandsAvailable { get; }

    /// <summary>Inspect or veto a permitted and syntactically valid /user operation before account access. Includes console requests.</summary>
    void BeforeUserCommand(Func<UserCommandContext, CommandPolicyDecision> policy);

    /// <summary>Observe a permitted /user request on the game thread after it finishes, including veto and failure. No credentials or raw output are provided.</summary>
    void OnUserCommandCompleted(Action<UserCommandCompleted> handler);
}
