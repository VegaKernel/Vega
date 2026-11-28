using static Vega.Contracts.Localization.VegaText;
using System.Data.Common;

namespace Vega.Persistence.Relational;

/// <summary>Refresh cross-process permission changes away from packet processing.</summary>
internal sealed class AuthorizationSnapshotRefresh : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Task worker;

    public AuthorizationSnapshotRefresh(IVegaDatabase database)
    {
        var accounts = (RelationalAccountService)database.Accounts;
        var groups = (RelationalGroupService)database.Authorization;
        var leases = (RelationalRoleLeaseService)database.RoleLeases;
        groups.BackgroundPermissionReads = true;
        leases.BackgroundPermissionReads = true;
        worker = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(450));
            while (await timer.WaitForNextTickAsync(stopping.Token).ConfigureAwait(false))
            {
                if (!database.IsReady) continue;
                try
                {
                    accounts.RefreshOnlineAccounts();
                    groups.RefreshPermissionGroups();
                    leases.RefreshCache();
                }
                catch (DbException ex) { System.Diagnostics.Trace.TraceWarning(ServerText("Permission snapshot reload failed: {0}"), ex.Message); }
            }
        });
    }

    public void Dispose()
    {
        stopping.Cancel();
        try { worker.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { stopping.Dispose(); }
    }
}
