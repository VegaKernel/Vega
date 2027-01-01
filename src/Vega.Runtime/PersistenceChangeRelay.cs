using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Regions;
using Vega.Contracts.Sandboxes;
using Vega.Core.Bans;
using Vega.Persistence;
using Vega.Sandboxes.Transport;

namespace Vega.Runtime;

// No plugin message or database values are accepted as authority. The
// authenticated hint only tells the receiver to refresh its local snapshot.
internal sealed class PersistenceChangeRelay : IDisposable
{
    private readonly IAccountChangeSource accounts;
    private readonly IGroupChangeSource groups;
    private readonly IRoleLeaseChangeSource leases;
    private readonly IRegionChangeObservations regions;
    private readonly GlobalBanService bans;
    private readonly SandboxPipeTransport transport;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Task worker;
    private int pending;
    private int disposed;

    public PersistenceChangeRelay(IVegaDatabase database, GlobalBanService bans, SandboxPipeTransport transport)
    {
        accounts = (IAccountChangeSource)database.Accounts;
        groups = (IGroupChangeSource)database.Authorization;
        leases = (IRoleLeaseChangeSource)database.RoleLeases;
        regions = (IRegionChangeObservations)database.Regions;
        this.bans = bans;
        this.transport = transport;
        accounts.AccountChanged += AccountChanged;
        groups.GroupChanged += GroupChanged;
        leases.RoleLeaseChanged += LeaseChanged;
        regions.Changed += RegionChanged;
        bans.ChangeCommitted += BanChanged;
        worker = Task.Run(RunAsync);
    }

    public static void Receive(IVegaDatabase database, GlobalBanService bans, SandboxPersistenceChange change)
    {
        if ((change & SandboxPersistenceChange.Authorization) != 0) database.RequestAuthorizationRefresh();
        if ((change & SandboxPersistenceChange.Regions) != 0) database.RequestRegionRefresh();
        if ((change & SandboxPersistenceChange.Bans) != 0) bans.RequestRefresh();
    }

    // Match the local refresh policy. A new account or metadata update cannot revoke
    // existing grants. Identify observations by operation, since actors can be players.
    internal static bool ChangesMembership(AccountChange change) =>
        change.Operation is not ("account.refreshed" or "account.deleted") &&
        change.Before is { } before && before.GroupName != change.After?.GroupName;

    private void AccountChanged(AccountChange change)
    {
        if (ChangesMembership(change)) Mark(SandboxPersistenceChange.Authorization);
    }
    private void GroupChanged(GroupChange _) => Mark(SandboxPersistenceChange.Authorization);
    private void LeaseChanged(RoleLeaseChange _) => Mark(SandboxPersistenceChange.Authorization);
    private void RegionChanged(RegionChangedEvent _) => Mark(SandboxPersistenceChange.Regions);
    private void BanChanged() => Mark(SandboxPersistenceChange.Bans);

    private void Mark(SandboxPersistenceChange change)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        if (Interlocked.Or(ref pending, (int)change) != 0) return;
        try { wake.Release(); } catch (ObjectDisposedException) { }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await wake.WaitAsync(stopping.Token).ConfigureAwait(false);
                var change = (SandboxPersistenceChange)Interlocked.Exchange(ref pending, 0);
                if (change != SandboxPersistenceChange.None)
                {
                    try { await transport.BroadcastPersistenceChangeAsync(change, stopping.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        // Directory/transport faults do not retire the relay. Periodic
                        // DB refresh remains the acknowledged fallback.
                        System.Diagnostics.Trace.TraceWarning("Persistence hint delivery failed.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        accounts.AccountChanged -= AccountChanged;
        groups.GroupChanged -= GroupChanged;
        leases.RoleLeaseChanged -= LeaseChanged;
        regions.Changed -= RegionChanged;
        bans.ChangeCommitted -= BanChanged;
        stopping.Cancel();
        try { worker.GetAwaiter().GetResult(); }
        finally { wake.Dispose(); stopping.Dispose(); }
    }
}
