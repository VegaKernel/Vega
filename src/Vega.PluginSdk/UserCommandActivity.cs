using Vega.Contracts.Commands;

namespace Vega.PluginSdk;

public partial interface IPluginActivity
{
    /// <summary>Whether this host exposes typed policies and observations for the built-in /user command.</summary>
    bool UserCommandsAvailable => false;

    /// <summary>Inspect or veto a permitted and syntactically valid /user operation before account access. Includes console requests.</summary>
    void BeforeUserCommand(Func<UserCommandContext, CommandPolicyDecision> policy) =>
        throw new NotSupportedException("User command policy is unavailable in this host.");

    /// <summary>Observe a permitted /user request on the game thread after it finishes, including veto and failure. No credentials or raw output are provided.</summary>
    void OnUserCommandCompleted(Action<UserCommandCompleted> handler) =>
        throw new NotSupportedException("User command observation is unavailable in this host.");
}
