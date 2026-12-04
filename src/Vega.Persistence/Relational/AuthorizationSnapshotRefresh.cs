using static Vega.Contracts.Localization.VegaText;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Data.Sqlite;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;

namespace Vega.Persistence.Relational;

/// <summary>Publishes one database transaction to every permission check in this world.</summary>
internal sealed class AuthorizationSnapshotRefresh : IDisposable
{
    internal sealed class Snapshot(RelationalGroupService.GroupIndex rules, Dictionary<AccountId, string> membership,
        Dictionary<AccountId, RoleLeaseSnapshot> leases, long observed) : IPlayerPermissionSnapshot
    {
        internal static readonly Snapshot Empty = new(new([], 0), [], [], -1);
        public bool Available => observed >= 0;
        internal IReadOnlyList<GroupSnapshot> Groups => rules.List;
        internal bool IsFresh => observed >= 0 && Environment.TickCount64 - observed < 1000;

        public string? ResolveGroup(AccountId? account, string sessionGroup, bool includeLeases, DateTimeOffset now)
        {
            if (observed < 0) return null;
            if (account is not { } id) return sessionGroup;
            if (!membership.TryGetValue(id, out var storedGroup)) return null;
            return includeLeases && leases.TryGetValue(id, out var lease) && lease.IsActive(now) ? lease.GroupName : storedGroup;
        }

        public bool TryFindLease(AccountId account, DateTimeOffset now, out RoleLeaseSnapshot? lease)
        {
            lease = null;
            if (observed < 0) return false;
            if (leases.TryGetValue(account, out var candidate) && candidate.IsActive(now)) lease = candidate;
            return true;
        }

        public bool HasPermission(string groupName, string permission) => rules.HasPermission(groupName, permission);

        public bool TryGetGroup(string groupName, out GroupSnapshot? group) => rules.TryGetGroup(groupName, out group);
    }

    private readonly IVegaDatabase database;
    private readonly Func<DbConnection> open;
    private readonly RelationalAccountService accounts;
    private readonly object sync = new();
    private readonly object publication = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private long invalidationGeneration;
    // Bridge the short interval between a committed login and publication of its online session.
    private readonly Dictionary<AccountId, long> recentLogins = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Meter meter = new("Vega.Authorization");
    private readonly Counter<long> failures;
    private readonly Task worker;
    private long lastObservation = -1;
    private Snapshot current = Snapshot.Empty;

    internal Snapshot Current
    {
        get
        {
            var view = Volatile.Read(ref current);
            return view.IsFresh ? view : Snapshot.Empty;
        }
    }

    public AuthorizationSnapshotRefresh(IVegaDatabase database, Func<DbConnection> open)
    {
        this.database = database;
        this.open = open;
        accounts = (RelationalAccountService)database.Accounts;
        var groups = (RelationalGroupService)database.Authorization;
        var leases = (RelationalRoleLeaseService)database.RoleLeases;
        failures = meter.CreateCounter<long>("vega.authorization.refresh.failures");
        meter.CreateObservableGauge("vega.authorization.snapshot.age", () =>
        {
            long at = Volatile.Read(ref lastObservation);
            return at < 0 ? double.NaN : (Environment.TickCount64 - at) / 1000d;
        }, "s");
        var previous = Volatile.Read(ref groups.Refresh);
        if (previous?.stopping.IsCancellationRequested == false ||
            Interlocked.CompareExchange(ref groups.Refresh, this, previous) != previous)
        {
            meter.Dispose();
            stopping.Dispose();
            throw new InvalidOperationException("Authorization refresh already started.");
        }
        accounts.Refresh = leases.Refresh = this;
        if (database.IsReady) Reload();
        worker = Task.Run(RunAsync);
    }

    internal static void Initialize(IVegaDatabase database)
    {
        var groups = (RelationalGroupService)database.Authorization;
        if (groups.Refresh is { } refresh)
            refresh.AfterMutation();
        else
        {
            groups.RefreshPermissionGroups();
            database.RoleLeases.SnapshotActive(DateTimeOffset.UtcNow);
        }
    }

    private async Task RunAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            await wake.WaitAsync(TimeSpan.FromMilliseconds(database is Vega.Persistence.Sqlite.SqliteVegaDatabase ? 650 : 450), stopping.Token).ConfigureAwait(false);
            if (database.IsReady) Reload();
        }
    }

    internal void RequestRefresh()
    {
        if (stopping.IsCancellationRequested) return;
        InvalidateCurrent();
        try { if (wake.CurrentCount == 0) wake.Release(); }
        catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException) { }
    }

    private void InvalidateCurrent()
    {
        lock (publication)
        {
            invalidationGeneration++;
            Volatile.Write(ref current, Snapshot.Empty);
        }
    }

    internal void IncludeLogin(AccountSnapshot account) => Reload(changedAccount: account);

    internal void AfterMutation(AccountSnapshot? changedAccount = null)
    {
        // A locally committed revocation must never fall back to the previous generation on error.
        Reload(invalidate: true, changedAccount);
    }

    private void Reload(bool invalidate = false, AccountSnapshot? changedAccount = null)
    {
        List<AccountChange> changes;
        if (invalidate) InvalidateCurrent();
        try
        {
            long observed = Environment.TickCount64;
            var online = accounts.GetOnlineAccounts();
            lock (sync)
            {
                if (stopping.IsCancellationRequested) return;
                if (changedAccount is not null && !invalidate)
                    recentLogins[changedAccount.Id] = observed;
                foreach (var (id, since) in recentLogins)
                {
                    if (observed - since >= 1000) recentLogins.Remove(id);
                    else online.TryAdd(id, null);
                }
                if (changedAccount is not null) online.TryAdd(changedAccount.Id, null);
                long generation;
                lock (publication) generation = invalidationGeneration;
                var next = ReadSnapshot(online, observed, out changes);
                lock (publication)
                {
                    if (generation != invalidationGeneration) return;
                    Volatile.Write(ref current, next);
                    Volatile.Write(ref lastObservation, observed);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failures.Add(1);
            Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message);
            return;
        }
        // Session notifications may call back into the database. They run after publication and outside its lock.
        if (!invalidate && changedAccount is null) accounts.PublishOnlineChanges(changes);
    }

    // Joining accounts are outside the online refresh set. Never publish their single-account view globally.
    internal IPlayerPermissionSnapshot ReadAdmissionSnapshot(AccountId account) =>
        ReadSnapshot(new() { [account] = null }, Environment.TickCount64, out _, account);

    private Snapshot ReadSnapshot(Dictionary<AccountId, AccountSnapshot?> online, long observed,
        out List<AccountChange> changes, AccountId? leaseAccount = null)
    {
        using var connection = open();
        // A deferred SQLite read avoids taking the writer reservation every 450 ms.
        using var tx = connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true)
            : connection.BeginTransaction(IsolationLevel.RepeatableRead);
        changes = RelationalAccountService.ReadOnlineChanges(connection, tx, online, out var membership);
        var rules = new RelationalGroupService.GroupIndex(RelationalGroupService.ReadGroups(connection, tx), observed);
        var leases = RelationalRoleLeaseService.ReadActive(connection, tx, leaseAccount, DateTimeOffset.UtcNow);
        tx.Commit();
        return new(rules, membership, leases, observed);
    }

    public void Dispose()
    {
        stopping.Cancel();
        try { worker.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        lock (sync) Volatile.Write(ref current, Snapshot.Empty);
        meter.Dispose();
        wake.Dispose();
        stopping.Dispose();
    }
}
