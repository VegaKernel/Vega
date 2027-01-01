using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Contracts.Authorization;

namespace Vega.Contracts.Messaging;

public sealed record ChatMessageContext(
    WorldId WorldId,
    PlayerSnapshot Sender,
    string Content,
    IReadOnlyList<PlayerSnapshot> Recipients)
{
    /// <summary>Whispers, party chat and emotes are commands with their own audiences.</summary>
    public bool IsCommandMessage { get; init; }
    /// <summary>Known typed chat-command body, never arbitrary command arguments.</summary>
    public ChatMessageKind Kind { get; init; }
    /// <summary>Literal command-shaped public text must retain its original characters. Moderation may still reject it.</summary>
    public bool PreserveContent { get; init; }
}

public enum ChatMessageKind { Public, Whisper, Reply, Party, Emote }

public readonly record struct ChatContentTransformResult(string Content, bool Changed = false);

public readonly record struct ChatModerationDecision(bool Allowed, string? Reason = null)
{
    public static ChatModerationDecision Allow { get; } = new(true);

    public static ChatModerationDecision Reject(string reason) => new(false, reason);
}

public readonly record struct ChatRecipientRenderResult(string Content, bool Changed = false);

/// <summary>RGB chat text color, with each channel in the range 0–255.</summary>
public readonly record struct ChatColor(byte Red, byte Green, byte Blue)
{
    /// <summary>Standard readable colors for server-generated messages. Explicit chat colors take precedence.</summary>
    public static ChatColor ForSeverity(MessageSeverity severity) => severity switch
    {
        MessageSeverity.Info => new(255, 235, 128),
        MessageSeverity.Success => new(120, 220, 125),
        MessageSeverity.Warning => new(255, 170, 70),
        MessageSeverity.Error => new(255, 105, 105),
        _ => new(255, 255, 255)
    };
}

/// <summary>One rendered message. All recipients of the same text can share its string.</summary>
public readonly record struct ChatDelivery(PlayerId RecipientId, string Content)
{
    public ChatColor? Color { get; init; }
    public string? SenderDisplayName { get; init; }

    /// <summary>Resolves the original session in the captured audience, even if a pipeline filtered or reordered messages.</summary>
    public PlayerSnapshot? ResolveRecipient(IReadOnlyList<PlayerSnapshot> audience, int index)
    {
        if ((uint)index < (uint)audience.Count)
        {
            var recipient = audience[index];
            if (recipient.Id == RecipientId) return recipient;
        }
        for (int i = 0; i < audience.Count; i++)
            if (audience[i].Id == RecipientId) return audience[i];
        return null;
    }
}

public sealed record ChatPipelineResult(
    bool Allowed,
    bool RequiresCustomDelivery,
    IReadOnlyList<ChatDelivery> Deliveries,
    string? RejectionReason = null)
{
    /// <summary>The sender was in a room with shared chat disabled when the audience was captured.</summary>
    public bool RoomLocal { get; init; }
    /// <summary>Accepted common text before any recipient-specific rendering.</summary>
    public string? PublicContent { get; init; }
    /// <summary>Common moderated line with sender presentation, before mentions and per-recipient rendering.</summary>
    public string? FormattedText { get; init; }
}

public readonly record struct ChatRecipientSession(PlayerId PlayerId, PlayerSessionId SessionId);

/// <summary>Accepted ordinary public chat. Recipients identifies the eligible sessions at acceptance time.</summary>
public readonly record struct PublicChatAcceptedObservation(WorldId WorldId, PlayerId PlayerId,
    PlayerSessionId SessionId, string Content, int RecipientCount, bool RequiresCustomDelivery)
{
    /// <summary>When true, keep this message inside the listed sessions. Do not relay it to other worlds.</summary>
    public bool RoomLocal { get; init; }
    /// <summary>Server-formatted public line suitable for relaying. Excludes all recipient-specific changes.</summary>
    public string? FormattedText { get; init; }
    /// <summary>Effective chat color after presentation hooks. Null when no common color was set.</summary>
    public ChatColor? Color { get; init; }
    public IReadOnlyList<ChatRecipientSession> Recipients { get; init; } = [];
}

public interface IPublicChatObservations
{
    event Action<PublicChatAcceptedObservation>? Accepted;
}

/// <summary>Ordinary public text, with exact session identity and no raw connection metadata.</summary>
public readonly record struct PublicChatPolicyContext(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    string PlayerName, string Content, int RecipientCount);

/// <summary>Replace message text or reject it; never changes its sender, recipients, or built-in moderation.</summary>
public readonly record struct ChatTextPolicyDecision(bool Rejected, string? Replacement = null, string? Reason = null)
{
    public static ChatTextPolicyDecision Allow => default;
    public static ChatTextPolicyDecision Reject(string? reason = null) => new(true, Reason: reason);
    public static ChatTextPolicyDecision Replace(string content) => new(false, content);
}

/// <summary>Host policy boundary. Plugins subscribe through the lifetime-managed SDK.</summary>
public interface IPublicChatPolicyEvents
{
    event Func<PublicChatPolicyContext, ChatTextPolicyDecision>? BeforePublicChat;
}

/// <summary>Typed user-visible chat body, including a resolved private/team/emote audience. No command syntax or credentials.</summary>
public readonly record struct ChatMessagePolicyContext(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    string PlayerName, ChatMessageKind Kind, string Content, int RecipientCount);

/// <summary>Host extension for the text of public chat and supported chat commands.</summary>
public interface IChatMessagePolicyEvents
{
    event Func<ChatMessagePolicyContext, ChatTextPolicyDecision>? BeforeChatMessage;
}

/// <summary>Display-only context after moderation, with the current effective group and presentation. Never grants permissions.</summary>
public readonly record struct ChatPresentationContext(PlayerSnapshot Sender, string? GroupName,
    GroupChatPresentation Presentation, bool IsCommandMessage);

/// <summary>Proposes only the chat fields this provider owns. Higher priorities win independently per field.</summary>
/// <param name="Priority">Positive priority. Typical values are 10 for rewards, 15 for clans, 20 for temporary roles and 30 for personal settings.</param>
/// <param name="Prefix">Text before the name. Null inherits, empty hides it.</param>
/// <param name="Suffix">Text after the name. Null inherits, empty hides it.</param>
/// <param name="Color">Six hexadecimal RGB digits, or null to inherit.</param>
public readonly record struct ChatPresentationDecision(int Priority, string? Prefix = null, string? Suffix = null, string? Color = null)
{
    internal string? Source { get; init; }
    internal bool IsValid => Priority > 0 && (Prefix is null || GroupChatPresentation.ValidAffix(Prefix)) &&
        (Suffix is null || GroupChatPresentation.ValidAffix(Suffix)) && GroupChatPresentation.ValidColor(Color);
    public static ChatPresentationDecision Keep => default;
    public static ChatPresentationDecision Replace(GroupChatPresentation presentation) =>
        new(1, presentation.Prefix, presentation.Suffix, presentation.Color);
}

/// <summary>Host-owned presentation extension, separate from content policies and authorization.</summary>
public interface IChatPresentationEvents
{
    event Func<ChatPresentationContext, ChatPresentationDecision>? ResolveChatPresentation;
}

/// <summary>Host-only notification after the native public chat hook accepts a message.</summary>
public interface IPublicChatObservationSink
{
    void ObserveAccepted(ChatMessageContext context, ChatPipelineResult result);
}

public interface IChatContentTransform
{
    int Order => 0;

    ChatContentTransformResult Transform(ChatMessageContext context, string content);
}

public interface IChatModerationRule
{
    int Order => 0;

    ChatModerationDecision Evaluate(ChatMessageContext context, string content);
}

public interface IChatRecipientRenderer
{
    int Order => 0;

    ChatRecipientRenderResult Render(
        ChatMessageContext context,
        PlayerSnapshot recipient,
        string content);
}

public interface IChatPipeline
{
    ChatPipelineResult Process(ChatMessageContext context);
}
