using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Operations;
using Vega.Contracts.Authorization;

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
        // Plugin replacements pass through native transforms/moderation below. Unknown native
        // command-like messages are not ordinary public chat and cannot be rewritten here.
        if (!context.IsCommandMessage && BeforePublicChat is { } policies && context.Sender.WorldId == context.WorldId &&
            context.Sender.SessionId is { } session && IsOrdinaryPublicChat(content))
        {
            var policyContext = new PublicChatPolicyContext(context.WorldId, context.Sender.Id, session,
                context.Sender.Name, content, context.Recipients.Count);
            foreach (Func<PublicChatPolicyContext, ChatTextPolicyDecision> policy in policies.GetInvocationList())
            {
                ChatTextPolicyDecision decision;
                try { decision = policy(policyContext with { Content = content }); }
                catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Public chat policy callback failed.")); continue; }
                if (decision.Rejected)
                {
                    string reason = decision.Reason is { Length: > 0 and <= 256 } candidate && !candidate.Any(char.IsControl)
                        ? candidate : GetText("Chat message rejected by server policy.");
                    return new(false, true, Array.Empty<ChatDelivery>(), reason);
                }
                if (decision.Replacement is { } replacement && IsValidReplacement(replacement))
                {
                    changed |= replacement != content;
                    content = replacement;
                }
            }
        }
        if (BeforeChatMessage is { } messagePolicies && context.Sender.WorldId == context.WorldId &&
            context.Sender.SessionId is { } messageSession &&
            (context.IsCommandMessage ? context.Kind != ChatMessageKind.Public : IsOrdinaryPublicChat(content)))
        {
            var messageContext = new ChatMessagePolicyContext(context.WorldId, context.Sender.Id, messageSession,
                context.Sender.Name, context.IsCommandMessage ? context.Kind : ChatMessageKind.Public, content, context.Recipients.Count);
            foreach (Func<ChatMessagePolicyContext, ChatTextPolicyDecision> policy in messagePolicies.GetInvocationList())
            {
                ChatTextPolicyDecision decision;
                try { decision = policy(messageContext with { Content = content }); }
                catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Chat message policy callback failed.")); continue; }
                if (decision.Rejected)
                {
                    string reason = decision.Reason is { Length: > 0 and <= 256 } candidate && !candidate.Any(char.IsControl)
                        ? candidate : GetText("Chat message rejected by server policy.");
                    return new(false, true, Array.Empty<ChatDelivery>(), reason);
                }
                if (decision.Replacement is { } replacement && IsValidMessageReplacement(replacement, messageContext.Kind))
                { changed |= replacement != content; content = replacement; }
            }
        }
        foreach (IChatContentTransform transform in transforms)
        {
            ChatContentTransformResult result = transform.Transform(context, content);
            content = result.Content ?? string.Empty;
            changed |= result.Changed;
        }

        foreach (IChatModerationRule rule in moderation)
        {
            ChatModerationDecision decision = rule.Evaluate(context, content);
            if (!decision.Allowed)
            {
                return new ChatPipelineResult(
                    false,
                    true,
                    Array.Empty<ChatDelivery>(),
                    decision.Reason ?? "chat.rejected");
            }
        }

        string acceptedText = content;
        if (context.PreserveContent && !string.Equals(content, context.Content, StringComparison.Ordinal))
            return new(false, true, Array.Empty<ChatDelivery>(), GetText("Chat message rejected by server policy."));
        if (decorateAccepted is not null && !context.IsCommandMessage && !context.PreserveContent && content.Contains('@'))
        {
            var decorated = decorateAccepted.Transform(context, content);
            content = decorated.Content;
            changed |= decorated.Changed;
        }

        GroupSnapshot? senderGroup = group?.Invoke(context.Sender);
        GroupChatPresentation? style = senderGroup?.Presentation is { IsValid: true } valid ? valid : null;
        if (ResolveChatPresentation is { } presentation && context.Sender.WorldId == context.WorldId &&
            context.Sender.SessionId.HasValue && (context.IsCommandMessage || IsOrdinaryPublicChat(acceptedText)))
        {
            foreach (Func<ChatPresentationContext, ChatPresentationDecision> handler in presentation.GetInvocationList())
            {
                try
                {
                    var decision = handler(new(context.Sender, senderGroup?.Name, style ?? GroupChatPresentation.Default, context.IsCommandMessage));
                    if (decision.Presentation is { IsValid: true } proposed) style = proposed;
                }
                catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Chat presentation callback failed.")); }
            }
        }
        string senderName = context.Sender.Name;
        ChatColor? color = null;
        if (style is not null && style != GroupChatPresentation.Default)
        {
            senderName = style.Prefix + context.Sender.Name + style.Suffix;
            if (style.Color is { } hex)
                color = new ChatColor(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
            changed |= senderName != context.Sender.Name || color.HasValue;
        }

        var format = context.IsCommandMessage ? null : chatFormat;
        changed |= format is not null;
        string FormatDelivery(string message) => format is null
            ? $"{senderName}: {message}"
            : string.Format(CultureInfo.InvariantCulture, format, senderGroup?.Name ?? "", style?.Prefix ?? "",
                context.Sender.Name, style?.Suffix ?? "", message);

        var deliveries = new ChatDelivery[context.Recipients.Count];
        string? defaultDelivery = null;
        for (var index = 0; index < context.Recipients.Count; index++)
        {
            PlayerSnapshot recipient = context.Recipients[index];
            string rendered = content;
            foreach (IChatRecipientRenderer renderer in context.PreserveContent ? Array.Empty<IChatRecipientRenderer>() : renderers)
            {
                ChatRecipientRenderResult result = renderer.Render(context, recipient, rendered);
                rendered = result.Content ?? string.Empty;
                changed |= result.Changed;
            }

            deliveries[index] = new ChatDelivery(
                recipient.Id,
                rendered == content
                    ? defaultDelivery ??= FormatDelivery(content)
                    : FormatDelivery(rendered))
            {
                Color = color,
                SenderDisplayName = senderName != context.Sender.Name ? senderName : null
            };
        }

        return new ChatPipelineResult(
            true,
            changed,
            Array.AsReadOnly(deliveries)) { PublicContent = acceptedText };
    }

    public void ObserveAccepted(ChatMessageContext context, ChatPipelineResult result)
    {
        if (context.IsCommandMessage || !result.Allowed || result.PublicContent is not { } content ||
            context.Sender.WorldId != context.WorldId || context.Sender.SessionId is not { } sessionId ||
            !IsOrdinaryPublicChat(context.Content)) return;
        logger?.Log(OperationsLogLevel.Information, "chat", $"{context.Sender.Name}: {content}", correlationId: sessionId.ToString());
        if (Accepted is not { } handlers) return;
        var delivered = result.Deliveries.Select(value => value.RecipientId).ToHashSet();
        var recipients = context.Recipients.Where(p => p.WorldId == context.WorldId && p.SessionId.HasValue && delivered.Contains(p.Id))
            .Select(p => new ChatRecipientSession(p.Id, p.SessionId!.Value)).ToArray();
        var observation = new PublicChatAcceptedObservation(context.WorldId, context.Sender.Id,
            sessionId, content, result.Deliveries.Count, result.RequiresCustomDelivery) { Recipients = Array.AsReadOnly(recipients) };
        foreach (Action<PublicChatAcceptedObservation> handler in handlers.GetInvocationList())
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
