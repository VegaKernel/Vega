using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Operations;
using Vega.Contracts.Authorization;
using Vega.Core.Scenes;

namespace Vega.Core.Messaging;

public sealed class ChatPipeline : IChatPipeline, IPublicChatObservations, IPublicChatObservationSink, IPublicChatPolicyEvents, IChatPresentationEvents, IChatMessagePolicyEvents
{
    public event Action<PublicChatAcceptedObservation>? Accepted;
    public event Func<PublicChatPolicyContext, ChatTextPolicyDecision>? BeforePublicChat;
    public event Func<ChatPresentationContext, ChatPresentationDecision>? ResolveChatPresentation;
    public event Func<ChatMessagePolicyContext, ChatTextPolicyDecision>? BeforeChatMessage;
    private readonly IChatContentTransform[] transforms;
    private readonly IChatModerationRule[] moderation;
    private readonly IChatRecipientRenderer[] renderers;
    private readonly Func<PlayerSnapshot, GroupSnapshot?>? group;
    private readonly CompositeFormat? chatFormat;
    private readonly IOperationsLogger? logger;

    private readonly IChatContentTransform? decorateAccepted;
    internal SceneVisibilityRuntime? Rooms { get; init; }

    public ChatPipeline(
        IEnumerable<IChatContentTransform>? transforms = null,
        IEnumerable<IChatModerationRule>? moderation = null,
        IEnumerable<IChatRecipientRenderer>? renderers = null,
        Func<PlayerSnapshot, GroupSnapshot?>? group = null,
        IOperationsLogger? logger = null,
        IChatContentTransform? decorateAccepted = null,
        CompositeFormat? chatFormat = null)
    {
        this.transforms = Order(transforms ?? []);
        this.moderation = Order(moderation ?? []);
        this.renderers = Order(renderers ?? []);
        this.group = group;
        this.chatFormat = chatFormat;
        this.logger = logger;
        this.decorateAccepted = decorateAccepted;
    }

    public ChatPipelineResult Process(ChatMessageContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string content = context.Content;
        bool changed = context.PreserveContent;
        bool roomLocal = false;
        if (Rooms is { HasArenas: true } && context.Kind is ChatMessageKind.Public or ChatMessageKind.Party or ChatMessageKind.Emote)
        {
            var audience = Rooms.ChatAudience(context.WorldId, context.Sender, context.Recipients, out roomLocal);
            if (audience is null) return Reject(GetText("The player has no active session."));
            if (!ReferenceEquals(audience, context.Recipients))
            {
                // Vanilla broadcasts globally, even for unformatted text. Deliver only to these sessions.
                context = context with { Recipients = audience };
                changed = true;
            }
        }
        if (ApplyPolicies(context, ref content, ref changed) is { } rejection) return rejection;
        foreach (IChatContentTransform transform in transforms)
        {
            ChatContentTransformResult result = transform.Transform(context, content);
            content = result.Content ?? string.Empty;
            changed |= result.Changed;
        }

        foreach (IChatModerationRule rule in moderation)
        {
            ChatModerationDecision decision = rule.Evaluate(context, content);
            if (!decision.Allowed) return Reject(decision.Reason ?? "chat.rejected");
        }

        string acceptedText = content;
        if (context.PreserveContent && !string.Equals(content, context.Content, StringComparison.Ordinal))
            return Reject(GetText("Chat message rejected by server policy."));
        if (decorateAccepted is not null && !context.IsCommandMessage && !context.PreserveContent && content.Contains('@'))
        {
            var decorated = decorateAccepted.Transform(context, content);
            content = decorated.Content;
            changed |= decorated.Changed;
        }

        return Render(context, content, acceptedText, changed, roomLocal);
    }

    private static ChatPipelineResult Reject(string reason) => new(false, true, [], reason);

    private ChatPipelineResult? ApplyPolicies(ChatMessageContext context, ref string content, ref bool changed)
    {
        if (BeforePublicChat is null && BeforeChatMessage is null) return null;
        // Neither arbitrary command arguments nor another world's sessions belong in chat hooks.
        if (context.Sender.WorldId != context.WorldId || context.Sender.SessionId is not { } session ||
            (context.IsCommandMessage ? context.Kind == ChatMessageKind.Public : !IsOrdinaryPublicChat(content)))
            return null;

        if (!context.IsCommandMessage && BeforePublicChat is { } policies)
        {
            var value = new PublicChatPolicyContext(context.WorldId, context.Sender.Id, session,
                context.Sender.Name, content, context.Recipients.Count);
            foreach (var policy in Delegate.EnumerateInvocationList(policies))
            {
                ChatTextPolicyDecision decision;
                try { decision = policy(value with { Content = content }); }
                catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Public chat policy callback failed.")); continue; }
                if (ApplyDecision(decision, ChatMessageKind.Public, ref content, ref changed) is { } rejection) return rejection;
            }
        }
        if (BeforeChatMessage is { } messagePolicies)
        {
            var value = new ChatMessagePolicyContext(context.WorldId, context.Sender.Id, session,
                context.Sender.Name, context.IsCommandMessage ? context.Kind : ChatMessageKind.Public, content, context.Recipients.Count);
            foreach (var policy in Delegate.EnumerateInvocationList(messagePolicies))
            {
                ChatTextPolicyDecision decision;
                try { decision = policy(value with { Content = content }); }
                catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Chat message policy callback failed.")); continue; }
                if (ApplyDecision(decision, value.Kind, ref content, ref changed) is { } rejection) return rejection;
            }
        }
        return null;
    }

    private static ChatPipelineResult? ApplyDecision(ChatTextPolicyDecision decision, ChatMessageKind kind, ref string content, ref bool changed)
    {
        if (decision.Rejected)
            return Reject(decision.Reason is { Length: > 0 and <= 256 } reason && !reason.Any(char.IsControl)
                ? reason : GetText("Chat message rejected by server policy."));
        if (decision.Replacement is { } replacement && IsValidMessageReplacement(replacement, kind))
        {
            changed |= replacement != content;
            content = replacement;
        }
        return null;
    }

    private GroupChatPresentation? ResolveStyle(ChatMessageContext context, GroupSnapshot? senderGroup, string acceptedText)
    {
        var style = senderGroup?.Presentation is { IsValid: true } valid ? valid : null;
        if (ResolveChatPresentation is not { } handlers || context.Sender.WorldId != context.WorldId ||
            !context.Sender.SessionId.HasValue || !(context.IsCommandMessage || IsOrdinaryPublicChat(acceptedText)))
            return style;

        var input = new ChatPresentationContext(context.Sender, senderGroup?.Name, style ?? GroupChatPresentation.Default, context.IsCommandMessage);
        var prefix = new StyleField(style?.Prefix, senderGroup);
        var suffix = new StyleField(style?.Suffix, senderGroup);
        var color = new StyleField(style?.Color, senderGroup);
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                var offer = handler(input);
                if (!offer.IsValid) continue;
                prefix.Consider(offer.Prefix, offer);
                suffix.Consider(offer.Suffix, offer);
                color.Consider(offer.Color, offer);
            }
            catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Chat presentation callback failed.")); }
        }
        if (prefix.Value == style?.Prefix && suffix.Value == style?.Suffix && color.Value == style?.Color) return style;
        return new(prefix.Value ?? "", suffix.Value ?? "", color.Value);
    }

    private struct StyleField(string? value, GroupSnapshot? group)
    {
        public string? Value = value;
        private int priority = value is null ? 0 : group?.PresentationPriority ?? 0;
        private string? source = group?.PresentationSource;

        public void Consider(string? candidate, in ChatPresentationDecision offer)
        {
            if (candidate is null || offer.Priority < priority ||
                (offer.Priority == priority && string.CompareOrdinal(offer.Source, source) >= 0)) return;
            Value = candidate;
            priority = offer.Priority;
            source = offer.Source;
        }
    }

    private ChatPipelineResult Render(ChatMessageContext context, string content, string acceptedText, bool changed, bool roomLocal)
    {
        GroupSnapshot? senderGroup = group?.Invoke(context.Sender);
        var style = ResolveStyle(context, senderGroup, acceptedText);
        string senderName = context.Sender.Name;
        ChatColor? color = null;
        if (style is not null && style != GroupChatPresentation.Default)
        {
            senderName = style.Prefix + context.Sender.Name + style.Suffix;
            if (style.Color is { } hex)
                color = new ChatColor(Channel(hex, 0), Channel(hex, 2), Channel(hex, 4));
            changed |= senderName != context.Sender.Name || color.HasValue;
        }

        static byte Channel(string hex, int offset) => byte.Parse(hex.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        var format = context.IsCommandMessage ? null : chatFormat;
        changed |= format is not null;
        string FormatDelivery(string message) => format is null
            ? $"{senderName}: {message}"
            : string.Format(CultureInfo.InvariantCulture, format, senderGroup?.Name ?? "", style?.Prefix ?? "",
                context.Sender.Name, style?.Suffix ?? "", message);

        var audience = context.Recipients;
        var deliveries = new ChatDelivery[audience.Count];
        string? displayName = senderName != context.Sender.Name ? senderName : null;
        string? defaultDelivery = null;
        if (renderers.Length == 0 || context.PreserveContent)
        {
            defaultDelivery = deliveries.Length == 0 ? string.Empty : FormatDelivery(content);
            for (int i = 0; i < deliveries.Length; i++)
                deliveries[i] = new(audience[i].Id, defaultDelivery) { Color = color, SenderDisplayName = displayName };
        }
        else
        {
            for (int index = 0; index < deliveries.Length; index++)
            {
                PlayerSnapshot recipient = audience[index];
                string rendered = content;
                foreach (IChatRecipientRenderer renderer in renderers)
                {
                    ChatRecipientRenderResult result = renderer.Render(context, recipient, rendered);
                    rendered = result.Content ?? string.Empty;
                    changed |= result.Changed;
                }
                string text = rendered == content ? defaultDelivery ??= FormatDelivery(content) : FormatDelivery(rendered);
                deliveries[index] = new(recipient.Id, text) { Color = color, SenderDisplayName = displayName };
            }
        }

        return new ChatPipelineResult(
            true,
            changed,
            Array.AsReadOnly(deliveries))
        {
            PublicContent = acceptedText,
            RoomLocal = roomLocal,
            // A recipient's delivery can include private translations or mention highlights.
            FormattedText = Accepted is null || context.IsCommandMessage || deliveries.Length == 0 ? null
                : content == acceptedText && defaultDelivery is not null ? defaultDelivery : FormatDelivery(acceptedText)
        };
    }

    public void ObserveAccepted(ChatMessageContext context, ChatPipelineResult result)
    {
        if (context.IsCommandMessage || !result.Allowed || result.PublicContent is not { } content ||
            context.Sender.WorldId != context.WorldId || context.Sender.SessionId is not { } sessionId ||
            !IsOrdinaryPublicChat(context.Content)) return;
        logger?.Log(OperationsLogLevel.Information, "chat", $"{context.Sender.Name}: {content}", correlationId: sessionId.ToString());
        if (Accepted is not { } handlers) return;
        var recipients = new ChatRecipientSession[result.Deliveries.Count];
        int count = 0;
        ChatColor? color = null;
        for (int i = 0; i < recipients.Length; i++)
        {
            var delivery = result.Deliveries[i];
            var recipient = delivery.ResolveRecipient(context.Recipients, i);
            if (recipient is null || recipient.WorldId != context.WorldId || recipient.SessionId is not { } session) continue;
            if (count == 0) color = delivery.Color;
            else if (color != delivery.Color) color = null;
            recipients[count++] = new(recipient.Id, session);
        }
        if (count != recipients.Length) Array.Resize(ref recipients, count);
        var observation = new PublicChatAcceptedObservation(context.WorldId, context.Sender.Id,
            sessionId, content, result.Deliveries.Count, result.RequiresCustomDelivery)
            { FormattedText = result.FormattedText, Color = color, Recipients = Array.AsReadOnly(recipients), RoomLocal = result.RoomLocal };
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(observation); }
            catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Public chat observation callback failed.")); }
        }
    }

    private static bool IsOrdinaryPublicChat(string content) =>
        !string.IsNullOrWhiteSpace(content) && content[0] is not ('/' or '.');

    internal static bool IsValidReplacement(string content) =>
        content is { Length: <= 1024 } && IsOrdinaryPublicChat(content) && !content.Any(char.IsControl);

    internal static bool IsValidMessageReplacement(string content, ChatMessageKind kind) => kind == ChatMessageKind.Public
        ? IsValidReplacement(content)
        : content is { Length: <= 512 } && !string.IsNullOrWhiteSpace(content) && !content.Any(char.IsControl);

    private static T[] Order<T>(IEnumerable<T> stages) => stages
        .Select((stage, index) => (Stage: stage, Index: index))
        .OrderBy(static entry => entry.Stage switch
        {
            IChatContentTransform transform => transform.Order,
            IChatModerationRule rule => rule.Order,
            IChatRecipientRenderer renderer => renderer.Order,
            _ => 0
        })
        .ThenBy(static entry => entry.Index)
        .Select(static entry => entry.Stage)
        .ToArray();
}
