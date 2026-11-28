using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Vega.Contracts.Messaging;
using Vega.Contracts.Moderation;

namespace Vega.Core.Messaging;

public sealed class MuteChatModerationRule(
    IPlayerAccountSessionService accounts,
    IMuteService mutes,
    TimeProvider? timeProvider = null) : IChatModerationRule
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public ChatModerationDecision Evaluate(ChatMessageContext context, string content)
    {
        accounts.TryGetAccount(context.Sender.Id, out AccountSnapshot? account);
        string? endpoint = context.Sender.Connection?.EffectiveEndpoint ?? context.Sender.RemoteEndpoint;
        string? ip = System.Net.IPAddress.TryParse(endpoint, out var address) ? address.ToString() :
            endpoint is not null && System.Net.IPEndPoint.TryParse(endpoint, out var parsed) ? parsed.Address.ToString() : null;
        MuteSnapshot? mute = mutes.FindActive(
            context.Sender.Name,
            account?.Name,
            ip,
            context.Sender.Connection?.ClientUuid,
            time.GetUtcNow());
        return mute is null
            ? ChatModerationDecision.Allow
            : ChatModerationDecision.Reject(
                GetText($"You are muted until {mute.ExpiresAt:u}. Reason: {mute.Reason}"));
    }
}
