using System.Text.Json;

namespace Vega.PluginSdk;

/// <summary>Selects the diagnostic operations available to a trusted plugin.</summary>
[Flags]
public enum VegaDebugCapabilities
{
    /// <summary>No diagnostic operations are enabled.</summary>
    None = 0,
    /// <summary>Allows collection of process and managed runtime metrics.</summary>
    Runtime = 1 << 0,
    /// <summary>Allows enumeration of loaded assemblies.</summary>
    Assemblies = 1 << 1,
    /// <summary>Allows process threads to be inspected.</summary>
    Threads = 1 << 2,
    /// <summary>Allows inspection of objects registered as diagnostic roots.</summary>
    Roots = 1 << 3,
    /// <summary>Allows inspection of nonpublic members on accessible objects.</summary>
    NonPublicMembers = 1 << 4,
    /// <summary>Allows diagnostic method calls on accessible objects.</summary>
    MethodInvoke = 1 << 5,
    /// <summary>Allows diagnostic changes to writable members.</summary>
    StateMutation = 1 << 6,
    /// <summary>Allows an explicit garbage collection request.</summary>
    GarbageCollection = 1 << 7,
    /// <summary>Allows bounded packet and processor tracing.</summary>
    NetworkTrace = 1 << 8
}

/// <summary>Captures process, managed memory and thread counters at one point in time.</summary>
/// <param name="FrameworkDescription">The .NET runtime description.</param>
/// <param name="RuntimeIdentifier">The platform identifier used by the runtime.</param>
/// <param name="ProcessArchitecture">The architecture of the server process.</param>
/// <param name="ProcessId">The operating system process identifier.</param>
/// <param name="Uptime">Time elapsed since the process started.</param>
/// <param name="WorkingSetBytes">Physical memory currently in the process working set, in bytes.</param>
/// <param name="PrivateMemoryBytes">Private memory allocated to the process, in bytes.</param>
/// <param name="ManagedHeapBytes">Managed heap size reported by the runtime, in bytes.</param>
/// <param name="TotalAllocatedBytes">Cumulative managed allocations reported by the runtime, in bytes.</param>
/// <param name="Gen0Collections">Number of generation zero collections.</param>
/// <param name="Gen1Collections">Number of generation one collections.</param>
/// <param name="Gen2Collections">Number of generation two collections.</param>
/// <param name="ThreadCount">Number of operating system threads in the process.</param>
/// <param name="ThreadPoolMaxWorkerThreads">Maximum number of thread pool worker threads.</param>
/// <param name="ThreadPoolMaxIoThreads">Maximum number of thread pool I/O completion threads.</param>
/// <param name="ThreadPoolAvailableWorkerThreads">Worker threads available when sampled.</param>
/// <param name="ThreadPoolAvailableIoThreads">I/O completion threads available when sampled.</param>
/// <param name="CapturedAt">Time at which the counters were captured.</param>
public sealed record VegaDebugRuntimeSnapshot(
    string FrameworkDescription,
    string RuntimeIdentifier,
    string ProcessArchitecture,
    int ProcessId,
    TimeSpan Uptime,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    long ManagedHeapBytes,
    long TotalAllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int ThreadCount,
    int ThreadPoolMaxWorkerThreads,
    int ThreadPoolMaxIoThreads,
    int ThreadPoolAvailableWorkerThreads,
    int ThreadPoolAvailableIoThreads,
    DateTimeOffset CapturedAt);

/// <summary>Describes an assembly loaded in the running server.</summary>
/// <param name="Name">The assembly name.</param>
/// <param name="Version">The assembly version.</param>
/// <param name="LoadContext">The name of the assembly load context.</param>
/// <param name="IsCollectible">Whether the assembly's load context supports unloading.</param>
/// <param name="IsDynamic">Whether the assembly was created dynamically.</param>
/// <param name="Location">The assembly file path, when available.</param>
public sealed record VegaDebugAssemblySnapshot(
    string Name,
    string Version,
    string LoadContext,
    bool IsCollectible,
    bool IsDynamic,
    string? Location);

/// <summary>Describes an operating system thread at the time of sampling.</summary>
/// <param name="Id">The operating system thread identifier.</param>
/// <param name="State">The sampled execution state, when available.</param>
/// <param name="WaitReason">The reason a waiting thread is blocked, when available.</param>
/// <param name="TotalProcessorTime">Accumulated CPU time for this thread, when available.</param>
public sealed record VegaDebugThreadSnapshot(
    int Id,
    string? State,
    string? WaitReason,
    TimeSpan? TotalProcessorTime);

/// <summary>Identifies a named object available for diagnostic inspection.</summary>
/// <param name="Name">The root name accepted by the inspection API.</param>
/// <param name="TypeName">The runtime type of the registered object.</param>
/// <param name="AssemblyName">The assembly that defines the object's type.</param>
public sealed record VegaDebugRootSnapshot(
    string Name,
    string TypeName,
    string AssemblyName);

/// <summary>Identifies which kind of member was inspected.</summary>
public enum VegaDebugMemberKind
{
    /// <summary>A field on the inspected type.</summary>
    Field,
    /// <summary>A property on the inspected type.</summary>
    Property
}

/// <summary>Describes a single inspected member and its diagnostic value.</summary>
/// <param name="Name">The member name on the inspected type.</param>
/// <param name="TypeName">The declared type of the member.</param>
/// <param name="Kind">Whether the member is a field or a property.</param>
/// <param name="IsPublic">Whether the member is publicly accessible.</param>
/// <param name="IsStatic">Whether the member belongs to the type itself.</param>
/// <param name="CanRead">Whether the inspection API can read the member.</param>
/// <param name="CanWrite">Whether the inspection API can write the member.</param>
/// <param name="Value">The formatted value if the member was read successfully.</param>
/// <param name="Error">The failure description if reading the member failed.</param>
public sealed record VegaDebugMemberSnapshot(
    string Name,
    string TypeName,
    VegaDebugMemberKind Kind,
    bool IsPublic,
    bool IsStatic,
    bool CanRead,
    bool CanWrite,
    string? Value,
    string? Error);

/// <summary>Reports the type and members found at a diagnostic object path.</summary>
/// <param name="Root">The registered root used to locate the object.</param>
/// <param name="Path">The member path relative to that root.</param>
/// <param name="TypeName">The runtime type of the inspected object.</param>
/// <param name="Members">The members included in this inspection.</param>
public sealed record VegaDebugObjectSnapshot(
    string Root,
    string Path,
    string TypeName,
    IReadOnlyList<VegaDebugMemberSnapshot> Members);

/// <summary>Describes a diagnostic method call on an object reachable from a registered root.</summary>
/// <param name="Root">The registered root from which to resolve the target.</param>
/// <param name="Path">The member path from the root to the target object.</param>
/// <param name="Method">The name of the method to call.</param>
/// <param name="Arguments">The JSON arguments in method parameter order.</param>
public sealed record VegaDebugInvocationRequest(
    string Root,
    string Path,
    string Method,
    IReadOnlyList<JsonElement> Arguments);

/// <summary>Reports the result of a diagnostic method call.</summary>
/// <param name="Succeeded">Whether the method call succeeded.</param>
/// <param name="ReturnType">The reported return type, when available.</param>
/// <param name="Value">The formatted return value, when available.</param>
/// <param name="Error">The failure description when invocation failed.</param>
public sealed record VegaDebugInvocationResult(
    bool Succeeded,
    string? ReturnType,
    string? Value,
    string? Error);

/// <summary>Describes a diagnostic write to a member reachable from a registered root.</summary>
/// <param name="Root">The diagnostic root containing the target.</param>
/// <param name="Path">The member path to update relative to the root.</param>
/// <param name="Value">The replacement value encoded as JSON.</param>
public sealed record VegaDebugMutationRequest(
    string Root,
    string Path,
    JsonElement Value);

/// <summary>Reports the result of a diagnostic member write.</summary>
/// <param name="Succeeded">Whether the write succeeded.</param>
/// <param name="Error">The failure description when the write failed.</param>
public sealed record VegaDebugMutationResult(
    bool Succeeded,
    string? Error);

/// <summary>Limits the duration, size and scope of a temporary packet trace.</summary>
/// <param name="DurationSeconds">The requested trace duration in seconds.</param>
/// <param name="MaxEvents">The maximum number of events to retain.</param>
/// <param name="Slot">An optional player slot filter.</param>
/// <param name="PacketIds">The packet IDs to include, or null to accept all IDs.</param>
/// <param name="IncludeInbound">Whether to record packets received by the server.</param>
/// <param name="IncludeOutbound">Whether to record packets sent by the server.</param>
public sealed record VegaDebugNetworkTraceOptions(
    int DurationSeconds = 10,
    int MaxEvents = 4096,
    int? Slot = null,
    IReadOnlyList<int>? PacketIds = null,
    bool IncludeInbound = true,
    bool IncludeOutbound = true);

/// <summary>Describes a packet observed during a diagnostic trace.</summary>
/// <param name="Timestamp">Time at which the packet was observed.</param>
/// <param name="Direction">The recorded direction of travel.</param>
/// <param name="PacketId">The protocol packet ID, when identified.</param>
/// <param name="Size">The recorded packet size in bytes.</param>
/// <param name="Slot">The player slot associated with the packet, when available.</param>
public sealed record VegaDebugNetworkPacket(
    DateTimeOffset Timestamp,
    string Direction,
    int? PacketId,
    int Size,
    int? Slot);

/// <summary>Aggregates execution measurements for a packet processor.</summary>
/// <param name="Processor">The processor being measured.</param>
/// <param name="PacketType">The packet type to which these measurements apply.</param>
/// <param name="Calls">The number of measured calls.</param>
/// <param name="TotalMicroseconds">Total processing time in microseconds.</param>
/// <param name="AverageMicroseconds">Average processing time per call in microseconds.</param>
/// <param name="MaxMicroseconds">Longest measured call in microseconds.</param>
/// <param name="NonAllowDecisions">The number of decisions other than allowing the packet.</param>
/// <param name="LastDecision">The last recorded decision, when available.</param>
/// <param name="LastReason">The reason associated with the last recorded decision, when available.</param>
public sealed record VegaDebugPacketProcessorMetric(
    string Processor,
    string PacketType,
    long Calls,
    double TotalMicroseconds,
    double AverageMicroseconds,
    double MaxMicroseconds,
    long NonAllowDecisions,
    string? LastDecision,
    string? LastReason);

/// <summary>Captures the retained events and processor metrics for a diagnostic trace.</summary>
/// <param name="Active">Whether the trace is currently recording.</param>
/// <param name="StartedAt">The time recording began, when available.</param>
/// <param name="ExpiresAt">The configured end time of the trace, when available.</param>
/// <param name="Packets">The retained packet observations.</param>
/// <param name="ProcessorMetrics">The aggregated processor measurements.</param>
/// <param name="DroppedPackets">The number of packet observations the trace could not retain.</param>
public sealed record VegaDebugNetworkTraceSnapshot(
    bool Active,
    DateTimeOffset? StartedAt,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<VegaDebugNetworkPacket> Packets,
    IReadOnlyList<VegaDebugPacketProcessorMetric> ProcessorMetrics,
    long DroppedPackets);

/// <summary>
/// Process-internal diagnostics intended for explicitly trusted tooling plugins.
/// Dangerous capabilities are separately gated by the host configuration.
/// </summary>
public interface IVegaDebugContext
{
    /// <summary>Gets the diagnostic permissions granted to this plugin by the host.</summary>
    VegaDebugCapabilities Capabilities { get; }

    /// <summary>Captures memory, process and thread counters for the running server.</summary>
    VegaDebugRuntimeSnapshot CaptureRuntime();

    /// <summary>Lists assemblies loaded in the server process and their load contexts.</summary>
    IReadOnlyList<VegaDebugAssemblySnapshot> SnapshotAssemblies();

    /// <summary>Samples the operating system threads of the server process.</summary>
    IReadOnlyList<VegaDebugThreadSnapshot> SnapshotThreads();

    /// <summary>Lists the named objects exposed for diagnostic inspection.</summary>
    IReadOnlyList<VegaDebugRootSnapshot> SnapshotRoots();

    /// <summary>Reads up to the specified number of members from an object at a registered root and path.</summary>
    VegaDebugObjectSnapshot Inspect(string root, string? path = null, int maxMembers = 128);

    /// <summary>Invokes the requested diagnostic method using the supplied JSON arguments.</summary>
    ValueTask<VegaDebugInvocationResult> InvokeAsync(
        VegaDebugInvocationRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Attempts to set the target member from its JSON value.</summary>
    VegaDebugMutationResult SetValue(VegaDebugMutationRequest request);

    /// <summary>Requests garbage collection for the specified generation with optional compaction.</summary>
    void CollectGarbage(int generation = -1, bool compact = false);

    /// <summary>
    /// Starts a bounded, temporary network and packet-pipeline trace. The trace automatically stops
    /// after the requested duration so diagnostics cannot accidentally become a permanent packet sniffer.
    /// </summary>
    void StartNetworkTrace(VegaDebugNetworkTraceOptions options)
    {
        EnsureDebugAccess();
        VegaDebugNetworkDiagnostics.Start(options);
    }

    /// <summary>Ends the current packet trace.</summary>
    void StopNetworkTrace()
    {
        EnsureDebugAccess();
        VegaDebugNetworkDiagnostics.Stop();
    }

    /// <summary>Reads the current trace status, retained observations and processor metrics.</summary>
    VegaDebugNetworkTraceSnapshot CaptureNetworkTrace()
    {
        EnsureDebugAccess();
        return VegaDebugNetworkDiagnostics.Capture();
    }

    private void EnsureDebugAccess()
    {
        if (Capabilities == VegaDebugCapabilities.None)
        {
            throw new InvalidOperationException("The Vega DEBUG API is disabled or this plugin is not trusted.");
        }
    }
}

/// <summary>Provides the diagnostic context used when the host grants no debug capabilities.</summary>
public static class VegaDebug
{
    /// <summary>Gets a context that reports no diagnostic capabilities.</summary>
    public static IVegaDebugContext Disabled { get; } = new DisabledDebugContext();

    private sealed class DisabledDebugContext : IVegaDebugContext
    {
        public VegaDebugCapabilities Capabilities => VegaDebugCapabilities.None;

        public VegaDebugRuntimeSnapshot CaptureRuntime() => throw Disabled();

        public IReadOnlyList<VegaDebugAssemblySnapshot> SnapshotAssemblies() => throw Disabled();

        public IReadOnlyList<VegaDebugThreadSnapshot> SnapshotThreads() => throw Disabled();

        public IReadOnlyList<VegaDebugRootSnapshot> SnapshotRoots() => throw Disabled();

        public VegaDebugObjectSnapshot Inspect(string root, string? path = null, int maxMembers = 128) =>
            throw Disabled();

        public ValueTask<VegaDebugInvocationResult> InvokeAsync(
            VegaDebugInvocationRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<VegaDebugInvocationResult>(Disabled());

        public VegaDebugMutationResult SetValue(VegaDebugMutationRequest request) => throw Disabled();

        public void CollectGarbage(int generation = -1, bool compact = false) => throw Disabled();

        public void StartNetworkTrace(VegaDebugNetworkTraceOptions options) => throw Disabled();

        public void StopNetworkTrace() => throw Disabled();

        public VegaDebugNetworkTraceSnapshot CaptureNetworkTrace() => throw Disabled();

        private static InvalidOperationException Disabled() =>
            new("The Vega DEBUG API is disabled or this plugin is not trusted.");
    }
}
