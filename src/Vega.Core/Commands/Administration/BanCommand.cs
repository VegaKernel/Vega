using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Net;
using Vega.Core.Bans;
using Vega.Contracts.Accounts;
using Vega.Contracts.Bans;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Core.Commands.Administration;

public sealed class BanCommand(
    IPlayerDirectory players,
    IPlayerOperations playerOperations,
    IBanService bans,
    TimeProvider? timeProvider = null,
    IPlayerAccountSessionService? accountSessions = null,
    IAccountService? accounts = null) : ICommandHandler
{
    private const string BanPermission = "vega.admin.ban";
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public CommandDescriptor Descriptor { get; } = new(
        "ban",
        [],
        [BanPermission],
        Syntax: "ban add <target> [reason] [duration] [-a] [-u] [-n] [-ip] [-e] | ban del <id> | ban list [page] | ban details <id> | ban help [topic]") { HelpText = "Manages player bans." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        string action = invocation.Arguments.FirstOrDefault()?.ToLowerInvariant() ?? "help";
        return action switch
        {
            "add" => await AddAsync(invocation, cancellationToken).ConfigureAwait(false),
            "list" => List(invocation),
            "details" => Show(invocation),
            "del" => await RevokeAsync(invocation with { Arguments = invocation.Arguments.Skip(1).ToArray() }, cancellationToken).ConfigureAwait(false),
            "help" => Help(invocation.Arguments.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "help"),
            _ => new(CommandExecutionStatus.InvalidUsage, "command.ban.usage")
        };
    }

    private CommandExecutionResult Help(string topic)
    {
        string text = topic switch
        {
            "identifiers" => GetText("Ban subject types: name, account, uuid, ip, cidr."),
            "examples" => "/ban add ExamplePlayer griefing 2h | /ban add name:ExamplePlayer griefing -e",
            "add" => "/ban add <target> [reason] [duration] [-a] [-u] [-n] [-ip] [-e]",
            "del" or "details" => "/ban " + topic + " <id>",
            "list" => "/ban list [page]",
            _ => Descriptor.Syntax
        };
        return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.ban.help", text).WithDefaultText("{0}"));
    }

    private async ValueTask<CommandExecutionResult> AddAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        if (args.Count < 2) return new(CommandExecutionStatus.InvalidUsage, "command.ban.usage");
        var options = args.Skip(2).ToArray();
        var values = options.Where(arg => arg is not ("-a" or "-u" or "-n" or "-ip" or "-e")).ToArray();
        var reason = values.FirstOrDefault() ?? "Banned.";
        if (values.Length > 2 || !TryParseDuration(values.ElementAtOrDefault(1) ?? "permanent", out var duration))
            return new(CommandExecutionStatus.InvalidUsage, "command.ban.usage");

        if (options.Contains("-e"))
        {
            int colon = args[1].IndexOf(':');
            if (colon <= 0) return new(CommandExecutionStatus.InvalidUsage, "command.ban.usage");
            GlobalBanSubjectKind? kind = args[1][..colon] switch
            {
                "acc" => GlobalBanSubjectKind.Account,
                "uuid" => GlobalBanSubjectKind.Uuid,
                "name" => GlobalBanSubjectKind.PlayerName,
                "ip" => GlobalBanSubjectKind.IpAddress,
                _ => null
            };
            if (kind is null) return new(CommandExecutionStatus.InvalidUsage, "command.ban.usage");
            return await AddTypedAsync(invocation.Principal, new(kind.Value, args[1][(colon + 1)..]), reason, duration, token).ConfigureAwait(false);
        }

        var matches = PlayerTargetLookup.FindByNameOrSlot(players, invocation.WorldId, args[1]);
        if (matches.Count == 0) return Failure("command.ban.player-not-found", "Player not found. Unable to ban the player.");
        if (matches.Count > 1) return Failure("command.ban.multiple-matches", "Multiple players matched: {0}.", string.Join(", ", matches.Select(p => p.Name)));
        var target = matches[0];
        if (invocation.ExpectedTargetSession is { } expected && target.SessionId != expected)
            return Failure("command.player.session_ended", "The selected player session ended.");

        bool defaults = options.Length == values.Length;
        var subjects = await ResolveBanToolSubjectsAsync(matches, args[1], "add", token).ConfigureAwait(false);
        var messages = new List<MessageDescriptor>();
        foreach (var subject in subjects)
        {
            bool selected = subject.Kind switch
            {
                GlobalBanSubjectKind.Account => defaults || options.Contains("-a"),
                GlobalBanSubjectKind.Uuid => defaults || options.Contains("-u"),
                GlobalBanSubjectKind.IpAddress => defaults || options.Contains("-ip"),
                GlobalBanSubjectKind.PlayerName => options.Contains("-n"),
                _ => false
            };
            if (!selected) continue;
            var result = await AddTypedAsync(invocation.Principal, subject, reason, duration, token).ConfigureAwait(false);
            if (result.Messages is { } written) messages.AddRange(written);
            if (result.Status != CommandExecutionStatus.Success) return result with { Messages = messages };
        }
        if (messages.Count == 0) return Failure("command.ban.persist-failed", "Unable to persist ban.");
        var kick = await playerOperations.KickAsync(target, GetText($"Banned: {reason}"), token).ConfigureAwait(false);
        if (!kick.IsSuccess) messages.Add(MessageDescriptor.Warning("command.ban.kick-failed", target.Name)
            .WithDefaultText("The ban was saved, but {0} could not be disconnected immediately."));
        return new(CommandExecutionStatus.Success, Messages: messages);
    }

    internal async ValueTask<CommandExecutionResult> ExecuteBanToolsAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        string action = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
        DateTimeOffset now = time.GetUtcNow();
        if (action == "help")
            return CommandExecutionResult.WithMessages(
                MessageDescriptor.Info("command.bt.help.add").WithDefaultText("/bt add <player> <reason> [time]"),
                MessageDescriptor.Info("command.bt.help.addip").WithDefaultText("/bt addip <IP> <reason> [time]"),
                MessageDescriptor.Info("command.bt.help.addrange").WithDefaultText("/bt addrange <range> [reason] [time]"),
                MessageDescriptor.Info("command.bt.help.delrange").WithDefaultText("/bt delrange <range>"),
                MessageDescriptor.Info("command.bt.help.listrange").WithDefaultText("/bt listrange [page]"),
                MessageDescriptor.Info("command.bt.help.info").WithDefaultText("/bt info <player or IP>"),
                MessageDescriptor.Info("command.bt.help.examples").WithDefaultText("Examples: /bt addrange 100.100.100.* spam 1h | /bt addrange 100.100.*.*"),
                MessageDescriptor.Info("command.bt.help.time").WithDefaultText("Use quotes for a multi-word reason. Omit the time or use 0 for a permanent ban."));
        if (action == "listrange") return ListRanges(invocation, now);
        if (action is "addrange" or "delrange") return await MutateRangeAsync(invocation, action, now, token).ConfigureAwait(false);
        if (action == "addip" && args.Count is 3 or 4)
        {
            if (!TryParseDuration(args.Count == 4 ? args[3] : "permanent", out var duration)) return InvalidDuration();
            return await AddTypedAsync(invocation.Principal, new(GlobalBanSubjectKind.IpAddress, args[1]), args[2], duration, token).ConfigureAwait(false);
        }
        if (action is "add" or "info" && args.Count >= 2)
            return await ExecutePlayerBanToolsAsync(invocation, action, now, token).ConfigureAwait(false);
        return BanToolsUsage();
    }

    private CommandExecutionResult ListRanges(CommandInvocation invocation, DateTimeOffset now)
    {
        var args = invocation.Arguments;
        const int size = 10;
        int page = 1;
        if (args.Count > 2 || args.Count == 2 && (!int.TryParse(args[1], out page) || page < 1))
            return InvalidUsage("command.bt.usage", "Usage: bt listrange [page number].");
        var ranges = bans.SnapshotActive(now).Where(b => b.Subject.Kind == GlobalBanSubjectKind.Network)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id.Value).ToArray();
        int pages = (ranges.Length - 1) / size + 1;
        if (page > pages)
            return new(CommandExecutionStatus.InvalidUsage, "command.bt.page",
                [MessageDescriptor.Error("command.bt.page", page, pages).WithDefaultText("Page {0} does not exist. There are {1} pages.")]);
        if (ranges.Length == 0)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.bt.empty").WithDefaultText("No banned IP ranges."));
        var messages = new List<MessageDescriptor>(size + 2)
        {
            MessageDescriptor.Info("command.bt.ranges", page, pages).WithDefaultText("Banned IP ranges ({0}/{1})")
        };
        foreach (var b in ranges.Skip((page - 1) * size).Take(size))
            messages.Add(MessageDescriptor.Info("command.bt.range", FormatSubject(b.Subject, invocation.Principal), b.Reason, FormatExpiry(b.ExpiresAt), b.CreatedBy)
                .WithDefaultText("{0} - Reason: {1}, Expiration: {2}, Banned by {3}"));
        if (page < pages)
            messages.Add(MessageDescriptor.Info("command.bt.next", page + 1).WithDefaultText("Next page: /bt listrange {0}"));
        return CommandExecutionResult.WithMessages(messages.ToArray());
    }

    private static bool CanManageRanges(ICommandPrincipal principal) =>
        principal.IsServer || principal.HasPermission("vega.admin.ban.iprange");

    // IPAddress.TryParse also accepts shortened, hexadecimal and octal IPv4 addresses.
    private static bool IsIpLiteral(string value) =>
        IPAddress.TryParse(value, out var address) && (value.Contains(':') || address.ToString() == value);

    private static CommandExecutionResult InvalidDuration() =>
        InvalidUsage("command.bt.duration", "Invalid duration. Use 30m, 2h, 7d or 0 for a permanent ban.");

    private async ValueTask<CommandExecutionResult> MutateRangeAsync(CommandInvocation invocation, string action, DateTimeOffset now, CancellationToken token)
    {
        var args = invocation.Arguments;
        if (!CanManageRanges(invocation.Principal))
            return new(CommandExecutionStatus.Forbidden, "command.bt.range.permission");
        bool adding = action == "addrange";
        if (adding && args.Count is < 2 or > 4)
            return InvalidUsage("command.bt.help.addrange", "/bt addrange <range> [reason] [time]");
        if (!adding && args.Count != 2)
            return InvalidUsage("command.bt.help.delrange", "/bt delrange <range>");

        string cidr = args[1];
        if (!cidr.Contains(':'))
        {
            if (cidr.EndsWith(".*.*", StringComparison.Ordinal)) cidr = cidr[..^4] + ".0.0/16";
            else if (cidr.EndsWith(".*", StringComparison.Ordinal)) cidr = cidr[..^2] + ".0/24";
        }
        int slash = cidr.IndexOf('/');
        if (slash < 1 || !IsIpLiteral(cidr[..slash]) ||
            !int.TryParse(cidr.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) ||
            !bans.TryNormalizeSubject(new(GlobalBanSubjectKind.Network, cidr), out var network, out _) || network is null)
            return InvalidUsage("command.bt.range.invalid", "Use a mask like 100.100.100.* or 100.100.*.*, or a network in CIDR notation.");

        if (adding)
        {
            // Check the canonical family as IPv4-mapped addresses also become IPv4 bans.
            if (!network.Value.Contains(':') && prefix < 16)
                return InvalidUsage("command.bt.range.prefix", "IPv4 range bans require a prefix from /16 to /32.");

            string reason = GetText("No reason supplied.");
            TimeSpan? duration = null;
            if (args.Count == 4)
            {
                if (!TryParseDuration(args[3], out duration)) return InvalidDuration();
                reason = args[2];
            }
            else if (args.Count == 3 && !TryParseDuration(args[2], out duration))
            {
                // A misspelled duration must never silently become the reason for a permanent ban.
                string value = args[2].Trim();
                if (value.Length == 0 || char.IsDigit(value[0]) || value[0] is '+' or '-' or '.') return InvalidDuration();
                reason = value;
            }
            return await AddTypedAsync(invocation.Principal, network, reason, duration, token).ConfigureAwait(false);
        }

        var matches = bans.SnapshotActive(now).Where(b => b.Subject == network).ToArray();
        if (matches.Length == 0) return Failure("command.ban.not-found", "Active ban not found.");
        foreach (var ban in matches)
            if (!await bans.RevokeAsync(new(ban.Id, invocation.Principal.Name, now, checked(ban.Revision + 1)), token).ConfigureAwait(false))
                return Failure("command.ban.persist-failed", "Unable to revoke range ban.");
        return CommandExecutionResult.WithMessages(MessageDescriptor.Success("command.bt.removed").WithDefaultText("IP range has been removed."));
    }

    private async ValueTask<CommandExecutionResult> ExecutePlayerBanToolsAsync(CommandInvocation invocation, string action, DateTimeOffset now, CancellationToken token)
    {
        var args = invocation.Arguments;
        if (action == "info" && args.Count == 2 && IsIpLiteral(args[1]))
            return DescribeBanToolSubjects([new(GlobalBanSubjectKind.IpAddress, args[1])], invocation, now);
        var targets = PlayerTargetLookup.FindByNameOrSlot(players, invocation.WorldId, args[1]);
        if (targets.Count > 1) return Failure("command.ban.multiple-matches", "Multiple players matched: {0}.", string.Join(", ", targets.Select(p => p.Name)));
        var subjects = await ResolveBanToolSubjectsAsync(targets, args[1], action, token).ConfigureAwait(false);
        if (subjects.Count == 0) return Failure("command.ban.player-not-found", "Invalid user.");
        if (action == "info" && args.Count == 2) return DescribeBanToolSubjects(subjects, invocation, now);
        if (action == "add" && args.Count is 3 or 4)
        {
            if (!TryParseDuration(args.Count == 4 ? args[3] : "permanent", out var duration)) return InvalidDuration();
            var createdIds = new HashSet<GlobalBanId>();
            foreach (var subject in subjects)
            {
                if (!bans.TryNormalizeSubject(subject, out var normalized, out _) || normalized is null) continue;
                var id = GlobalBanId.New();
                if (await bans.CreateAsync(new(id, normalized, args[2], invocation.Principal.Name, now, duration is { } d ? now.Add(d) : null, 1), token).ConfigureAwait(false)) createdIds.Add(id);
            }
            if (createdIds.Count == 0) return Failure("command.ban.persist-failed", "Unable to persist ban.");
            if (targets.Count == 1) await playerOperations.KickAsync(targets[0], GetText($"Banned: {args[2]}"), token).ConfigureAwait(false);
            var tickets = bans.SnapshotActive(now).Where(ban => createdIds.Contains(ban.Id)).Select(ban => $"{ban.Subject.Kind}: {Ticket(ban)}");
            return CommandExecutionResult.WithMessages(MessageDescriptor.Success("command.bt.add", args[1], string.Join(", ", tickets)).WithDefaultText("Player {0} is banned by ticket's: {1}"));
        }
        return BanToolsUsage();
    }

    private async ValueTask<List<GlobalBanSubject>> ResolveBanToolSubjectsAsync(IReadOnlyList<PlayerSnapshot> targets, string input, string action, CancellationToken token)
    {
        var subjects = new List<GlobalBanSubject>();
        if (targets.Count == 1)
        {
            var player = targets[0];
            subjects.Add(new(GlobalBanSubjectKind.PlayerName, player.Name));
            if (TryGetIpAddress(player.Connection?.EffectiveEndpoint ?? player.RemoteEndpoint, out var ip) && ip is not null) subjects.Add(new(GlobalBanSubjectKind.IpAddress, ip));
            if (!string.IsNullOrWhiteSpace(player.Connection?.ClientUuid)) subjects.Add(new(GlobalBanSubjectKind.Uuid, player.Connection.ClientUuid));
            if (accountSessions?.TryGetAccount(player.Id, out var account) == true && account is not null &&
                players.TryGet(player.Id, out var current) && current?.SessionId == player.SessionId && current?.WorldId == player.WorldId)
                subjects.Add(new(GlobalBanSubjectKind.Account, account.Name));
        }
        else if (accounts is not null && await accounts.FindByNameAsync(input, token).ConfigureAwait(false) is { } account)
        {
            subjects.Add(new(GlobalBanSubjectKind.Account, account.Name));
            if (account.LastKnownIp is { } lastIp) subjects.Add(new(GlobalBanSubjectKind.IpAddress, lastIp));
            if (account.LastKnownUuid is { } lastUuid) subjects.Add(new(GlobalBanSubjectKind.Uuid, lastUuid));
        }
        else if (action == "info") subjects.Add(new(GlobalBanSubjectKind.PlayerName, input));
        return subjects;
    }

    private CommandExecutionResult DescribeBanToolSubjects(List<GlobalBanSubject> subjects, CommandInvocation invocation, DateTimeOffset now)
    {
        string? Value(GlobalBanSubjectKind kind) => subjects.Find(subject => subject.Kind == kind)?.Value;
        IPAddress.TryParse(Value(GlobalBanSubjectKind.IpAddress), out var address);
        var identity = new BanIdentity(Value(GlobalBanSubjectKind.PlayerName), Value(GlobalBanSubjectKind.Account),
            Value(GlobalBanSubjectKind.Uuid), address);
        var matches = bans.SnapshotActive(now).Where(b => GlobalBanService.Matches(b.Subject, identity))
            .Select(b => MessageDescriptor.Info("command.bt.ticket", Ticket(b), FormatSubject(b.Subject, invocation.Principal), b.Reason)
                .WithDefaultText("Ban ticket: {0} | {1} | {2}")).ToArray();
        return matches.Length == 0 ? Failure("command.ban.not-found", "No active bans match this player or IP.")
            : CommandExecutionResult.WithMessages(matches);
    }

    private static CommandExecutionResult BanToolsUsage() => InvalidUsage("command.bt.usage", "Invalid syntax. Use /bt help.");

    private async ValueTask<CommandExecutionResult> AddTypedAsync(
        ICommandPrincipal principal,
        GlobalBanSubject subject,
        string reason,
        TimeSpan? duration,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        var created = new GlobalBanCreated(
            GlobalBanId.New(),
            subject,
            reason,
            principal.Name,
            now,
            duration is TimeSpan finite ? now.Add(finite) : null,
            1);

        try
        {
            if (!await bans.CreateAsync(created, cancellationToken).ConfigureAwait(false))
            {
                return Failure("command.ban.persist-failed", "Unable to persist the ban.");
            }
        }
        catch (ArgumentException ex)
        {
            return Failure("command.ban.invalid-subject", ex.Message);
        }

        var saved = bans.SnapshotActive(now).FirstOrDefault(candidate => candidate.Id == created.BanId);
        if (saved is null) return Failure("command.ban.not-found", "Active ban not found.");
        return CommandExecutionResult.WithMessages(
            MessageDescriptor.Success(
                    "command.ban.typed-applied",
                    Ticket(saved),
                    FormatSubject(saved.Subject, principal),
                    FormatExpiry(saved.ExpiresAt))
                .WithDefaultText("Ban {0} created for {1}; expires {2}."));
    }

    private CommandExecutionResult List(CommandInvocation invocation)
    {
        static CommandExecutionResult PageUsage() => new(CommandExecutionStatus.InvalidUsage, "command.ban.usage",
            [MessageDescriptor.Error("command.syntax", "ban list [page]").WithDefaultText("Usage: {0}.")]);
        const int size = 8;
        int page = 1;
        if (invocation.Arguments.Count > 2 || invocation.Arguments.Count == 2 && (!int.TryParse(invocation.Arguments[1], out page) || page < 1))
            return PageUsage();
        var all = bans.SnapshotActive(time.GetUtcNow());
        int pages = Math.Max(1, (all.Count - 1) / size + 1);
        if (page > pages) return PageUsage();
        BanSnapshot[] active = all
            .OrderBy(static ban => ban.ExpiresAt ?? DateTimeOffset.MaxValue)
            .ThenBy(static ban => ban.CreatedAt)
            .ThenBy(static ban => ban.Id.Value)
            .Skip((page - 1) * size).Take(size)
            .ToArray();
        if (active.Length == 0)
        {
            return CommandExecutionResult.WithMessages(
                MessageDescriptor.Info("command.ban.list-empty")
                    .WithDefaultText("There are no active bans."));
        }

        var messages = active.Select(ban =>
            MessageDescriptor.Info(
                    "command.ban.list-entry",
                    Ticket(ban),
                    FormatSubject(ban.Subject, invocation.Principal),
                    FormatExpiry(ban.ExpiresAt),
                    ban.Reason)
                .WithDefaultText("{0} | {1} | expires {2} | {3}")).ToList();
        if (page < pages) messages.Add(MessageDescriptor.Info("command.help.line", $"/ban list {page + 1}").WithDefaultText("{0}"));
        return CommandExecutionResult.WithMessages(messages.ToArray());
    }

    private CommandExecutionResult Show(CommandInvocation invocation)
    {
        if (invocation.Arguments.Count != 2 || !long.TryParse(invocation.Arguments[1], out long ticket) || ticket <= 0)
        {
            return InvalidUsage("command.ban.show-usage", "Usage: ban details <id>.");
        }

        BanSnapshot? ban = bans.FindTicket(ticket);
        return ban is null
            ? Failure("command.ban.not-found", "Active ban not found.")
            : CommandExecutionResult.WithMessages(
                MessageDescriptor.Info(
                        "command.ban.details",
                        Ticket(ban),
                        FormatSubject(ban.Subject, invocation.Principal),
                        ban.CreatedBy,
                        ban.CreatedAt,
                        FormatExpiry(ban.ExpiresAt),
                        ban.Reason,
                        ban.Revision)
                    .WithDefaultText("{0} | {1} | by {2} at {3:u} | expires {4} | reason: {5} | revision {6}"));
    }

    private async ValueTask<CommandExecutionResult> RevokeAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Arguments.Count != 1 || !long.TryParse(invocation.Arguments[0], out long ticket) || ticket <= 0)
        {
            return InvalidUsage("command.unban.usage", "Usage: ban del <id>.");
        }

        DateTimeOffset now = time.GetUtcNow();
        BanSnapshot? active = bans.FindTicket(ticket);
        if (active is null || active.ExpiresAt <= now)
        {
            return Failure("command.ban.not-found", "Active ban not found.");
        }
        if (active.Subject.Kind == GlobalBanSubjectKind.Network && !CanManageRanges(invocation.Principal))
            return new(CommandExecutionStatus.Forbidden, "command.bt.range.permission");

        bool revoked = await bans.RevokeAsync(
            new GlobalBanRevoked(
                active.Id,
                invocation.Principal.Name,
                time.GetUtcNow(),
                checked(active.Revision + 1)),
            cancellationToken).ConfigureAwait(false);
        return revoked
            ? CommandExecutionResult.WithMessages(
                MessageDescriptor.Success("command.unban.applied", ticket)
                    .WithDefaultText("Ban {0} was revoked."))
            : Failure("command.unban.persist-failed", "Unable to revoke ban {0}.", ticket);
    }

    private static bool TryParseDuration(string value, out TimeSpan? duration)
    {
        duration = null;
        string normalized = value.Trim().ToLowerInvariant();
        if (normalized is "permanent" or "perm" or "never" or "0")
        {
            return true;
        }

        if (!CommandDuration.TryParse(normalized, TimeSpan.FromDays(36500), out var finite)) return false;
        duration = finite;
        return true;
    }

    private static string Ticket(BanSnapshot ban) => ban.TicketNumber?.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
        ?? ban.Id.Value.ToString("D");

    private static string FormatSubject(GlobalBanSubject subject, ICommandPrincipal principal)
    {
        if (subject.AdditionalIp is { } ip && principal.HasPermission("vega.moderation.sensitive"))
            return $"{subject.Kind}:{subject.Value} | IP:{ip}";
        bool sensitive = subject.Kind is GlobalBanSubjectKind.Uuid or
            GlobalBanSubjectKind.IpAddress or GlobalBanSubjectKind.Network;
        return sensitive && !principal.HasPermission("vega.moderation.sensitive")
            ? $"{subject.Kind}:<redacted>"
            : $"{subject.Kind}:{subject.Value}";
    }

    private static string FormatExpiry(DateTimeOffset? expiresAt) =>
        expiresAt?.ToString("u", global::System.Globalization.CultureInfo.InvariantCulture) ?? GetText("never");

    internal static bool TryGetIpAddress(string? remoteEndpoint, out string? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            return false;
        }

        if (IPAddress.TryParse(remoteEndpoint, out IPAddress? direct))
        {
            address = direct.ToString();
            return true;
        }

        if (IPEndPoint.TryParse(remoteEndpoint, out IPEndPoint? endpoint))
        {
            address = endpoint.Address.ToString();
            return true;
        }

        return false;
    }

    private static CommandExecutionResult InvalidUsage(string errorCode, string defaultText) =>
        new(
            CommandExecutionStatus.InvalidUsage,
            errorCode,
            [MessageDescriptor.Error(errorCode).WithDefaultText(defaultText)]);

    private static CommandExecutionResult Failure(
        string errorCode,
        string defaultText,
        params object?[] arguments) =>
        CommandExecutionResult.Failed(
            errorCode,
            MessageDescriptor.Error(errorCode, arguments).WithDefaultText(defaultText));
}

public sealed class BanToolsCommand(BanCommand bans) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("bantools", ["bantool", "bt"], bans.Descriptor.Permissions,
        Syntax: "bantools help|add|addip|addrange|delrange|listrange|info");

    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token) =>
        bans.ExecuteBanToolsAsync(invocation, token);
}
