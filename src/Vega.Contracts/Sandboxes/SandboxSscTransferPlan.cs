using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Worlds;

namespace Vega.Contracts.Sandboxes;

/// <summary>Validates both revisions before either character can be changed by a transfer.</summary>
internal readonly record struct SandboxSscTransferPlan(SandboxSscTransferPreparation Result, bool WriteOrigin = false, bool WriteTarget = false)
{
    internal static WorldId Scope(WorldId world, SandboxSscMode mode) => mode == SandboxSscMode.Inherit ? WorldId.Primary : world;

    internal static SandboxSscTransferPlan Evaluate(SandboxSscTransferLease lease, long originRevision, long targetRevision,
        string? staged, WorldId receiving, SandboxSscStateSnapshot? origin, long? targetRevisionNow)
    {
        if (!string.Equals(lease.TargetWorldId.Value, receiving.Value, StringComparison.OrdinalIgnoreCase))
            return Reject("sandbox.ssc.lease_mismatch", GetText("SSC transfer lease does not match this target world."));

        if (!Enum.IsDefined(lease.TargetMode) || !Enum.IsDefined(lease.OriginMode))
            return Reject("sandbox.ssc.unsupported", GetText("Target SSC mode is not supported."));

        bool hasOrigin = lease.OriginMode != SandboxSscMode.Disabled;
        bool sameScope = hasOrigin && string.Equals(Scope(lease.OriginWorldId, lease.OriginMode).Value,
            Scope(receiving, lease.TargetMode).Value, StringComparison.OrdinalIgnoreCase);
        // Disconnect may have already saved the staged source before the target accepted it.
        bool alreadySaved = staged is not null && origin?.Payload == staged;
        if (hasOrigin && !alreadySaved && (origin?.Revision ?? 0) != originRevision)
            return Reject("sandbox.ssc.revision_conflict", GetText("Origin character changed while transfer was in flight."));
        long currentTarget = targetRevisionNow ?? 0;
        if (lease.TargetMode != SandboxSscMode.Disabled && currentTarget != targetRevision && !(sameScope && alreadySaved))
            return Reject("sandbox.ssc.revision_conflict", GetText($"Target SSC revision changed from {targetRevision} to {currentTarget} while transfer was in flight."));

        bool restorePrimary = lease.TargetMode == SandboxSscMode.Inherit &&
            lease.OriginMode is SandboxSscMode.CopyOnEnter or SandboxSscMode.Isolated;
        if (restorePrimary && targetRevisionNow is null)
            return Reject("sandbox.ssc.primary_baseline_missing", GetText("The shared primary character baseline is missing; refusing to leak sandbox state into primary."));
        if (!restorePrimary && staged is null && lease.TargetMode is (SandboxSscMode.Inherit or SandboxSscMode.CopyOnEnter))
            return Reject("sandbox.ssc.source_state_missing", GetText("Source character state was not staged before transfer."));

        bool writeTarget = lease.TargetMode switch
        {
            SandboxSscMode.Inherit => !restorePrimary && !sameScope,
            SandboxSscMode.CopyOnEnter => true,
            SandboxSscMode.Isolated => targetRevisionNow is null && staged is not null,
            _ => false
        };
        return new(new(true, lease), hasOrigin && staged is not null && !alreadySaved, writeTarget);
    }

    private static SandboxSscTransferPlan Reject(string code, string message) => new(new(false, ErrorCode: code, Message: message));
}
