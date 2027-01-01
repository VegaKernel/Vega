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
        public IReadOnlyList<GroupSnapshot> Groups => rules.List;
        internal long Observed => observed;
        internal IEnumerable<AccountId> AccountIds => membership.Keys;
        // An unavailable view exposes no grants. Recovery can still enumerate its account IDs.
        internal Snapshot Invalidate() => new(new([], 0), membership, [], -1);
        internal long Age => Environment.TickCount64 - observed;
        internal bool IsFresh => observed >= 0 && Age < SnapshotTiming.MaximumAgeMs;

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
    private HashSet<AccountId>? pendingLogins;
    private Task<bool> loginRefresh = Task.FromResult(true);
    private readonly CancellationTokenSource stopping = new();
    private readonly Meter meter = new("Vega.Authorization");
    private readonly Counter<long> failures;
    private readonly Thread worker;
    private readonly Histogram<double> duration;
    private long lastObservation = -1;
    private Snapshot current = Snapshot.Empty;
    private readonly int period;
    private readonly Timer recovery;
    private bool recovering;
    private readonly Counter<long> recoveries;

    internal Snapshot Current
    {
        get
        {
            var view = Volatile.Read(ref current);
            return view.IsFresh ? view : Snapshot.Empty;
        }
    }

    // Completed polls postpone this one-shot timer. It never runs on the permission check path.
    private void Recover(object? state)
    {
        Snapshot basis;
        lock (publication)
        {
            basis = current;
            if (stopping.IsCancellationRequested || recovering) return;
            if (basis.Available && basis.Age < period)
            {
                ScheduleRecovery();
                return;
            }
            recovering = true;
        }
        try
        {
            if (!database.IsReady) return;
            // Skip the potentially blocked session observer. Read every grant again from the database.
            var ids = basis.AccountIds.ToDictionary(id => id, _ => (AccountSnapshot?)null);
            var next = ReadSnapshot(ids, out _);
            lock (publication)
            {
                // Any concurrent invalidation or publication supersedes this read.
                if (stopping.IsCancellationRequested || !ReferenceEquals(current, basis) || !next.IsFresh) return;
                Publish(next);
            }
            recoveries.Add(1);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordFailure(ex);
        }
        finally
        {
            lock (publication)
            {
                recovering = false;
                if (!stopping.IsCancellationRequested) ScheduleRecovery();
            }
        }
    }

    private void RecordFailure(Exception ex)
    {
        failures.Add(1);
        Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message);
    }

    private void Publish(Snapshot next)
    {
        Volatile.Write(ref current, next);
        Volatile.Write(ref lastObservation, next.Observed);
        if (!recovering) ScheduleRecovery();
    }

    private void ScheduleRecovery()
    {
        // Only probe when the normal worker has stalled, including in a session callback.
        recovery.Change(period + Math.Min(period, 5000), Timeout.Infinite);
    }

    public AuthorizationSnapshotRefresh(IVegaDatabase database, Func<DbConnection> open, int period = SnapshotTiming.ReconcileMs)
    {
        this.period = period;
        this.database = database;
        this.open = open;
        accounts = (RelationalAccountService)database.Accounts;
        var groups = (RelationalGroupService)database.Authorization;
        var leases = (RelationalRoleLeaseService)database.RoleLeases;
        duration = meter.CreateHistogram<double>("vega.authorization.refresh.duration", "ms");
        failures = meter.CreateCounter<long>("vega.authorization.refresh.failures");
        recoveries = meter.CreateCounter<long>("vega.authorization.refresh.recoveries");
        meter.CreateObservableGauge("vega.authorization.snapshot.age", () =>
        {
            long at = Volatile.Read(ref lastObservation);
            return at < 0 ? double.NaN : (Environment.TickCount64 - at) / 1000d;
        }, "s");
        recovery = new Timer(Recover);
        var previous = Volatile.Read(ref groups.Refresh);
        if (previous?.stopping.IsCancellationRequested == false ||
            Interlocked.CompareExchange(ref groups.Refresh, this, previous) != previous)
        {
            recovery.Dispose();
            meter.Dispose();
            wake.Dispose();
            stopping.Dispose();
            throw new InvalidOperationException("Authorization refresh already started.");
        }
        accounts.Refresh = leases.Refresh = this;
        if (database.IsReady && !Reload()) wake.Set();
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
        int delay = period, retry = 0;
        while (!stopping.IsCancellationRequested)
        {
            wake.WaitOne(delay);
            if (stopping.IsCancellationRequested) return;
            bool success = false;
            try { success = database.IsReady && Reload(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An observer failure must never terminate the dedicated worker or the process.
                RecordFailure(ex);
            }
            delay = SnapshotTiming.NextDelay(ref retry, success, period);
            lock (publication)
                if (!stopping.IsCancellationRequested) ScheduleRecovery();
        }
    }

    internal void RequestRefresh()
    {
        if (stopping.IsCancellationRequested) return;
        InvalidateCurrent();
        Wake();
    }

    private void Wake()
    {
        try { wake.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void InvalidateCurrent()
    {
        lock (publication)
        {
            invalidationGeneration++;
            Volatile.Write(ref current, current.Invalidate());
        }
    }

    internal async ValueTask<bool> IncludeLoginAsync(AccountSnapshot account)
    {
        Task<bool> batch;
        lock (publication)
        {
            if (stopping.IsCancellationRequested) return false;
            if (pendingLogins is null)
            {
                pendingLogins = [];
                loginRefresh = RefreshLoginsAsync(pendingLogins, loginRefresh);
            }
            pendingLogins.Add(account.Id);
            batch = loginRefresh;
        }

        // A failed read must not authenticate using an older view of the same account.
        return await batch.ConfigureAwait(false) &&
            Current.ResolveGroup(account.Id, account.GroupName, false, DateTimeOffset.UtcNow) == account.GroupName;
    }

    private async Task<bool> RefreshLoginsAsync(HashSet<AccountId> batch, Task previous)
    {
        // One short window for adjacent commits. During a slow read all later joins share the next one.
        await Task.Delay(10).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await previous.ConfigureAwait(false);
        lock (publication)
        {
            pendingLogins = null;
            if (stopping.IsCancellationRequested) return false;
        }
        return Reload(logins: batch);
    }

    internal void AfterMutation(AccountSnapshot? changedAccount = null)
    {
        // A locally committed revocation must never fall back to the previous generation on error.
        if (!Reload(invalidate: true, changedAccount)) Wake();
    }

    private bool Reload(bool invalidate = false, AccountSnapshot? changedAccount = null, HashSet<AccountId>? logins = null)
    {
        List<AccountChange> changes;
        long start = Stopwatch.GetTimestamp();
        if (invalidate) InvalidateCurrent();
        try
        {
            long captureStarted = Environment.TickCount64;
            var basis = Volatile.Read(ref current);
            Dictionary<AccountId, AccountSnapshot?>? online = null;
            try { online = accounts.GetOnlineAccounts(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Recheck the known IDs against SQL even if a session observer keeps throwing.
                RecordFailure(ex);
            }
            lock (sync)
            {
                if (stopping.IsCancellationRequested) return false;
                var latest = Volatile.Read(ref current);
                // A concurrent publication can include logins already absent from the short bridge.
                // Keep their IDs for this read, but always fetch their current rights from SQL.
                if (online is null || !ReferenceEquals(basis, latest))
                {
                    online ??= [];
                    foreach (var id in latest.AccountIds) online.TryAdd(id, null);
                }
                if (logins is not null)
                    foreach (var id in logins) online.TryAdd(id, null);
                foreach (var (id, since) in recentLogins)
                {
                    // A slow observer may return a list captured before a concurrent login committed.
                    if (captureStarted - since >= 1000) recentLogins.Remove(id);
                    else online.TryAdd(id, null);
                }
                if (changedAccount is not null) online.TryAdd(changedAccount.Id, null);
                long generation;
                lock (publication) generation = invalidationGeneration;
                var next = ReadSnapshot(online, out changes);
                lock (publication)
                {
                    if (generation != invalidationGeneration || !next.IsFresh || next.Observed < current.Observed) return false;
                    Publish(next);
                    if (logins is not null)
                        foreach (var id in logins) recentLogins[id] = Environment.TickCount64;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecordFailure(ex);
            return false;
        }
        finally { duration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
        // Session notifications may call back into the database. They run after publication and outside its lock.
        if (!invalidate && logins is null) accounts.PublishOnlineChanges(changes);
        return true;
    }

    // Joining accounts are outside the online refresh set. Never publish their single-account view globally.
    internal IPlayerPermissionSnapshot ReadAdmissionSnapshot(AccountId account) =>
        ReadSnapshot(new() { [account] = null }, out _, account);

    private Snapshot ReadSnapshot(Dictionary<AccountId, AccountSnapshot?> online,
        out List<AccountChange> changes, AccountId? leaseAccount = null)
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
        return new(rules, membership, leases, observed);
    }

    public void Dispose()
    {
        stopping.Cancel();
        wake.Set();
        worker.Join();
        recovery.DisposeAsync().AsTask().GetAwaiter().GetResult();
        lock (sync) Volatile.Write(ref current, Snapshot.Empty);
        meter.Dispose();
        wake.Dispose();
        stopping.Dispose();
    }
}
