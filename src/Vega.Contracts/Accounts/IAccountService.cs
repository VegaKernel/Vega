namespace Vega.Contracts.Accounts;

public interface IAccountService
{
    IReadOnlyList<AccountSnapshot> SnapshotAccounts();

    /// <summary>One-based page of permanent group members, including offline accounts. Only names are returned.</summary>
    ValueTask<(IReadOnlyList<string> Names, int Total)> ReadGroupMembersAsync(
        string groupName, int page, int size, CancellationToken token = default);

    /// <summary>Returns account names matching either a known IP or the current client token.
    /// For moderation only. A match does not establish identity or authorize login.</summary>
    ValueTask<(IReadOnlyList<string> Names, int Total)> FindRelatedAccountsAsync(
        System.Net.IPAddress? address, string? uuid, int page, int size, CancellationToken token = default);

    ValueTask<(IReadOnlyList<AccountSnapshot> Accounts, int Total)> ReadPageAsync(int page, int size, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        token.ThrowIfCancellationRequested();
        var all = SnapshotAccounts();
        long offset = (long)(page - 1) * size;
        IReadOnlyList<AccountSnapshot> entries = offset >= all.Count ? [] : all.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Skip((int)offset).Take(size).ToArray();
        return ValueTask.FromResult((entries, all.Count));
    }

    ValueTask<AccountSnapshot?> FindByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    ValueTask<AccountSnapshot?> FindByIdAsync(AccountId id, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SnapshotAccounts().FirstOrDefault(account => account.Id == id));

    ValueTask<AccountMutationResult> CreateAsync(
        string name,
        string password,
        string groupName,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<AccountMutationResult> DeleteAsync(
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null);

    ValueTask<AccountMutationResult> SetGroupAsync(
        string name,
        string groupName,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null);

    ValueTask<AccountMutationResult> SetCultureAsync(
        string name,
        string? culture,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<AccountMutationResult> ChangePasswordAsync(
        string name,
        string password,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null);

    ValueTask<AccountMutationResult> RecordLoginAsync(
        string name,
        DateTimeOffset seenAt,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default);

    ValueTask<AccountMutationResult> RecordLoginWithConnectionAsync(string name, DateTimeOffset seenAt,
        long expectedRevision, string actor, string? ip, string? uuid, CancellationToken cancellationToken = default) =>
        RecordLoginAsync(name, seenAt, expectedRevision, actor, cancellationToken);

    ValueTask<bool> IsKnownConnectionAsync(AccountSnapshot account, string ip, string uuid,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(false);

    /// <summary>Check the UUID and IPv4 /16 against the same account revision for a second-factor policy.</summary>
    ValueTask<bool> IsKnownIpv4NetworkAsync(AccountSnapshot account, string ip, string uuid,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(false);

    ValueTask<bool> VerifyPasswordAsync(
        string name,
        string password,
        CancellationToken cancellationToken = default);
}

/// <summary>Bind a delegated write to the checked account and temporary assignment, including an observed absence.</summary>
public readonly record struct AccountGroupCheck(AccountId AccountId, DateTimeOffset ObservedAt, Guid? LeaseId, long? LeaseRevision);

public sealed record AccountMutationResult(
    bool Succeeded,
    string Code,
    AccountSnapshot? Before = null,
    AccountSnapshot? After = null);

/// <summary>Committed account mutations; observers must not wait for queued work or reenter the writer.</summary>
public interface IAccountChangeSource
{
    event Action<AccountChange>? AccountChanged;
}

public sealed record AccountChange(string Operation, string Actor, AccountSnapshot? Before, AccountSnapshot? After);

/// <summary>Supplies only authenticated, online accounts to a shared database's background refresh.</summary>
public interface IOnlineAccountRefreshSource
{
    event Func<IReadOnlyList<AccountSnapshot>>? OnlineAccountsRequested;
}
