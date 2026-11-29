namespace Vega.Persistence.Sqlite;

/// <summary>An offline account import row. The password hash is never included in a generated ToString.</summary>
public sealed class LegacyAccountImport(int id, string name, string group, string passwordHash, DateTimeOffset? lastSeen)
{
    public int Id { get; } = id;
    public string Name { get; } = name;
    public string Group { get; } = group;
    public string PasswordHash { get; } = passwordHash;
    public DateTimeOffset? LastSeen { get; } = lastSeen;
    public DateTimeOffset? RegisteredUtc { get; init; }
    public string DisplayName { get; init; } = name;
    public string[] KnownIps { get; init; } = [];
    public string? LastKnownIp { get; init; }
    public string? LastKnownUuid { get; init; }
}
