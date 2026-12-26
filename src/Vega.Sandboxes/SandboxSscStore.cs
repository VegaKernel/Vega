using static Vega.Contracts.Localization.VegaText;
using System.Text;
using System.Text.Json;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

/// <summary>
/// Small shared persistence boundary for sandbox SSC state. Every operation reloads under an
/// inter-process file lock so independently supervised Vega backends cannot overwrite each other's
/// revisions with stale in-memory copies.
/// </summary>
public sealed class SandboxSscStore : ISandboxSscAdmissionStore
{
    private const int MaximumPayloadBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object sync = new();
    private readonly SandboxSscCheckpointBatch checkpoints = new();
    private readonly string path;
    private readonly string lockPath;

    public SandboxSscStore(string path)
    {
        this.path = Path.GetFullPath(path);
        lockPath = this.path + ".lock";
    }

    public bool Supports(SandboxSscMode mode) => Enum.IsDefined(mode);

    public SandboxSscStateSnapshot? Read(string accountId, WorldId worldId, SandboxSscMode mode)
    {
        if (mode == SandboxSscMode.Disabled)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        // A snapshot read does not change entries or consume transfer leases.
        return WithLockedState(DateTimeOffset.UtcNow, state =>
            FindState(state, accountId, Scope(worldId, mode))?.ToSnapshot(), write: false);
    }

    internal const string MigrationBackupSuffix = ".before-database";

    /// <summary>Offline migration. Preserve the source until the destination has committed the complete store.</summary>
    public void MigrateToDatabase(Action<long, IReadOnlyList<SandboxSscStateSnapshot>> import, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(import);
        lock (sync)
        {
            using var sharedLock = AcquireFileLock();
            var source = Load(path, requireExisting: true);
            ValidateImportState(source, primaryOnly: false);
            if (source.Leases.Any(lease => lease.ExpiresAt > now))
                throw new InvalidDataException(GetText("Active SSC transfers exist. Stop all worlds and wait for the leases to expire before migrating."));
            if (File.Exists(path + MigrationBackupSuffix))
                throw new IOException(GetText("A previous SSC migration backup already exists."));
            import(source.Sequence, source.Entries.Select(entry => entry.ToSnapshot()).ToArray());
            File.Move(path, path + MigrationBackupSuffix);
        }
    }

    public static bool HasDatabaseMigrationBackup(string path) => File.Exists(path + MigrationBackupSuffix);

    public sealed record PrimaryImportResult(int Imported, int AlreadyPresent, string? SharedBackup);

    /// <summary>Atomically import primary characters into the shared store, preserving other worlds and refusing conflicting records.</summary>
    public PrimaryImportResult ImportPrimary(IReadOnlyDictionary<string, string> payloads, DateTimeOffset now)
    {
        var source = new State();
        foreach (var pair in payloads)
            source.Entries.Add(new Entry(pair.Key, WorldId.Primary.Value, ++source.Sequence, pair.Value, now));
        ValidateImportState(source, primaryOnly: true);
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream sharedLock = AcquireFileLock();
            return MergePrimaryAndPublish(source, now);
        }
    }

    private PrimaryImportResult MergePrimaryAndPublish(State source, DateTimeOffset now)
    {
        State target = Load(path);
        ValidateImportState(target, primaryOnly: false);
        if (target.Leases.Any(lease => lease.ExpiresAt > now))
            throw new InvalidDataException(GetText("Active SSC transfers exist. Stop all worlds and wait for the leases to expire before migrating."));
        int imported = 0;
        int identical = 0;
        var primary = target.Entries.Where(entry => string.Equals(entry.ScopeWorldId, WorldId.Primary.Value, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => entry.AccountId, StringComparer.OrdinalIgnoreCase);
        foreach (Entry entry in source.Entries)
        {
            if (primary.TryGetValue(entry.AccountId, out Entry? existing))
            {
                if (!string.Equals(existing.Payload, entry.Payload, StringComparison.Ordinal))
                    throw new InvalidDataException(GetText("Primary SSC stores contain conflicting character data. Neither store was modified."));
                identical++;
                continue;
            }
            target.Sequence = checked(target.Sequence + 1);
            target.Entries.Add(entry with { Revision = target.Sequence, ScopeWorldId = WorldId.Primary.Value });
            imported++;
        }

        // Backup precedes atomic publication; a retry recognizes byte-identical payloads.
        string? backup = null;
        if (File.Exists(path))
        {
            backup = path + $".before-primary-migration.{Guid.NewGuid():N}";
            File.Copy(path, backup, overwrite: false);
        }
        target.Leases.RemoveAll(lease => lease.ExpiresAt <= now);
        SaveAtomic(target);
        return new(imported, identical, backup);
    }

    private static void ValidateImportState(State state, bool primaryOnly)
    {
        if (state.Sequence < 0 || state.Entries is null || state.Leases is null || state.Leases.Any(lease => lease is null))
            throw new InvalidDataException(GetText("SSC store metadata is invalid."));
        var keys = new HashSet<(string AccountId, string Scope)>();
        foreach (Entry entry in state.Entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.AccountId) || string.IsNullOrWhiteSpace(entry.ScopeWorldId) ||
                entry.AccountId != entry.AccountId.Trim() || entry.Revision <= 0 || entry.Revision > state.Sequence ||
                entry.Payload is null || !IsPayloadValid(entry.Payload) ||
                (primaryOnly && !string.Equals(entry.ScopeWorldId, WorldId.Primary.Value, StringComparison.OrdinalIgnoreCase)) ||
                !keys.Add((entry.AccountId.ToUpperInvariant(), entry.ScopeWorldId.ToUpperInvariant())))
                throw new InvalidDataException(GetText("SSC store contains invalid or duplicate character entries."));
        }
    }

    public SandboxSscWriteResult Save(
        string accountId,
        WorldId worldId,
        SandboxSscMode mode,
        string payload,
        long expectedRevision,
        DateTimeOffset now) => SaveCore(accountId, worldId, mode, payload, expectedRevision, now, skipUnchanged: false);

    public SandboxSscWriteResult SaveCheckpoint(string accountId, WorldId worldId, SandboxSscMode mode,
        string payload, long expectedRevision, DateTimeOffset now) =>
        SaveCore(accountId, worldId, mode, payload, expectedRevision, now, skipUnchanged: true);

    public SandboxSscWriteResult SaveOffline(string accountId, string payload, long expectedRevision, DateTimeOffset now) =>
        SaveCore(accountId, WorldId.Primary, SandboxSscMode.Inherit, payload, expectedRevision, now, skipUnchanged: false, offline: true);

    private SandboxSscWriteResult SaveCore(string accountId, WorldId worldId, SandboxSscMode mode,
        string payload, long expectedRevision, DateTimeOffset now, bool skipUnchanged, bool offline = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(payload);
        if (mode == SandboxSscMode.Disabled)
        {
            return new SandboxSscWriteResult(
                SandboxSscWriteStatus.Rejected,
                ErrorCode: "sandbox.ssc.disabled",
                Message: GetText("SSC is disabled for this world."));
        }

        if (!IsPayloadValid(payload))
        {
            return new SandboxSscWriteResult(
                SandboxSscWriteStatus.Rejected,
                ErrorCode: "sandbox.ssc.payload_too_large",
                Message: GetText($"SSC payload exceeds {MaximumPayloadBytes} bytes."));
        }

        WorldId scope = Scope(worldId, mode);
        if (skipUnchanged)
            return checkpoints.Submit(new(accountId, scope, payload, expectedRevision, now), CommitCheckpoints);
        return WithLockedState(now, state => offline && (expectedRevision <= 0 ||
                state.Leases.Any(lease => lease.ExpiresAt > now && string.Equals(lease.AccountId, accountId.Trim(), StringComparison.OrdinalIgnoreCase)))
                ? new SandboxSscWriteResult(SandboxSscWriteStatus.Rejected, ErrorCode: "sandbox.ssc.offline_unavailable")
                : ApplySave(state, accountId, scope, payload, expectedRevision, now, false),
            shouldWrite: result => result.IsSuccess);
    }

    private void CommitCheckpoints(List<SandboxSscCheckpointBatch.Request> batch) =>
        WithLockedState(batch[0].Now, state =>
        {
            checkpoints.Gather(batch);
            bool changed = false;
            foreach (var item in batch)
            {
                item.Result = ApplySave(state, item.Account, item.Scope, item.Payload, item.Revision, item.Now, true);
                changed |= item.Result.IsSuccess && item.Result.State?.Revision != item.Revision;
            }
            return changed;
        }, shouldWrite: changed => changed);

    private static SandboxSscWriteResult ApplySave(State state, string accountId, WorldId scope, string payload,
        long expectedRevision, DateTimeOffset now, bool skipUnchanged)
    {
        Entry? existing = FindState(state, accountId, scope);
        long current = existing?.Revision ?? 0;
        if (current != expectedRevision)
        {
            return new SandboxSscWriteResult(
                SandboxSscWriteStatus.Conflict,
                existing?.ToSnapshot(),
                "sandbox.ssc.revision_conflict",
                GetText($"Expected SSC revision {expectedRevision}, current revision is {current}."));
        }

        if (skipUnchanged && existing is not null && string.Equals(existing.Payload, payload, StringComparison.Ordinal))
            return new SandboxSscWriteResult(SandboxSscWriteStatus.Applied, existing.ToSnapshot());

        Entry next = WriteEntry(state, accountId, scope, payload, now);
        return new SandboxSscWriteResult(SandboxSscWriteStatus.Applied, next.ToSnapshot());
    }

    public SandboxSscTransferPreparation PrepareTransfer(
        string accountId,
        WorldId originWorldId,
        WorldId targetWorldId,
        SandboxSscMode originMode,
        SandboxSscMode targetMode,
        DateTimeOffset now,
        TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (originMode == SandboxSscMode.Disabled && targetMode == SandboxSscMode.Disabled)
        {
            return new SandboxSscTransferPreparation(true);
        }

        if (!Supports(originMode) || !Supports(targetMode) || lifetime <= TimeSpan.Zero)
        {
            return Reject("sandbox.ssc.unsupported", GetText("SSC policy is not supported."));
        }

        return WithLockedState(now, state =>
        {
            WorldId? originScope = originMode == SandboxSscMode.Disabled ? null : Scope(originWorldId, originMode);
            WorldId? targetScope = targetMode == SandboxSscMode.Disabled ? null : Scope(targetWorldId, targetMode);
            long originRevision = originScope is null ? 0 : FindState(state, accountId, originScope.Value)?.Revision ?? 0;
            long targetRevision = targetScope is null ? 0 : FindState(state, accountId, targetScope.Value)?.Revision ?? 0;

            var lease = new Lease
            {
                LeaseId = Guid.NewGuid(),
                AccountId = accountId.Trim(),
                OriginWorldId = originWorldId.Value,
                TargetWorldId = targetWorldId.Value,
                OriginMode = originMode,
                TargetMode = targetMode,
                ExpiresAt = now + lifetime,
                OriginRevision = originRevision,
                TargetRevision = targetRevision
            };
            state.Leases.Add(lease);
            return new SandboxSscTransferPreparation(true, lease.ToContract());
        });
    }

    public SandboxSscTransferPreparation StageTransferState(
        Guid leaseId,
        string accountId,
        string payload,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(payload);
        if (!IsPayloadValid(payload))
        {
            return Reject("sandbox.ssc.payload_too_large", GetText($"SSC payload exceeds {MaximumPayloadBytes} bytes."));
        }

        return WithLockedState(now, state =>
        {
            Lease? lease = FindLease(state, leaseId, accountId, now);
            if (lease is null || lease.CommittedTicketId.HasValue)
            {
                return Reject("sandbox.ssc.lease_missing", GetText("SSC transfer lease was not found or expired."));
            }

            if (lease.OriginMode != SandboxSscMode.Disabled)
            {
                WorldId originScope = Scope(new WorldId(lease.OriginWorldId), lease.OriginMode);
                Entry? current = FindState(state, accountId, originScope);
                long revision = current?.Revision ?? 0;
                if (revision != lease.OriginRevision)
                {
                    return Reject(
                        "sandbox.ssc.revision_conflict",
                        GetText($"Origin SSC revision changed from {lease.OriginRevision} to {revision} while transfer was being prepared."));
                }
            }

            lease.SourcePayload = payload;
            return new SandboxSscTransferPreparation(true, lease.ToContract());
        });
    }

    public SandboxSscTransferPreparation CommitTransfer(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now) =>
        CommitTransferCore(leaseId, accountId, receivingWorldId, now, null);

    public SandboxSscTransferPreparation CommitTransfer(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now, Guid admissionTicketId) =>
        CommitTransferCore(leaseId, accountId, receivingWorldId, now, admissionTicketId);

    private SandboxSscTransferPreparation CommitTransferCore(
        Guid leaseId,
        string accountId,
        WorldId receivingWorldId,
        DateTimeOffset now,
        Guid? admissionTicketId)
    {
        return WithLockedState(now, state =>
        {
            Lease? lease = FindLease(state, leaseId, accountId, now);
            if (lease is null)
            {
                return Reject("sandbox.ssc.lease_missing", GetText("SSC transfer lease was not found or expired."));
            }

            WorldId originScope = Scope(new WorldId(lease.OriginWorldId), lease.OriginMode);
            if (lease.CommittedTicketId.HasValue)
                return lease.CommittedTicketId == admissionTicketId && lease.ToContract().TargetWorldId == receivingWorldId
                    ? new SandboxSscTransferPreparation(true, lease.ToContract())
                    : Reject("sandbox.ssc.lease_missing", GetText("SSC transfer lease was not found or expired."));
            WorldId targetScope = Scope(receivingWorldId, lease.TargetMode);
            var origin = lease.OriginMode == SandboxSscMode.Disabled ? null : FindState(state, accountId, originScope)?.ToSnapshot();
            long? targetRevision = lease.TargetMode == SandboxSscMode.Disabled ? null : FindState(state, accountId, targetScope)?.Revision;
            var plan = SandboxSscTransferPlan.Evaluate(lease.ToContract(), lease.OriginRevision, lease.TargetRevision,
                lease.SourcePayload, receivingWorldId, origin, targetRevision);
            if (!plan.Result.Accepted) return plan.Result;
            if (plan.WriteTarget) WriteEntry(state, accountId, targetScope, lease.SourcePayload!, now);
            if (plan.WriteOrigin) WriteEntry(state, accountId, originScope, lease.SourcePayload!, now);
            if (admissionTicketId.HasValue)
            {
                lease.CommittedTicketId = admissionTicketId;
                lease.SourcePayload = null;
            }
            else state.Leases.Remove(lease);
            return new SandboxSscTransferPreparation(true, lease.ToContract());
        });
    }

    public int DeleteWorldState(WorldId worldId)
    {
        if (string.Equals(worldId.Value, WorldId.Primary.Value, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return WithLockedState(DateTimeOffset.UtcNow, state =>
        {
            int removed = state.Entries.RemoveAll(entry =>
                string.Equals(entry.ScopeWorldId, worldId.Value, StringComparison.OrdinalIgnoreCase));
            state.Leases.RemoveAll(lease =>
                string.Equals(lease.OriginWorldId, worldId.Value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(lease.TargetWorldId, worldId.Value, StringComparison.OrdinalIgnoreCase));
            return removed;
        });
    }

    private T WithLockedState<T>(DateTimeOffset now, Func<State, T> action, bool write = true, Func<T, bool>? shouldWrite = null)
    {
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream fileLock = AcquireFileLock();
            State state = Load(path);
            if (write) state.Leases.RemoveAll(lease => lease.ExpiresAt <= now);
            T result = action(state);
            if (write && (shouldWrite is null || shouldWrite(result))) SaveAtomic(state);
            return result;
        }
    }

    private FileStream AcquireFileLock()
    {
        IOException? last = null;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(5);
            }
        }

        throw new IOException(GetText("Sandbox SSC store is busy."), last);
    }

    private static Lease? FindLease(State state, Guid leaseId, string accountId, DateTimeOffset now) =>
        state.Leases.FirstOrDefault(candidate =>
            candidate.LeaseId == leaseId &&
            candidate.ExpiresAt > now &&
            string.Equals(candidate.AccountId, accountId, StringComparison.OrdinalIgnoreCase));

    private static WorldId Scope(WorldId worldId, SandboxSscMode mode) => SandboxSscTransferPlan.Scope(worldId, mode);

    private static Entry? FindState(State state, string accountId, WorldId scope) => state.Entries.FirstOrDefault(entry =>
        string.Equals(entry.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.ScopeWorldId, scope.Value, StringComparison.OrdinalIgnoreCase));

    private static Entry WriteEntry(State state, string accountId, WorldId scope, string payload, DateTimeOffset now)
    {
        long revision = checked(state.Sequence + 1);
        state.Sequence = revision;
        var entry = new Entry(accountId.Trim(), scope.Value, revision, payload, now);
        int index = state.Entries.FindIndex(candidate =>
            string.Equals(candidate.AccountId, entry.AccountId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.ScopeWorldId, entry.ScopeWorldId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            state.Entries.Add(entry);
        }
        else
        {
            state.Entries[index] = entry;
        }

        return entry;
    }

    private static bool IsPayloadValid(string payload) => Encoding.UTF8.GetByteCount(payload) <= MaximumPayloadBytes;

    private static State Load(string path, bool requireExisting = false)
    {
        if (!File.Exists(path))
        {
            if (requireExisting) throw new FileNotFoundException(GetText("SSC store does not exist."), path);
            return new State();
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonSerializer.Deserialize<State>(stream, JsonOptions)
                ?? throw new InvalidDataException(GetText($"SSC store '{path}' is empty."));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(GetText($"Sandbox SSC store '{path}' is invalid: {ex.Message}"), ex);
        }
    }

    private void SaveAtomic(State state)
    {
        string temporary = path + $".tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static SandboxSscTransferPreparation Reject(string code, string message) =>
        new(false, ErrorCode: code, Message: message);

    public sealed class State
    {
        public long Sequence { get; set; }
        public List<Entry> Entries { get; init; } = [];
        public List<Lease> Leases { get; init; } = [];
    }

    public sealed record Entry(
        string AccountId,
        string ScopeWorldId,
        long Revision,
        string Payload,
        DateTimeOffset UpdatedAt)
    {
        public SandboxSscStateSnapshot ToSnapshot() =>
            new(AccountId, new WorldId(ScopeWorldId), Revision, Payload, UpdatedAt);
    }

    public sealed class Lease
    {
        public Guid LeaseId { get; init; }
        public string AccountId { get; init; } = string.Empty;
        public string OriginWorldId { get; init; } = string.Empty;
        public string TargetWorldId { get; init; } = string.Empty;
        public SandboxSscMode OriginMode { get; init; }
        public SandboxSscMode TargetMode { get; init; }
        public DateTimeOffset ExpiresAt { get; init; }
        public long OriginRevision { get; set; }
        public long TargetRevision { get; set; }
        public Guid? CommittedTicketId { get; set; }
        public string? SourcePayload { get; set; }

        public SandboxSscTransferLease ToContract() => new(
            LeaseId,
            AccountId,
            new WorldId(OriginWorldId),
            new WorldId(TargetWorldId),
            OriginMode,
            TargetMode,
            ExpiresAt);
    }
}
