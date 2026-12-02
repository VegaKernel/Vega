using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed record WorldInspectionTarget(WorldId WorldId, Guid InstanceId, SandboxInspectionRequest Request)
{
    internal bool Matches(SandboxInspectionSnapshot snapshot) =>
        snapshot.WorldId == WorldId && snapshot.InstanceId == InstanceId && snapshot.Kind == Request.Kind;
}

/// <summary>One bounded background read for the currently visible operator view.</summary>
internal sealed class WorldInspectionSampler(
    Func<WorldId, Guid, SandboxInspectionRequest, CancellationToken, ValueTask<SandboxInspectionSnapshot?>>? read,
    Action<Action> post, CancellationToken stopping)
{
    private WorldInspectionTarget? selected;
    private SandboxInspectionSnapshot? snapshot;
    private bool pending;
    private long nextRead;
    internal bool Completed { get; private set; }

    internal SandboxInspectionSnapshot? Poll(WorldInspectionTarget? target)
    {
        if (selected != target)
        {
            selected = target;
            snapshot = null;
            Completed = false;
            nextRead = 0;
        }
        if (target is null || read is null) return null;
        long now = Environment.TickCount64;
        if (!pending && now >= nextRead && !stopping.IsCancellationRequested)
        {
            pending = true;
            nextRead = now + 1_000;
            _ = Task.Run(async () =>
            {
                SandboxInspectionSnapshot? result;
                try { result = await read(target.WorldId, target.InstanceId, target.Request, stopping).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                { result = null; }
                if (stopping.IsCancellationRequested) return;
                post(() =>
                {
                    pending = false;
                    if (selected != target) return; // Do not publish a result for the previous tab or process.
                    snapshot = result is not null && target.Matches(result) ? result : null;
                    Completed = true;
                });
            });
        }
        return snapshot;
    }
}
