using Vega.Contracts.Worlds;
using Vega.Contracts.Players;
using Vega.Contracts.Accounts;

namespace Vega.Contracts.Sandboxes;

public enum SandboxPersistenceMode
{
    Temporary,
    Persistent,
    External
}

public enum SandboxIsolationLevel
{
    Scene = 1,
    Process = 2
}

/// <summary>Native world generation settings; size 1–3, difficulty 0–3, evil -1 (random), 0 (corruption), 1 (crimson).</summary>
public sealed record SandboxWorldGeneration(int Size = 1, int Difficulty = 0, int Evil = -1, string Seed = "")
{
    public bool IsValid() => Size is >= 1 and <= 3 && Difficulty is >= 0 and <= 3 && Evil is >= -1 and <= 1 &&
        Seed is not null && Seed.Length <= 256 && !Seed.Any(char.IsControl);
}

public enum SandboxAccessMode
{
    Public,
    Permission,
    AllowList
}

public enum SandboxSscMode
{
    Inherit,
    CopyOnEnter,
    Isolated,
    Disabled
}

public enum SandboxLifecycleState
{
    Defined,
    Materializing,
    Starting,
    Ready,
    Stopping,
    Stopped,
    Resetting,
    Destroying,
    Degraded,
    Failed
}

public sealed record SandboxAccessPolicy(
    SandboxAccessMode Mode,
    string? Permission = null,
    IReadOnlySet<string>? AllowedAccounts = null);

public sealed record SandboxDescriptor(
    WorldId WorldId,
    string DisplayName,
    string SourceWorldPath,
    string InstanceWorldPath,
    SandboxPersistenceMode Persistence,
    int PlayerCapacity,
    SandboxAccessPolicy Access,
    TimeSpan? IdleTimeToLive,
    SandboxSscMode SscMode,
    IReadOnlySet<string> EnabledModules,
    int ListenerPort,
    long Revision,
    DateTimeOffset CreatedAt,
    string TemplateRevision)
{
    public BuildProtectionState InitialBuildProtection { get; init; } = new();
    public SandboxIsolationLevel IsolationLevel { get; init; } = SandboxIsolationLevel.Process;
    public bool OwnsSourceTemplate { get; init; }
    /// <summary>Allowed ServerPlugins file stems. Null inherits the server selection, an empty set disables external plugins.</summary>
    public IReadOnlySet<string>? ServerPlugins { get; init; }
    /// <summary>Optional native generation plan, retained for the first start and reset. A generated world has an empty SourceWorldPath.</summary>
    public SandboxWorldGeneration? Generation { get; init; }
}

public sealed record SandboxCreateRequest(
    string WorldId,
    string DisplayName,
    string? SourceWorldPath,
    SandboxPersistenceMode Persistence,
    int PlayerCapacity,
    SandboxAccessPolicy Access,
    TimeSpan? IdleTimeToLive,
    SandboxSscMode SscMode,
    IReadOnlySet<string> EnabledModules,
    int? ListenerPort = null)
{
    /// <summary>Only activate these installed ServerPlugins, by file name without .dll. Omit to inherit, use an empty set for none.</summary>
    public IReadOnlySet<string>? ServerPlugins { get; init; }
    /// <summary>Place a portable schematic on a copy of SourceWorldPath, or on newly generated terrain when it is null.</summary>
    public SandboxSchematicBootstrap? Schematic { get; init; }
    public SandboxWorldGeneration? Generation { get; init; }
    public SandboxIsolationLevel IsolationLevel { get; init; } = SandboxIsolationLevel.Process;
    public BuildProtectionState BuildProtection { get; init; } = new();
}

public sealed record SandboxSchematicBootstrap(string SchematicPath, int X, int Y);

public sealed record SandboxEndpoint(string Host, int Port);

public sealed record SandboxResourceSnapshot(
    double CpuPercent,
    long WorkingSetBytes,
    long StorageBytes);

/// <summary>Read-only identity of a connected player, scoped to its owning world and session.</summary>
public sealed record SandboxPlayerPresence(WorldId WorldId, PlayerId Id, PlayerSessionId SessionId, string Name)
{
    public bool Matches(PlayerSnapshot player) => player.WorldId == WorldId && player.Id == Id && player.SessionId == SessionId;
}

public sealed record SandboxStatus(
    SandboxDescriptor Descriptor,
    SandboxLifecycleState State,
    SandboxEndpoint? Endpoint,
    int? ProcessId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastHeartbeatAt,
    DateTimeOffset? ReadyAt,
    int OnlinePlayers,
    double TicksPerSecond,
    SandboxResourceSnapshot Resources,
    int RestartCount,
    string? Failure,
    bool DesiredRunning)
{
    /// <summary>Generation identity of the currently observed backend, when running.</summary>
    public Guid? InstanceId { get; init; }
    public IReadOnlyList<SandboxPlayerPresence> Players { get; init; } = [];
}

public enum SandboxOperationStatus
{
    Applied,
    AlreadyInDesiredState,
    NotFound,
    Conflict,
    Rejected,
    TimedOut,
    Failed
}

public sealed record SandboxOperationResult(
    SandboxOperationStatus Status,
    SandboxStatus? Sandbox = null,
    string? ErrorCode = null,
    string? Message = null)
{
    public bool IsSuccess => Status is SandboxOperationStatus.Applied or SandboxOperationStatus.AlreadyInDesiredState;
}

public interface ISandboxDirectory
{
    IReadOnlyList<SandboxStatus> Snapshot();
}

public interface ISandboxControlService : ISandboxDirectory, IDisposable
{

    ValueTask<SandboxOperationResult> CreateAsync(
        SandboxCreateRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<SandboxOperationResult> StartAsync(WorldId worldId, CancellationToken cancellationToken = default);

    ValueTask<SandboxOperationResult> StopAsync(WorldId worldId, CancellationToken cancellationToken = default);

    ValueTask<SandboxOperationResult> RestartAsync(WorldId worldId, CancellationToken cancellationToken = default);

    ValueTask<SandboxOperationResult> ResetAsync(
        WorldId worldId,
        string? replacementSource = null,
        CancellationToken cancellationToken = default);

    ValueTask<SandboxOperationResult> DestroyAsync(WorldId worldId, CancellationToken cancellationToken = default);

    /// <summary>Destructive external administration must revalidate the observed descriptor under the service's mutation gate.</summary>
    ValueTask<SandboxOperationResult> ResetConfirmedAsync(WorldId worldId, long expectedRevision, DateTimeOffset expectedCreatedAt,
        string? replacementSource = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SandboxOperationResult(SandboxOperationStatus.Rejected, ErrorCode: "sandbox.confirmed_mutation_unsupported"));

    ValueTask<SandboxOperationResult> DestroyConfirmedAsync(WorldId worldId, long expectedRevision, DateTimeOffset expectedCreatedAt,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SandboxOperationResult(SandboxOperationStatus.Rejected, ErrorCode: "sandbox.confirmed_mutation_unsupported"));
}

public sealed record SandboxTransferTicket(
    Guid TicketId,
    string AccountId,
    WorldId OriginWorldId,
    WorldId TargetWorldId,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string Nonce,
    string Signature,
    Guid? SscLeaseId = null,
    Guid TargetInstanceId = default);

public enum SandboxTransferValidationStatus
{
    Accepted,
    InvalidSignature,
    Expired,
    Replayed,
    WrongTarget
}

/// <summary>Optional support for verifying a ticket before its durable admission is claimed.</summary>
public interface ISandboxTransferTicketVerifier
{
    SandboxTransferValidationStatus Validate(SandboxTransferTicket ticket, WorldId receivingWorldId, DateTimeOffset now);
}

public interface ISandboxTransferTicketService
{
    SandboxTransferTicket Issue(string accountId, WorldId originWorldId, WorldId targetWorldId, Guid? sscLeaseId = null,
        Guid targetInstanceId = default);

    SandboxTransferValidationStatus ValidateAndConsume(
        SandboxTransferTicket ticket,
        WorldId receivingWorldId,
        DateTimeOffset now);
}

public sealed record SandboxTransferResult(
    bool Accepted,
    WorldId EffectiveWorldId,
    SandboxEndpoint? Endpoint,
    SandboxTransferTicket? Ticket,
    string? ErrorCode = null,
    string? Message = null);

public interface ISandboxRoutingService
{
    SandboxTransferResult PrepareEnter(
        string accountId,
        IReadOnlySet<string> permissions,
        WorldId originWorldId,
        WorldId targetWorldId);

    SandboxTransferResult PrepareLeave(string accountId, WorldId originWorldId);

    SandboxTransferResult PrepareTransfer(
        string accountId,
        IReadOnlySet<string> permissions,
        WorldId originWorldId,
        WorldId targetWorldId);

    SandboxTransferResult AcceptTransfer(SandboxTransferTicket ticket, WorldId receivingWorldId);
}


public sealed record SandboxSscStateSnapshot(
    string AccountId,
    WorldId ScopeWorldId,
    long Revision,
    string Payload,
    DateTimeOffset UpdatedAt);

public enum SandboxSscWriteStatus
{
    Applied,
    Conflict,
    Rejected
}

public sealed record SandboxSscWriteResult(
    SandboxSscWriteStatus Status,
    SandboxSscStateSnapshot? State = null,
    string? ErrorCode = null,
    string? Message = null)
{
    public bool IsSuccess => Status == SandboxSscWriteStatus.Applied;
}

public sealed record SandboxSscTransferLease(
    Guid LeaseId,
    string AccountId,
    WorldId OriginWorldId,
    WorldId TargetWorldId,
    SandboxSscMode OriginMode,
    SandboxSscMode TargetMode,
    DateTimeOffset ExpiresAt);

public sealed record SandboxSscTransferPreparation(
    bool Accepted,
    SandboxSscTransferLease? Lease = null,
    string? ErrorCode = null,
    string? Message = null);

public interface ISandboxSscStore
{
    bool Supports(SandboxSscMode mode);

    SandboxSscStateSnapshot? Read(string accountId, WorldId worldId, SandboxSscMode mode);

    SandboxSscWriteResult Save(
        string accountId,
        WorldId worldId,
        SandboxSscMode mode,
        string payload,
        long expectedRevision,
        DateTimeOffset now);

    /// <summary>Periodic checkpoint; implementations may retain an identical revision after checking expectedRevision.</summary>
    SandboxSscWriteResult SaveCheckpoint(string accountId, WorldId worldId, SandboxSscMode mode, string payload,
        long expectedRevision, DateTimeOffset now) => Save(accountId, worldId, mode, payload, expectedRevision, now);

    SandboxSscTransferPreparation PrepareTransfer(
        string accountId,
        WorldId originWorldId,
        WorldId targetWorldId,
        SandboxSscMode originMode,
        SandboxSscMode targetMode,
        DateTimeOffset now,
        TimeSpan lifetime);

    SandboxSscTransferPreparation StageTransferState(
        Guid leaseId,
        string accountId,
        string payload,
        DateTimeOffset now);

    SandboxSscTransferPreparation CommitTransfer(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now);

    int DeleteWorldState(WorldId worldId);
}

/// <summary>Supports retrying a signed transfer after a lost commit acknowledgement.
/// Implementations must commit the receipt and both character revisions in one transaction.</summary>
public interface ISandboxSscAdmissionStore : ISandboxSscStore
{
    /// <summary>Update an existing primary profile by revision, rejecting unexpired handoffs in the same transaction.</summary>
    SandboxSscWriteResult SaveOffline(string accountId, string payload, long expectedRevision, DateTimeOffset now);

    SandboxSscTransferPreparation CommitTransfer(
        Guid leaseId,
        string accountId,
        WorldId receivingWorldId,
        DateTimeOffset now,
        Guid admissionTicketId);
}

public sealed record SandboxSscCharacterCaptureResult(
    bool Succeeded,
    string? Payload = null,
    string? ErrorCode = null);

public sealed record SandboxSscCharacterApplyResult(
    bool Succeeded,
    string? ErrorCode = null)
{
    /// <summary>For native SSC, confirms delivery to this connection after the last character packet.
    /// The reconciliation loop must not wait for a slow client before initializing other sessions.</summary>
    public Task<bool>? Delivery { get; init; }
}

public interface ISandboxSscCharacterAdapter
{
    /// <summary>Whether the connected client accepts server-authoritative character replacements.</summary>
    bool SupportsLiveRestore => true;
    ValueTask<SandboxSscCharacterCaptureResult> CaptureAsync(
        PlayerId playerId,
        CancellationToken cancellationToken = default);

    ValueTask<SandboxSscCharacterApplyResult> ApplyAsync(
        PlayerId playerId,
        string payload,
        CancellationToken cancellationToken = default);

    ValueTask<SandboxSscCharacterCaptureResult> CaptureAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
        CaptureAsync(player.Id, cancellationToken);

    /// <summary>Returns the initial connection character, preferring an earlier native character-received snapshot where available.</summary>
    ValueTask<SandboxSscCharacterCaptureResult> CaptureJoinAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
        CaptureAsync(player, cancellationToken);

    ValueTask<SandboxSscCharacterApplyResult> ApplyAsync(PlayerSnapshot player, string payload, CancellationToken cancellationToken = default) =>
        ApplyAsync(player.Id, payload, cancellationToken);

    /// <summary>Produces a server-owned starter character, never an import of a client character.</summary>
    ValueTask<SandboxSscCharacterCaptureResult> CreateInitialAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
        PlayerAccountBinding binding, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SandboxSscCharacterCaptureResult(false, ErrorCode: "ssc.initial_unavailable"));

    ValueTask<SandboxSscCharacterCaptureResult> CaptureAuthenticatedAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
        PlayerAccountBinding binding, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SandboxSscCharacterCaptureResult(false, ErrorCode: "ssc.authenticated_capture_unavailable"));

    ValueTask<SandboxSscCharacterApplyResult> ApplyAuthenticatedAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
        PlayerAccountBinding binding, string payload, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SandboxSscCharacterApplyResult(false, "ssc.authenticated_apply_unavailable"));
}

public sealed record SandboxTransferAdmissionResult(
    bool Accepted,
    string? ErrorCode = null,
    string? Message = null,
    SandboxTransferTicket? Ticket = null);

public interface ISandboxTransferAdmissionService
{
    void Withdraw(Guid ticketId);

    SandboxTransferAdmissionResult Register(
        SandboxTransferTicket ticket,
        string effectiveEndpoint,
        string clientUuid,
        DateTimeOffset now);

    SandboxTransferAdmissionResult Consume(
        WorldId receivingWorldId,
        string effectiveEndpoint,
        string clientUuid,
        DateTimeOffset now);
}

/// <summary>Applied requires a confirmed join. An unconfirmed switch must not be retried as a new transfer.</summary>
public sealed record SandboxPlayerTransferResult(bool Applied, string? ErrorCode = null)
{
    /// <summary>The switch was sent, but the destination has not confirmed a final outcome.</summary>
    public bool IsPending => !Applied && ErrorCode == "sandbox.transfer.unconfirmed";
}

public interface ISandboxPlayerTransferBoundary
{
    ValueTask<bool> CanTransferAsync(PlayerSnapshot player, CancellationToken cancellationToken);

    ValueTask<SandboxPlayerTransferResult> TransferAsync(
        PlayerId playerId,
        SandboxEndpoint endpoint,
        SandboxTransferTicket ticket,
        CancellationToken cancellationToken = default);

    ValueTask<SandboxPlayerTransferResult> TransferAsync(PlayerSnapshot player, SandboxEndpoint endpoint, SandboxTransferTicket ticket, CancellationToken cancellationToken = default) =>
        TransferAsync(player.Id, endpoint, ticket, cancellationToken);
}

public sealed record SandboxBackendHeartbeat(
    WorldId WorldId,
    Guid InstanceId,
    SandboxLifecycleState State,
    int ProcessId,
    DateTimeOffset Timestamp,
    DateTimeOffset StartedAt,
    int OnlinePlayers,
    double TicksPerSecond,
    long WorkingSetBytes,
    string RuntimeVersion,
    string Signature)
{
    public IReadOnlyList<SandboxPlayerPresence> Players { get; init; } = [];
}
