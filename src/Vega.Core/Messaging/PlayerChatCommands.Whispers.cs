using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.Core.Messaging;

public sealed partial class PlayerChatCommands
{
    private static readonly ChatColor WhisperColor = new(147, 112, 219);

    private async ValueTask<CommandExecutionResult> WhisperAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count < 2)
            return new(CommandExecutionStatus.InvalidUsage, "chat.whisper_usage",
                [MessageDescriptor.Info("chat.whisper_usage").WithDefaultText("Whisper Syntax: /whisper <player> <message>")]);
        var matches = PlayerTargetLookup.FindByNameOrSlot(players, invocation.WorldId, invocation.Arguments[0]);
        if (matches.Count == 0)
            return CommandExecutionResult.Failed("chat.target_not_unique", MessageDescriptor.Error("chat.whisper_not_found", invocation.Arguments[0])
                .WithDefaultText("Could not find any player named \"{0}\""));
        if (matches.Count > 1) return Failure("chat.target_not_unique", "Choose one other online player.");
        var sender = Self(invocation);
        if (sender is null && !invocation.Principal.IsServer) return Unavailable();
        if (sender is not null && sender.SessionId == matches[0].SessionId) return Failure("chat.whisper_self", "You cannot whisper to yourself.");
        return await SendWhisperAsync(invocation, sender, matches[0], string.Join(' ', invocation.Arguments.Skip(1)), true, token).ConfigureAwait(false);
    }

    private async ValueTask<CommandExecutionResult> ReplyAsync(CommandInvocation invocation, CancellationToken token)
    {
        var sender = Self(invocation);
        PlayerSnapshot? partner;
        bool found;
        lock (sync)
        {
            if (invocation.Principal.IsServer) found = consolePartners.TryGetValue(invocation.WorldId, out partner);
            else if (sender?.SessionId is { } session) found = partners.TryGetValue(session, out partner);
            else return Unavailable();
        }
        if (!found) return CommandExecutionResult.Failed("chat.no_reply",
            MessageDescriptor.Error("chat.no_reply").WithDefaultText("You haven't previously received any whispers."),
            MessageDescriptor.Info("chat.reply_hint").WithDefaultText("You can use /w to whisper to other players."));
        // TShock's console can send whispers but has no active player slot to receive replies.
        if (partner is null || !IsCurrent(partner))
            return CommandExecutionResult.Failed("chat.whisper_offline", MessageDescriptor.Error("chat.whisper_offline", partner?.Name ?? "Server")
                .WithDefaultText("{0} is offline and cannot receive your reply."));
        return await SendWhisperAsync(invocation, sender, partner, string.Join(' ', invocation.Arguments), false, token).ConfigureAwait(false);
    }

    private async ValueTask<CommandExecutionResult> SendWhisperAsync(CommandInvocation invocation, PlayerSnapshot? sender,
        PlayerSnapshot partner, string content, bool newConversation, CancellationToken token)
    {
        if (content.Length > 512 || newConversation && !Valid(content)) return Usage();
        if (partner.SessionId is not { } recipient || partner.WorldId != invocation.WorldId || !IsCurrent(partner)) return Unavailable();
        lock (sync)
            if (blocked.Contains(recipient))
                return CommandExecutionResult.Failed("chat.whisper_blocked", MessageDescriptor.Error("chat.whisper_blocked", partner.Name)
                    .WithDefaultText("{0} is not accepting whispers."));
        string rendered = content;
        if (sender is not null)
        {
            if (!IsCurrent(sender)) return Unavailable();
            var result = chat.Process(new(sender.WorldId, sender, content, [partner])
                { IsCommandMessage = true, Kind = newConversation ? ChatMessageKind.Whisper : ChatMessageKind.Reply });
            if (!result.Allowed) return Failure("chat.rejected", result.RejectionReason ?? "Chat rejected.");
            if (result.Deliveries.SingleOrDefault(d => d.RecipientId == partner.Id) is not { } delivery) return Unavailable();
            string prefix = $"{delivery.SenderDisplayName ?? sender.Name}: ";
            rendered = delivery.Content.StartsWith(prefix, StringComparison.Ordinal) ? delivery.Content[prefix.Length..] : delivery.Content;
        }
        if (!(await messenger.SendChatMessageAsync(partner, ForPlayer(partner.Id, $"<From {sender?.Name ?? "Server"}> {rendered}"), WhisperColor, token).ConfigureAwait(false)).IsSuccess)
            return Unavailable();
        if (newConversation)
        {
            lock (sync)
            {
                if (IsCurrent(partner) && (sender is null || IsCurrent(sender)))
                {
                    if (sender?.SessionId is { } from) partners[from] = partner;
                    else consolePartners[invocation.WorldId] = partner;
                    partners[recipient] = sender;
                }
            }
        }
        if (sender is null) return CommandExecutionResult.WithMessages(MessageDescriptor.Info("chat.whisper_sent", partner.Name, content)
            .WithDefaultText("<To {0}> {1}"));
        await messenger.SendChatMessageAsync(sender, GetText($"<To {partner.Name}> {rendered}"), WhisperColor, token).ConfigureAwait(false);
        return CommandExecutionResult.Success;
    }
}
