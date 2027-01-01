using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Vega.Contracts.Bans;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Networking;

namespace Vega.Core.Bans;

public sealed class GlobalBanService(
    IGlobalBanReplica replica,
    TimeProvider? timeProvider = null) : IBanService
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    public event Action? ChangeCommitted;
    internal event Action? RefreshRequested;
    private readonly Lock readGate = new();
    private ActiveRead? reading;
    private long change;
    internal long Change => Volatile.Read(ref change);
    public void RequestRefresh()
    {
        Interlocked.Increment(ref change);
        Notify(RefreshRequested);
    }

    private static void Notify(Action? listeners)
    {
        if (listeners is null) return;
        foreach (var listener in Delegate.EnumerateInvocationList(listeners))
            try { listener(); } catch (Exception) { System.Diagnostics.Trace.TraceWarning("Ban change observer failed."); }
    }

    private bool Publish(bool changed)
    {
        if (changed)
        {
            RequestRefresh();
            Notify(ChangeCommitted);
        }
        return changed;
    }

    public bool TryNormalizeSubject(
        GlobalBanSubject subject,
        out GlobalBanSubject? normalized,
        out string? error) => TryNormalizeSubjectCore(subject, out normalized, out error);

    private static bool TryNormalizeSubjectCore(
        GlobalBanSubject subject,
        out GlobalBanSubject? normalized,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(subject);
        normalized = null;
        error = null;
        string value = subject.Value.Trim();
        if (value.Length == 0)
        {
            error = GetText("The ban subject is empty.");
            return false;
        }

        if (subject.AdditionalIp is { } additional)
        {
            if (subject.Kind != GlobalBanSubjectKind.PlayerName || !IPAddress.TryParse(additional, out var address))
            {
                error = GetText("The IP ban subject is not a valid IPv4 or IPv6 address.");
                return false;
            }
            subject = subject with { AdditionalIp = NormalizeAddress(address).ToString() };
        }

        switch (subject.Kind)
        {
            case GlobalBanSubjectKind.PlayerName:
            case GlobalBanSubjectKind.Account:
                normalized = subject with { Value = value };
                return true;
            case GlobalBanSubjectKind.Uuid:
                if (!TryNormalizeUuid(subject.Value, out string? uuid))
                {
                    error = GetText("The UUID ban subject must be a non-empty Terraria client token of at most 128 characters.");
                    return false;
                }

                normalized = subject with { Value = uuid! };
                return true;
            case GlobalBanSubjectKind.IpAddress:
                if (!IPAddress.TryParse(value, out IPAddress? address))
                {
                    error = GetText("The IP ban subject is not a valid IPv4 or IPv6 address.");
                    return false;
                }

                normalized = subject with { Value = NormalizeAddress(address).ToString() };
                return true;
            case GlobalBanSubjectKind.Network:
                if (!TryParseNetwork(value, out IPAddress? network, out int prefixLength))
                {
                    error = GetText("The network ban subject is not valid CIDR notation.");
                    return false;
                }

                normalized = subject with { Value = $"{network}/{prefixLength}" };
                return true;
            default:
                error = GetText($"Unsupported ban subject kind '{subject.Kind}'.");
                return false;
        }
    }

    public async ValueTask<bool> CreateAsync(
        GlobalBanCreated created,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeSubject(created.Subject, out GlobalBanSubject? subject, out string? error))
        {
            throw new ArgumentException(error, nameof(created));
        }

        return Publish(await replica.ApplyCreatedAsync(
            created with { Subject = subject! },
            cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<bool> RevokeAsync(
        GlobalBanRevoked revoked,
        CancellationToken cancellationToken = default) =>
        Publish(await replica.ApplyRevokedAsync(revoked, cancellationToken).ConfigureAwait(false));

    public async ValueTask<BanSnapshot?> FindActiveBanAsync(
        BanIdentity identity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var active = await SnapshotActiveAsync(time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return MatchActive(active, identity, time.GetUtcNow());
    }

    public BanSnapshot? FindTicket(long number) => replica.FindTicket(number) is { } entry ? ToSnapshot(entry) : null;

    public IReadOnlyList<BanSnapshot> SnapshotActive(DateTimeOffset now) =>
        Array.AsReadOnly(replica.SnapshotActive(now).Select(ToSnapshot).ToArray());

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly Meter Meter = new("Vega.Bans");
    private static readonly Histogram<double> WaitDuration = Meter.CreateHistogram<double>("vega.bans.wait.duration", "ms");
    private static readonly Histogram<double> ReadDuration = Meter.CreateHistogram<double>("vega.bans.read.duration", "ms");

    // Share outstanding work only. Independent worlds can write the database without notifying this process.
    private sealed class ActiveRead(long change)
    {
        internal readonly long Change = change;
        internal readonly CancellationTokenSource Deadline = new(ReadTimeout);
        internal readonly TaskCompletionSource<IReadOnlyList<BanSnapshot>> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
    }

    public async ValueTask<IReadOnlyList<BanSnapshot>> SnapshotActiveAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = ReadTimeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                ActiveRead current;
                lock (readGate)
                {
                    if (reading is null)
                    {
                        current = reading = new(Change);
                        // SQLite can block even in its async methods. Never block a caller or hold the gate over I/O.
                        _ = Task.Run(() => ReadAsync(current, now));
                    }
                    else current = reading;
                    current.Waiters++;
                }
                try
                {
                    var active = await current.Result.Task.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
                    if (current.Change == Change) return active;
                }
                finally
                {
                    lock (readGate)
                        if (--current.Waiters == 0 && current == reading) _ = current.Deadline.CancelAsync();
                }
            }
        }
        finally { WaitDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    private async Task ReadAsync(ActiveRead current, DateTimeOffset now)
    {
        long started = Stopwatch.GetTimestamp();
        using var deadline = current.Deadline;
        var token = deadline.Token;
        // Fail closed at the deadline even if the driver ignores cancellation. Keep this one
        // read registered until it exits, so repeated joins cannot build up stuck SQL calls.
        using var registration = token.Register(() => current.Result.TrySetCanceled(token));
        try
        {
            token.ThrowIfCancellationRequested();
            var rows = await replica.SnapshotActiveAsync(now, token).ConfigureAwait(false);
            var active = Array.AsReadOnly(rows.Select(ToSnapshot).ToArray());
            token.ThrowIfCancellationRequested();
            lock (readGate) reading = null;
            current.Result.TrySetResult(active);
        }
        catch (Exception ex)
        {
            lock (readGate) reading = null;
            if (token.IsCancellationRequested) current.Result.TrySetCanceled(token);
            else current.Result.TrySetException(ex);
        }
        finally { ReadDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    /// <summary>Match an already-read active-ban snapshot without accessing persistence.</summary>
    internal static BanSnapshot? MatchActive(IEnumerable<BanSnapshot> active, BanIdentity identity, DateTimeOffset now)
    {
        BanSnapshot? best = null;
        int bestSpecificity = -1;
        foreach (BanSnapshot candidate in active)
        {
            if (candidate.ExpiresAt is { } expires && expires <= now) continue;
            int specificity = MatchSpecificity(candidate.Subject, identity);
            if (specificity < 0) continue;
            if (best is null || specificity > bestSpecificity || specificity == bestSpecificity &&
                (candidate.Revision > best.Revision || candidate.Revision == best.Revision && candidate.CreatedAt > best.CreatedAt))
            {
                best = candidate;
                bestSpecificity = specificity;
            }
        }
        return best;
    }

    internal static bool Matches(GlobalBanSubject subject, BanIdentity identity) =>
        MatchSpecificity(subject, identity) >= 0;

    private static int MatchSpecificity(GlobalBanSubject rawSubject, BanIdentity identity)
    {
        if (!TryNormalizeSubjectCore(rawSubject, out GlobalBanSubject? subject, out _))
        {
            return -1;
        }

        return subject!.Kind switch
        {
            GlobalBanSubjectKind.Account when EqualsIgnoreCase(subject.Value, identity.AccountName) => 700,
            GlobalBanSubjectKind.Uuid when TryNormalizeUuid(identity.Uuid, out string? uuid) &&
                string.Equals(subject.Value, uuid, StringComparison.Ordinal) => 600,
            GlobalBanSubjectKind.PlayerName when EqualsIgnoreCase(subject.Value, identity.PlayerName) => 500,
            GlobalBanSubjectKind.PlayerName when subject.AdditionalIp is { } additional && identity.IpAddress is { } ip &&
                IPAddress.Parse(additional).Equals(NormalizeAddress(ip)) => 400,
            GlobalBanSubjectKind.IpAddress when identity.IpAddress is not null &&
                IPAddress.Parse(subject.Value).Equals(NormalizeAddress(identity.IpAddress)) => 400,
            GlobalBanSubjectKind.Network when identity.IpAddress is not null &&
                TryParseNetwork(subject.Value, out IPAddress? network, out int prefixLength) &&
                Contains(network!, prefixLength, NormalizeAddress(identity.IpAddress)) => 100 + prefixLength,
            _ => -1
        };
    }

    private static BanSnapshot ToSnapshot(GlobalBanCreated created) =>
        new(
            created.BanId,
            created.Subject,
            created.Reason,
            created.CreatedBy,
            created.CreatedAt,
            created.ExpiresAt,
            created.Revision) { TicketNumber = created.LocalTicketNumber };

    private static bool EqualsIgnoreCase(string left, string? right) =>
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left, right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool TryNormalizeUuid(string? value, out string? normalized)
    {
        if (!ClientUuidToken.IsValid(value)) { normalized = null; return false; }
        // Preserve compatibility with existing GUID bans, but keep opaque client tokens exact.
        normalized = value!.Length == 36 && Guid.TryParseExact(value, "D", out Guid uuid) ? uuid.ToString("D") : value;
        return normalized is not null;
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool TryParseNetwork(
        string value,
        out IPAddress? network,
        out int prefixLength)
    {
        network = null;
        prefixLength = 0;
        string[] parts = value.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !IPAddress.TryParse(parts[0], out IPAddress? parsed) ||
            !int.TryParse(parts[1], out prefixLength))
        {
            return false;
        }

        parsed = NormalizeAddress(parsed);
        int bitCount = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > bitCount)
        {
            return false;
        }

        byte[] bytes = parsed.GetAddressBytes();
        ApplyMask(bytes, prefixLength);
        network = new IPAddress(bytes);
        return true;
    }

    private static bool Contains(IPAddress network, int prefixLength, IPAddress address)
    {
        if (network.AddressFamily != address.AddressFamily)
        {
            return false;
        }

        byte[] candidate = address.GetAddressBytes();
        ApplyMask(candidate, prefixLength);
        return candidate.AsSpan().SequenceEqual(network.GetAddressBytes());
    }

    private static void ApplyMask(byte[] bytes, int prefixLength)
    {
        int completeBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;
        if (remainingBits > 0)
        {
            bytes[completeBytes] &= (byte)(0xff << (8 - remainingBits));
            completeBytes++;
        }

        Array.Clear(bytes, completeBytes, bytes.Length - completeBytes);
    }
}
