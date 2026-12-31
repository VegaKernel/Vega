using System.Globalization;
using Vega.Contracts.Bans;
using Vega.Contracts.Players;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Core.Bans;

internal static class BanNotice
{
    internal static string Ticket(BanSnapshot ban) =>
        ban.TicketNumber?.ToString(CultureInfo.InvariantCulture) ?? ban.Id.Value.ToString("D");

    internal static string Deadline(DateTimeOffset expires) =>
        expires.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    // Never include the matched IP, UUID, login or moderator in a client disconnect.
    internal static string ForClient(BanSnapshot ban, DateTimeOffset now, PlayerId? recipient = null)
    {
        var ticket = Ticket(ban);
        if (ban.ExpiresAt is not { } expires)
            return recipient is { } player
                ? ForPlayer(player, $"Permanent ban #{ticket}. Reason: {ban.Reason}")
                : GetText($"Permanent ban #{ticket}. Reason: {ban.Reason}");

        var until = Deadline(expires);
        var remaining = TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling((expires - now).TotalSeconds)))
            .ToString("c", CultureInfo.InvariantCulture);
        return recipient is { } id
            ? ForPlayer(id, $"Ban #{ticket} until {until} ({remaining} remaining). Reason: {ban.Reason}")
            : GetText($"Ban #{ticket} until {until} ({remaining} remaining). Reason: {ban.Reason}");
    }
}
