using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;

namespace Vega.Sandboxes;

internal sealed class SandboxRuntimeState(SandboxDescriptor descriptor)
{
    public SandboxDescriptor Descriptor { get; set; } = descriptor;
    public SandboxLifecycleState State { get; set; } = SandboxLifecycleState.Defined;
    public Process? Process { get; set; }
    public Guid InstanceId { get; set; }
    public string? StatusPath { get; set; }
    public bool DesiredRunning { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    public int OnlinePlayers { get; set; }
    public IReadOnlyList<SandboxPlayerPresence> Players { get; set; } = [];
    public double TicksPerSecond { get; set; }
    public long WorkingSetBytes { get; set; }
    public double CpuPercent { get; set; }
    public DateTimeOffset? LastCpuSampleAt { get; set; }
    public TimeSpan LastCpuTime { get; set; }
    public int CpuBudgetBreaches { get; set; }
    public int RestartCount { get; set; }
    public string? Failure { get; set; }

    public void ReleaseProcess()
    {
        lock (this)
        {
            Process?.Dispose();
            Process = null;
        }
    }

    private int? LiveProcessId()
    {
        lock (this) return Process is { HasExited: false } process ? process.Id : null;
    }

    public SandboxStatus Snapshot()
    {
        var worldFile = new FileInfo(Descriptor.InstanceWorldPath);
        return new SandboxStatus(
            Descriptor,
            State,
            State == SandboxLifecycleState.Ready ? new SandboxEndpoint("127.0.0.1", Descriptor.ListenerPort) : null,
            LiveProcessId(),
            StartedAt,
            LastHeartbeatAt,
            ReadyAt,
            OnlinePlayers,
            TicksPerSecond,
            new SandboxResourceSnapshot(CpuPercent, WorkingSetBytes, worldFile.Exists ? worldFile.Length : 0),
            RestartCount,
            Failure,
            DesiredRunning) { InstanceId = Process is null ? null : InstanceId, Players = State == SandboxLifecycleState.Ready ? Players : [] };
    }

    public SandboxOperationResult Applied(string message) =>
        new(SandboxOperationStatus.Applied, Snapshot(), Message: message);

    public SandboxOperationResult Already(string message) =>
        new(SandboxOperationStatus.AlreadyInDesiredState, Snapshot(), Message: message);

    public void Log(IOperationsLogger logger, string transition) => logger.Log(
        OperationsLogLevel.Information,
        "sandboxes",
        ServerText($"Sandbox '{Descriptor.WorldId}' transition: {ServerText(transition)}; state={ServerText(State.ToString())}; revision={Descriptor.Revision}."));
}
