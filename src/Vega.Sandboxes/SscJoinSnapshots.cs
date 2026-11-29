using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

/// <summary>Retains the initial native client character for an explicitly authorized primary-world upload.</summary>
internal sealed class SscJoinSnapshots : IDisposable
{
    private readonly IPlayerSessionLifecycle lifecycle;
    private readonly IPlayerSessionEnteredWorld entering;
    private readonly ISandboxSscCharacterAdapter characters;
    private readonly WorldId worldId;
    private readonly IOperationsLogger logger;
    private readonly object sync = new();
    private readonly Dictionary<PlayerSessionId, string?> snapshots = [];
    private bool disposed;

    public SscJoinSnapshots(IPlayerSessionLifecycle lifecycle, IPlayerSessionEnteredWorld entering,
        ISandboxSscCharacterAdapter characters, WorldId worldId, IOperationsLogger logger)
    {
        this.lifecycle = lifecycle;
        this.entering = entering;
        this.characters = characters;
        this.worldId = worldId;
        this.logger = logger;
        lifecycle.Closed += OnClosed;
        entering.EnteredWorld += OnEnteredWorld;
    }

    public string? Get(PlayerSessionId session)
    {
        lock (sync) return snapshots.GetValueOrDefault(session);
    }

    private void OnEnteredWorld(PlayerSnapshot player)
    {
        if (player.WorldId != worldId || player.SessionId is not { } session ||
            player.Connection is not { LoginPhase: ConnectionLoginPhase.FullyConnected } connection ||
            !string.IsNullOrWhiteSpace(connection.TrustedTransferAccountId)) return;
        // Reserve this exact session so close/dispose during capture can revoke it.
        lock (sync) if (disposed || !snapshots.TryAdd(session, null)) return;
        try
        {
            using var cancellation = new CancellationTokenSource();
            var capture = characters.CaptureJoinAsync(player, cancellation.Token);
            if (capture.IsCompletedSuccessfully && capture.Result is { Succeeded: true, Payload: { Length: <= 131072 } payload })
            {
                lock (sync) if (snapshots.ContainsKey(session)) snapshots[session] = payload;
            }
            else cancellation.Cancel();
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText("SSC native join snapshot unavailable."), ex,
                correlationId: session.ToString());
        }
    }

    private void OnClosed(PlayerSessionClosed closed)
    {
        lock (sync) snapshots.Remove(closed.SessionId);
    }

    public void Dispose()
    {
        entering.EnteredWorld -= OnEnteredWorld;
        lifecycle.Closed -= OnClosed;
        lock (sync)
        {
            disposed = true;
            snapshots.Clear();
        }
    }
}
