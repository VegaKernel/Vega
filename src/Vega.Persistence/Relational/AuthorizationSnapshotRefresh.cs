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
        Dictionary<AccountId, RoleLeaseSnapshot> leases, long observed, bool recovery = false) : IPlayerPermissionSnapshot
    {
        internal static readonly Snapshot Empty = new(new([], 0), [], [], -1);
        public bool Available => observed >= 0;
        public IReadOnlyList<GroupSnapshot> Groups => rules.List;
        internal long Observed => observed;
        internal IEnumerable<AccountId> AccountIds => membership.Keys;
        internal bool IsRecovery => recovery;
        internal long Age => Environment.TickCount64 - observed;
        internal bool IsFresh => observed >= 0 && Age < 1000;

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

        public bool? Decide(string groupName, string permission) => rules.Decide(groupName, permission);

        public bool HasPermission(string groupName, string permission) => rules.HasPermission(groupName, permission);

        public bool TryGetGroup(string groupName, out GroupSnapshot? group) => rules.TryGetGroup(groupName, out group);
    }

    private readonly IVegaDatabase database;
    private readonly Func<DbConnection> open;
    private readonly RelationalAccountService accounts;
    private readonly object sync = new();
    private readonly object publication = new();
    private readonly AutoResetEvent wake = new(false);
    private long invalidationGeneration;
    // Bridge the short interval between a committed login and publication of its online session.
    private readonly Dictionary<AccountId, long> recentLogins = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Meter meter = new("Vega.Authorization");
    private readonly Counter<long> failures;
    private readonly Thread worker;
    private readonly Histogram<double> duration;
    private long lastObservation = -1;
    private Snapshot current = Snapshot.Empty;
    private Task recovery = Task.CompletedTask;
    private long nextRecovery;

    internal Snapshot Current
    {
        get
        {
            var view = Volatile.Read(ref current);
            if (!view.Available) return Snapshot.Empty;
            long age = view.Age;
            // Once in recovery, renew before expiry while there is still demand.
            if (age >= (view.IsRecovery ? 500 : 1250)) RequestRecovery(view);
            return age < 1000 ? view : Snapshot.Empty;
        }
    }

    // A stalled session observer or slow connection can hold the normal refresh loop.
    // Reuse only the account IDs, never old grants, memberships or lease information.
    private void RequestRecovery(Snapshot expired)
    {
        lock (publication)
        {
            long now = Environment.TickCount64;
            if (stopping.IsCancellationRequested || !ReferenceEquals(expired, current) ||
                !recovery.IsCompleted || now < nextRecovery) return;
            nextRecovery = now + 500;
            recovery = Task.Run(() => Recover(expired));
        }
    }

    private void Recover(Snapshot expired)
    {
        try
        {
            if (stopping.IsCancellationRequested || !database.IsReady) return;
            var accountsToRead = expired.AccountIds.ToDictionary(id => id, _ => (AccountSnapshot?)null);
            var next = ReadSnapshot(accountsToRead, out _, recovery: true);
            lock (publication)
            {
                // A revocation, login or regular poll that published first always wins.
                if (stopping.IsCancellationRequested || !ReferenceEquals(current, expired) || !next.IsFresh) return;
                Volatile.Write(ref current, next);
                Volatile.Write(ref lastObservation, next.Observed);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failures.Add(1);
            Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message);
        }
    }

    public AuthorizationSnapshotRefresh(IVegaDatabase database, Func<DbConnection> open)
    {
        this.database = database;
        this.open = open;
        accounts = (RelationalAccountService)database.Accounts;
        var groups = (RelationalGroupService)database.Authorization;
        var leases = (RelationalRoleLeaseService)database.RoleLeases;
        duration = meter.CreateHistogram<double>("vega.authorization.refresh.duration", "ms");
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
            wake.Dispose();
            stopping.Dispose();
            throw new InvalidOperationException("Authorization refresh already started.");
        }
        accounts.Refresh = leases.Refresh = this;
        if (database.IsReady) Reload();
        // Database reads here are synchronous. Do not queue revocation checks behind gameplay or plugin I/O.
        worker = new Thread(Run) { IsBackground = true, Name = "Vega authorization" };
        worker.Start();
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

    // Cosmetic only. Never hand out the old rules or reuse them for an account that no longer exists.
    internal GroupSnapshot? RecentChatGroup(AccountId? account, string sessionGroup, bool includeLeases, DateTimeOffset now)
    {
        var view = Volatile.Read(ref current);
        if (!view.Available || Environment.TickCount64 - view.Observed >= 10_000 ||
            view.ResolveGroup(account, sessionGroup, includeLeases, now) is not { } group ||
            !view.TryGetGroup(group, out var stored) || stored is null) return null;
        return new GroupSnapshot(stored.Name, null, System.Collections.Frozen.FrozenSet<string>.Empty)
            { Presentation = stored.Presentation };
    }

    private void Run()
    {
        int period = database is Vega.Persistence.Sqlite.SqliteVegaDatabase ? 650 : 450;
        int delay = period;
        while (!stopping.IsCancellationRequested)
        {
            wake.WaitOne(delay);
            if (stopping.IsCancellationRequested) return;
            long start = Environment.TickCount64;
            try { if (database.IsReady) Reload(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An observer failure must never terminate the dedicated worker or the process.
                failures.Add(1);
                Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message);
            }
            delay = (int)Math.Max(50, period - (Environment.TickCount64 - start));
        }
    }

    internal void RequestRefresh()
    {
        if (stopping.IsCancellationRequested) return;
        InvalidateCurrent();
        try { wake.Set(); }
        catch (ObjectDisposedException) { }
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
        long start = Stopwatch.GetTimestamp();
        if (invalidate) InvalidateCurrent();
        try
        {
            var online = accounts.GetOnlineAccounts();
            lock (sync)
            {
                if (stopping.IsCancellationRequested) return;
                long observed = Environment.TickCount64;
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
                var next = ReadSnapshot(online, out changes);
                lock (publication)
                {
                    if (generation != invalidationGeneration || next.Observed < current.Observed) return;
                    Volatile.Write(ref current, next);
                    Volatile.Write(ref lastObservation, next.Observed);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failures.Add(1);
            Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message);
            return;
        }
        finally { duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
        // Session notifications may call back into the database. They run after publication and outside its lock.
        if (!invalidate && changedAccount is null) accounts.PublishOnlineChanges(changes);
    }

    // Joining accounts are outside the online refresh set. Never publish their single-account view globally.
    internal IPlayerPermissionSnapshot ReadAdmissionSnapshot(AccountId account) =>
        ReadSnapshot(new() { [account] = null }, out _, account);

    private Snapshot ReadSnapshot(Dictionary<AccountId, AccountSnapshot?> online,
        out List<AccountChange> changes, AccountId? leaseAccount = null, bool recovery = false)
    {
        using var connection = open();
        long observed = Environment.TickCount64;
        // A deferred SQLite read avoids taking the writer reservation on each poll.
        using var tx = connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true)
            : connection.BeginTransaction(IsolationLevel.RepeatableRead);
        changes = RelationalAccountService.ReadOnlineChanges(connection, tx, online, out var membership);
        var rules = new RelationalGroupService.GroupIndex(RelationalGroupService.ReadGroups(connection, tx), observed);
        var leases = RelationalRoleLeaseService.ReadActive(connection, tx, leaseAccount, DateTimeOffset.UtcNow);
        tx.Commit();
        return new(rules, membership, leases, observed, recovery);
    }

    public void Dispose()
    {
        stopping.Cancel();
        wake.Set();
        worker.Join();
        Task pending;
        lock (publication) pending = recovery;
        pending.GetAwaiter().GetResult();
        lock (sync) Volatile.Write(ref current, Snapshot.Empty);
        meter.Dispose();
        wake.Dispose();
        stopping.Dispose();
    }
}
