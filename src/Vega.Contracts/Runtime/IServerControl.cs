using static Vega.Contracts.Localization.VegaText;
namespace Vega.Contracts.Runtime;

/// <summary>
/// Performs process-level server operations without exposing Terraria runtime types.
/// </summary>
public interface IServerControl
{
    ValueTask SaveAsync(CancellationToken cancellationToken = default);

    ValueTask ShutdownAsync(
        string reason,
        CancellationToken cancellationToken = default);

    ValueTask ShutdownWithoutSaveAsync(string reason, CancellationToken cancellationToken = default) =>
        ValueTask.FromException(new NotSupportedException(GetText("Shutdown without save is unavailable.")));

    ValueTask SetPasswordAsync(string password, CancellationToken cancellationToken = default) =>
        ValueTask.FromException(new NotSupportedException(GetText("Runtime password changes are unavailable.")));
}
