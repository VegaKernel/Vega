using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Sandbox discovery and lifecycle operations exposed to ordinary Vega plugins.</summary>
public interface IPluginSandboxes
{
    /// <summary>Reports whether lifecycle operations are available from this host.</summary>
    bool CanControl { get; }

    /// <summary>Lists the sandboxes known to the host.</summary>
    IReadOnlyList<SandboxStatus> Snapshot();

    /// <summary>Requests creation of a sandbox using the supplied world and launch settings.</summary>
    ValueTask<SandboxOperationResult> CreateAsync(
        SandboxCreateRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Starts the sandbox identified by its world ID.</summary>
    ValueTask<SandboxOperationResult> StartAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the sandbox identified by its world ID.</summary>
    ValueTask<SandboxOperationResult> StopAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default);

    /// <summary>Restarts the sandbox identified by its world ID.</summary>
    ValueTask<SandboxOperationResult> RestartAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default);

    /// <summary>Resets the sandbox using its configured source or the supplied replacement source.</summary>
    ValueTask<SandboxOperationResult> ResetAsync(
        WorldId worldId,
        string? replacementSource = null,
        CancellationToken cancellationToken = default);

    /// <summary>Requests permanent removal of the specified sandbox.</summary>
    ValueTask<SandboxOperationResult> DestroyAsync(
        WorldId worldId,
        CancellationToken cancellationToken = default);
}

/// <summary>Provides the fallback sandbox context for hosts without a sandbox controller.</summary>
public static class VegaPluginSandboxes
{
    /// <summary>Gets a sandbox context that reports lifecycle control as unavailable.</summary>
    public static IPluginSandboxes Unavailable { get; } = new UnavailablePluginSandboxes();

    private sealed class UnavailablePluginSandboxes : IPluginSandboxes
    {
        public bool CanControl => false;

        public IReadOnlyList<SandboxStatus> Snapshot() => [];

        public ValueTask<SandboxOperationResult> CreateAsync(
            SandboxCreateRequest request,
            CancellationToken cancellationToken = default) => Rejected();

        public ValueTask<SandboxOperationResult> StartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) => Rejected();

        public ValueTask<SandboxOperationResult> StopAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) => Rejected();

        public ValueTask<SandboxOperationResult> RestartAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) => Rejected();

        public ValueTask<SandboxOperationResult> ResetAsync(
            WorldId worldId,
            string? replacementSource = null,
            CancellationToken cancellationToken = default) => Rejected();

        public ValueTask<SandboxOperationResult> DestroyAsync(
            WorldId worldId,
            CancellationToken cancellationToken = default) => Rejected();

        private static ValueTask<SandboxOperationResult> Rejected() => ValueTask.FromResult(
            new SandboxOperationResult(
                SandboxOperationStatus.Rejected,
                ErrorCode: "sandbox.control_unavailable",
                Message: "Sandbox control is unavailable in this Vega process."));
    }
}
