using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>The current player and resolved command name. No arbitrary command arguments or credentials.</summary>
public readonly record struct PlayerCommandContext(PluginPlayer Player, string CommandName, string InvokedName);

/// <summary>The current player and typed chat text. The host has already verified the exact session.</summary>
public readonly record struct PlayerChatContext(PluginPlayer Player, ChatMessageKind Kind, string Content, int RecipientCount);

/// <summary>Plugin subscriptions and operations for Chat.</summary>
public partial interface IPluginChat
{
    /// <summary>Reports whether accepted public chat can be observed.</summary>
    bool PublicChatAvailable { get; }

    /// <summary>Publish ordinary player text through the public chat pipeline. Call on the game thread, e.g. from a RunIo completion.</summary>
    ValueTask<PlayerOperationResult> PublishPublicChatAsync(PlayerSnapshot sender, string text, CancellationToken cancellationToken = default);

    /// <summary>Reports whether the host accepts policies that can transform or suppress public chat.</summary>
    bool PublicChatPolicyAvailable { get; }

    /// <summary>Reports whether typed chat-command bodies and public messages can be filtered.</summary>
    bool ChatMessagePolicyAvailable { get; }

    /// <summary>Applies a synchronous text policy to public chat and resolved /whisper, /reply, /party and /me bodies before built-in moderation. Explicitly includes private/team messages; never receives other command arguments.</summary>
    void BeforeChatMessage(Func<PlayerChatContext, ChatTextPolicyDecision> policy);

    /// <summary>Reports whether display-only chat presentation overrides are supported.</summary>
    bool ChatPresentationAvailable { get; }

    /// <summary>Resolves prefix, suffix and color after moderation. Return Keep to preserve the effective group's presentation; return Replace to override it without modifying permissions or chat content. Called inline for an exact session; keep it fast and thread-safe.</summary>
    void OnChatPresentation(Func<ChatPresentationContext, ChatPresentationDecision> resolve);

    /// <summary>Subscribes to public chat after it passes the host's chat policies.</summary>
    void OnPublicChatAccepted(Action<PublicChatAcceptedObservation> handler);

    /// <summary>Synchronous ordinary chat transform/veto; built-in transforms and moderation still apply.</summary>
    void BeforePublicChat(Func<PlayerChatContext, ChatTextPolicyDecision> policy);
}

/// <summary>Plugin subscriptions and operations for Authentication.</summary>
public partial interface IPluginAuthentication
{
    /// <summary>Reports whether the host provides authentication observations for player sessions.</summary>
    bool AuthenticationAvailable { get; }

    /// <summary>Reports whether restrictive policies can run before authentication commits in this world.</summary>
    bool AuthenticationPolicyAvailable { get; }

    /// <summary>Whether character-name admission policies are available in this world.</summary>
    bool CharacterNamePolicyAvailable { get; }

    /// <summary>Checks the proposed native name before the player enters the world. Returning Reject denies admission, never renames the identity. Runs on a bounded admission worker after built-in checks; keep it short and thread-safe.</summary>
    void BeforeCharacterName(Func<string, CharacterNameDecision> policy);

    /// <summary>Decides whether a connection may enter the world, after whitelist, bans and name policies.
    /// The request carries the GeoIP country code and whether the address is local, never the raw address.
    /// Return Reject(reason) to disconnect before the world is sent. Runs on a bounded admission worker;
    /// keep it short, in-memory and thread-safe. A throwing policy is skipped. Available when <see cref="CharacterNamePolicyAvailable"/>.</summary>
    void BeforeAdmission(Func<PlayerAdmissionRequest, AdmissionDecision> policy);

    /// <summary>Checks the exact current authentication tenure without exposing credentials.</summary>
    bool TryGetAuthentication(PlayerSnapshot player, out PlayerAccountBinding binding);

    /// <summary>Obsolete queued establishments are omitted; revalidate before subsequent operations.</summary>
    void OnAuthenticationEstablished(Action<PlayerAccountBinding> handler);

    /// <summary>Runs inline on the authenticating thread after identity checks and before a binding exists.
    /// Return Reject to veto this attempt. Keep the callback short and thread-safe.
    /// For registration the account already exists. The event carries no passwords, UUIDs or transfer tokens.</summary>
    void BeforeAuthentication(Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision> policy);

    /// <summary>Historical tenure end, even if the connection slot has already been reused.</summary>
    void OnAuthenticationEnded(Action<PlayerAuthenticationEnded> handler);
}

/// <summary>Plugin subscriptions and operations for CommandEvents.</summary>
public partial interface IPluginCommandEvents
{
    /// <summary>Whether this world accepts additional lines for the built-in /ui and /userinfo reply.</summary>
    bool UserInfoAvailable { get; }

    /// <summary>Return a localized line for the viewer or null to omit it. Called synchronously for a resolved target. Check Viewer.HasPermission before disclosing restricted details.</summary>
    void OnUserInfo(Func<UserInfoQuery, MessageDescriptor?> contribute);

    /// <summary>Reports whether completed player commands can be observed.</summary>
    bool CommandCompletionAvailable { get; }

    /// <summary>Reports whether the host accepts policies that can restrict player commands.</summary>
    bool PlayerCommandPolicyAvailable { get; }

    /// <summary>Only authorized executed commands returning a result, including unsuccessful results.</summary>
    void OnCommandCompleted(Action<CommandCompletedObservation> handler);

    /// <summary>Synchronous, restrictive policy after dispatch permission checks. No arguments, console commands, or authority grants.</summary>
    void BeforePlayerCommand(Func<PlayerCommandContext, CommandPolicyDecision> policy);
}

/// <summary>Internal composite implemented by the host's activity owner.</summary>
internal interface IPluginActivity : IPluginChat, IPluginAuthentication, IPluginCommandEvents { }
