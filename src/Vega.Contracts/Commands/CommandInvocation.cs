using Vega.Contracts.Worlds;

namespace Vega.Contracts.Commands;

public sealed record CommandInvocation(
    string Name,
    IReadOnlyList<string> Arguments,
    ICommandPrincipal Principal,
    ICommandOutput Output,
    bool Silent = false)
{
    public Vega.Contracts.Players.PlayerSessionId? ExpectedTargetSession { get; init; }

    /// <summary>
    /// World in which this command is being executed. Legacy callers default to the primary world.
    /// </summary>
    public WorldId WorldId { get; init; } = WorldId.Primary;
}

public interface ICommandPrincipal
{
    string Name { get; }
    bool IsServer { get; }
    bool HasPermission(string permission);
}

/// <summary>A verified account invoking a command without a player session or console privileges.</summary>
public interface IAccountCommandPrincipal : ICommandPrincipal
{
    /// <summary>The current permanent group verified by the host for this invocation.</summary>
    string GroupName { get; }
}

public interface ICommandOutput
{
    ValueTask InfoAsync(string message, CancellationToken cancellationToken = default);
    ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default);
    ValueTask WarningAsync(string message, CancellationToken cancellationToken = default);
    ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default);
}
