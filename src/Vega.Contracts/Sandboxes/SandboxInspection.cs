using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;

namespace Vega.Contracts.Sandboxes;

/// <summary>A bounded, read-only request for one visible operator view, not a remote command.</summary>
public sealed record SandboxInspectionRequest(WorldInspectionKind Kind, OperationsLogFilter? Filter = null)
{
    public bool IsValid => Enum.IsDefined(Kind) &&
        (Filter is null || Kind == WorldInspectionKind.Console && Filter.Limit is > 0 and <= 2_000 &&
            (Filter.MinimumLevel is null || Enum.IsDefined(Filter.MinimumLevel.Value)) &&
            Filter.Source?.Length is not > 128 && Filter.Text?.Length is not > 512);
}

/// <summary>Detached data from the specific backend generation that owns this world.</summary>
public sealed record SandboxInspectionSnapshot(WorldId WorldId, Guid InstanceId, WorldInspectionKind Kind,
    string? Text = null, IReadOnlyList<OperationsLogRecord>? Logs = null);
