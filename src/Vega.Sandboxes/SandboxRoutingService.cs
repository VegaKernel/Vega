using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

public sealed class SandboxRoutingService(
    ISandboxDirectory sandboxes,
    ISandboxTransferTicketService tickets,
    Func<SandboxEndpoint> primaryEndpoint,
    ISandboxSscStore? sscStore = null,
    SandboxSscMode primaryMode = SandboxSscMode.Disabled,
    bool primaryRequiresLogin = false) : ISandboxRoutingService
{
    public SandboxTransferResult PrepareEnter(
        string accountId,
        IReadOnlySet<string> permissions,
        WorldId originWorldId,
        WorldId targetWorldId) =>
        PrepareTransfer(accountId, permissions, originWorldId, targetWorldId);

    public SandboxTransferResult PrepareLeave(string accountId, WorldId originWorldId)
    {
        if (primaryRequiresLogin && accountId.StartsWith("guest:", StringComparison.Ordinal))
            return Reject(originWorldId, "sandbox.transfer.account_required", GetText("An authorized account session is required."));
        SandboxEndpoint endpoint = primaryEndpoint();
        SandboxSscMode originMode = ModeFor(originWorldId);
        SandboxSscMode targetMode = primaryMode;
        SandboxSscTransferPreparation prepared = PrepareSsc(
            accountId, originWorldId, WorldId.Primary, originMode, targetMode);
        if (!prepared.Accepted)
        {
            return Reject(originWorldId, prepared.ErrorCode ?? "sandbox.ssc.rejected",
                prepared.Message ?? GetText("SSC transfer preparation failed."));
        }

        SandboxTransferTicket ticket = tickets.Issue(
            accountId, originWorldId, WorldId.Primary, prepared.Lease?.LeaseId);
        return new SandboxTransferResult(true, WorldId.Primary, endpoint, ticket);
    }

    public SandboxTransferResult PrepareTransfer(
        string accountId,
        IReadOnlySet<string> permissions,
        WorldId originWorldId,
        WorldId targetWorldId)
    {
        if (originWorldId == WorldId.Primary && primaryRequiresLogin && accountId.StartsWith("guest:", StringComparison.Ordinal))
            return Reject(originWorldId, "sandbox.transfer.account_required", GetText("An authorized account session is required."));
        if (targetWorldId == WorldId.Primary)
        {
            return PrepareLeave(accountId, originWorldId);
        }

        SandboxStatus? target = sandboxes.Snapshot().FirstOrDefault(status =>
            status.Descriptor.WorldId == targetWorldId);
        if (target is null)
        {
            return Reject(originWorldId, "sandbox.transfer.not_found", GetText("Target world was not found."));
        }

        if (target.State != SandboxLifecycleState.Ready || target.Endpoint is null ||
            target.InstanceId is not Guid instanceId || instanceId == Guid.Empty)
        {
            return Reject(originWorldId, "sandbox.transfer.not_ready", GetText("Target world is not ready."));
        }

        if (target.OnlinePlayers >= target.Descriptor.PlayerCapacity)
        {
            return Reject(originWorldId, "sandbox.transfer.full", GetText("Target world is full."));
        }

        SandboxAccessPolicy access = target.Descriptor.Access;
        bool admitted = access.Mode switch
        {
            SandboxAccessMode.Public => true,
            SandboxAccessMode.Permission => access.Permission is not null && permissions.Contains(access.Permission),
            SandboxAccessMode.AllowList => access.AllowedAccounts?.Contains(accountId) == true,
            _ => false
        };
        if (!admitted)
        {
            return Reject(originWorldId, "sandbox.transfer.forbidden", GetText("Target world access policy rejected the account."));
        }

        SandboxSscMode originMode = ModeFor(originWorldId);
        SandboxSscTransferPreparation ssc = PrepareSsc(
            accountId, originWorldId, targetWorldId, originMode, target.Descriptor.SscMode);
        if (!ssc.Accepted)
        {
            return Reject(originWorldId, ssc.ErrorCode ?? "sandbox.ssc.rejected",
                ssc.Message ?? GetText("SSC transfer preparation failed."));
        }

        SandboxTransferTicket ticket = tickets.Issue(
            accountId, originWorldId, targetWorldId, ssc.Lease?.LeaseId, instanceId);
        return new SandboxTransferResult(true, targetWorldId, target.Endpoint, ticket);
    }

    public SandboxTransferResult AcceptTransfer(SandboxTransferTicket ticket, WorldId receivingWorldId)
    {
        if (receivingWorldId == WorldId.Primary ? ticket.TargetInstanceId != Guid.Empty :
            ticket.TargetInstanceId == Guid.Empty || !sandboxes.Snapshot().Any(status =>
                status.Descriptor.WorldId == receivingWorldId && status.State == SandboxLifecycleState.Ready &&
                status.InstanceId == ticket.TargetInstanceId))
        {
            return Reject(ticket.OriginWorldId, "sandbox.transfer.backend_lost", GetText("Target backend is no longer ready."));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var validation = tickets.ValidateAndConsume(ticket, receivingWorldId, now);
        if (validation != SandboxTransferValidationStatus.Accepted)
        {
            return Reject(ticket.OriginWorldId, $"sandbox.transfer.{validation.ToString().ToLowerInvariant()}",
                GetText($"Transfer ticket was rejected: {validation}."));
        }

        if (ticket.SscLeaseId is Guid leaseId)
        {
            if (sscStore is null)
                return Reject(ticket.OriginWorldId, "sandbox.ssc.store_unavailable", GetText("SSC persistence is unavailable on the receiving process."));
            SandboxSscTransferPreparation committed = sscStore.CommitTransfer(
                leaseId, ticket.AccountId, receivingWorldId, DateTimeOffset.UtcNow);
            if (!committed.Accepted)
            {
                return Reject(ticket.OriginWorldId, committed.ErrorCode ?? "sandbox.ssc.commit_failed",
                    committed.Message ?? GetText("SSC transfer commit failed."));
            }
        }

        return new SandboxTransferResult(true, receivingWorldId, null, ticket);
    }

    private SandboxSscTransferPreparation PrepareSsc(
        string accountId,
        WorldId originWorldId,
        WorldId targetWorldId,
        SandboxSscMode originMode,
        SandboxSscMode targetMode)
    {
        if (sscStore is null)
        {
            return originMode == SandboxSscMode.Disabled && targetMode == SandboxSscMode.Disabled
                ? new SandboxSscTransferPreparation(true)
                : new SandboxSscTransferPreparation(
                    false,
                    ErrorCode: "sandbox.ssc.store_unavailable",
                    Message: GetText("SSC persistence is unavailable."));
        }

        return sscStore.PrepareTransfer(
            accountId, originWorldId, targetWorldId, originMode, targetMode,
            DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
    }

    private SandboxSscMode ModeFor(WorldId worldId)
    {
        if (worldId == WorldId.Primary)
        {
            return primaryMode;
        }

        return sandboxes.Snapshot().FirstOrDefault(status => status.Descriptor.WorldId == worldId)?.Descriptor.SscMode
            ?? SandboxSscMode.Disabled;
    }

    private static SandboxTransferResult Reject(WorldId fallback, string code, string message) =>
        new(false, fallback, null, null, code, message);
}
