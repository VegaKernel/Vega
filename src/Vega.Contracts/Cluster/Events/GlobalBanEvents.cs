namespace Vega.Contracts.Cluster.Events;

public readonly record struct GlobalBanId(Guid Value)
{
    public static GlobalBanId New() => new(Guid.NewGuid());
}

public enum GlobalBanSubjectKind
{
    PlayerName,
    Account,
    Uuid,
    IpAddress,
    Network
}

public sealed record GlobalBanSubject(GlobalBanSubjectKind Kind, string Value)
{
    public string? AdditionalIp { get; init; }
}

public sealed record GlobalBanCreated(
    GlobalBanId BanId,
    GlobalBanSubject Subject,
    string Reason,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    long Revision) : IClusterEvent
{
    /// <summary>Administrative ticket in the receiving database. Cluster messages identify the ban by BanId.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long? LocalTicketNumber { get; init; }

    public string Schema => "vega.cluster.global-ban.created";

    public int SchemaVersion => 1;
}

public sealed record GlobalBanRevoked(
    GlobalBanId BanId,
    string RevokedBy,
    DateTimeOffset RevokedAt,
    long Revision) : IClusterEvent
{
    public string Schema => "vega.cluster.global-ban.revoked";

    public int SchemaVersion => 1;
}

public interface IGlobalBanReplica
{
    ValueTask<bool> ApplyCreatedAsync(GlobalBanCreated created, CancellationToken cancellationToken = default);

    ValueTask<bool> ApplyRevokedAsync(GlobalBanRevoked revoked, CancellationToken cancellationToken = default);

    GlobalBanCreated? FindTicket(long number);

    IReadOnlyList<GlobalBanCreated> SnapshotActive(DateTimeOffset now);

    ValueTask<IReadOnlyList<GlobalBanCreated>> SnapshotActiveAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(SnapshotActive(now));
    }
}
