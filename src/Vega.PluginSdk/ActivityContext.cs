using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>World-local observations and restrictive player command/public chat policies.</summary>
public interface IPluginActivity
{
    /// <summary>Reports whether the host provides authentication observations for player sessions.</summary>
    bool AuthenticationAvailable { get; }
    /// <summary>Reports whether accepted public chat can be observed.</summary>
    bool PublicChatAvailable { get; }
    /// <summary>Publish ordinary player text through the public chat pipeline. Call on the game thread, e.g. from a RunIo completion.</summary>
    ValueTask<PlayerOperationResult> PublishPublicChatAsync(PlayerSnapshot sender, string text, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());
    /// <summary>Reports whether completed player commands can be observed.</summary>
    bool CommandCompletionAvailable { get; }

    /// <summary>Reports whether the host accepts policies that can restrict player commands.</summary>
    bool PlayerCommandPolicyAvailable => false;
    /// <summary>Reports whether the host accepts policies that can transform or suppress public chat.</summary>
    bool PublicChatPolicyAvailable => false;

    /// <summary>Checks the exact current authentication tenure without exposing credentials.</summary>
    bool TryGetAuthentication(PlayerSnapshot player, out PlayerAccountBinding binding);

    /// <summary>Obsolete queued establishments are omitted; revalidate before subsequent operations.</summary>
    void OnAuthenticationEstablished(Action<PlayerAccountBinding> handler);
    /// <summary>Historical tenure end, even if the connection slot has already been reused.</summary>
    void OnAuthenticationEnded(Action<PlayerAuthenticationEnded> handler);
    /// <summary>Subscribes to public chat after it passes the host's chat policies.</summary>
    void OnPublicChatAccepted(Action<PublicChatAcceptedObservation> handler);
    /// <summary>Only authorized executed commands returning a result, including unsuccessful results.</summary>
    void OnCommandCompleted(Action<CommandCompletedObservation> handler);

    /// <summary>Synchronous, restrictive policy after dispatch permission checks. No arguments, console commands, or authority grants.</summary>
    void BeforePlayerCommand(Func<PlayerCommandPolicyContext, CommandPolicyDecision> policy) =>
        throw new NotSupportedException("Player command policy is unavailable in this host.");

    /// <summary>Synchronous ordinary chat transform/veto; built-in transforms and moderation still apply.</summary>
    void BeforePublicChat(Func<PublicChatPolicyContext, PublicChatPolicyDecision> policy) =>
        throw new NotSupportedException("Public chat policy is unavailable in this host.");
}
