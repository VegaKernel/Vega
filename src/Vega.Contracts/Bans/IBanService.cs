using System.Net;
using Vega.Contracts.Cluster.Events;

namespace Vega.Contracts.Bans;

public interface IBanService
{
    bool TryNormalizeSubject(
        GlobalBanSubject subject,
        out GlobalBanSubject? normalized,
        out string? error);

    ValueTask<bool> CreateAsync(
        GlobalBanCreated created,
        CancellationToken cancellationToken = default);

    ValueTask<bool> RevokeAsync(
        GlobalBanRevoked revoked,
        CancellationToken cancellationToken = default);

    ValueTask<BanSnapshot?> FindActiveBanAsync(
        BanIdentity identity,
        CancellationToken cancellationToken = default);

    /// <summary>Looks up a local administrative ticket, including expired or revoked bans.</summary>
    BanSnapshot? FindTicket(long number);

    IReadOnlyList<BanSnapshot> SnapshotActive(DateTimeOffset now);

    ValueTask<IReadOnlyList<BanSnapshot>> SnapshotActiveAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(SnapshotActive(now));
    }
}

public sealed record BanIdentity(
    string? PlayerName,
    string? AccountName,
    string? Uuid,
    IPAddress? IpAddress);
