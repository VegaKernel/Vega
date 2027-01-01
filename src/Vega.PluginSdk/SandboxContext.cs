using Vega.Contracts.Sandboxes;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Session-bound movement between Level 1 arenas.</summary>
public static class SandboxSceneExtensions
{
    /// <summary>Reserves a place and moves this session to a pixel position inside the arena.
    /// Failure leaves the previous membership intact. The scene must belong to this plugin activation.</summary>
    public static ValueTask<PlayerOperationResult> EnterAsync(this ISandboxScene room, PluginPlayer player,
        PlayerPosition spawn, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(player);
        return player.EnterSceneAsync(room, spawn, cancellationToken);
    }
}

/// <summary>Sandbox discovery and lifecycle operations exposed to ordinary Vega plugins.</summary>
public interface IPluginSandboxes
{
    /// <summary>Reserves an exclusive Level 1 arena in the current world. Use room.EnterAsync(player, spawn)
    /// to admit and teleport together. Disposal or plugin unload releases the reservation.
    /// This uses the current world's simulation and does not start a server or copy tiles.</summary>
    ISandboxScene CreateScene(string name, SceneBounds bounds, int capacity = 255);
    /// <summary>Whether this session in the current world can receive shared chat, including relayed messages.</summary>
    bool UsesSharedChat(SceneSessionObserver player) => true;
    /// <summary>Typed local notifications between sandbox worlds and primary. Peer IDs are world IDs, not external cluster server IDs.</summary>
    IPluginCluster Messages { get; }
    /// <summary>Reports whether Level 2 process lifecycle operations are available from this host.</summary>
    bool CanControl { get; }

    /// <summary>Lists the sandboxes known to the host.</summary>
    IReadOnlyList<SandboxStatus> Snapshot();

    /// <summary>Transfers the exact live player session to a ready world. The host checks
    /// world access, authorization and SSC and selects the available transport.
    /// Applied means the destination confirmed the session and any required character restore.
    /// IsPending means confirmation was lost or timed out. Do not repeat the transfer or grant items.
    /// The old player snapshot is retired after success.</summary>
    ValueTask<SandboxPlayerTransferResult> TransferAsync(PluginPlayer player, WorldId target,
        CancellationToken cancellationToken = default);

    /// <summary>Defines a sandbox with explicit access policy and ordinary launch defaults; does not start it.</summary>
    ValueTask<SandboxOperationResult> CreateAsync(WorldId worldId, SandboxAccessPolicy access,
        string? sourceWorldPath = null, int playerCapacity = 16,
        SandboxPersistenceMode persistence = SandboxPersistenceMode.Temporary, CancellationToken cancellationToken = default) =>
        CreateAsync(new SandboxCreateRequest(worldId.Value, worldId.Value, sourceWorldPath, persistence, playerCapacity,
            access, null, SandboxSscMode.Inherit, new HashSet<string>(StringComparer.OrdinalIgnoreCase)), cancellationToken);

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
