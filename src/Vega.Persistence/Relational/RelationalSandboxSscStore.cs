using static Vega.Contracts.Localization.VegaText;
using System.Data.Common;
using System.Data;
using MySqlConnector;
using Npgsql;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Persistence.Relational;

internal sealed class RelationalSandboxSscStore(Func<DbConnection> open, Action ensureReady, bool sqlite) : ISandboxSscAdmissionStore
{
    private readonly SandboxSscCheckpointBatch checkpoints = new();
    private readonly object sqliteWriter = new();
    private long nextPrune;
    private const int MaximumPayloadBytes = 1024 * 1024;
    private sealed record StoredLease(SandboxSscTransferLease Lease, long OriginRevision, long TargetRevision, Guid? CommittedTicketId = null);

    internal static IEnumerable<string> Schema(bool mysql)
    {
        string text = mysql ? "MEDIUMTEXT CHARACTER SET utf8mb4" : "TEXT";
        string engine = mysql ? " ENGINE=InnoDB" : "";
        yield return $"""
            CREATE TABLE IF NOT EXISTS vega_ssc_characters (
                world_key CHAR(64) NOT NULL, account_key CHAR(64) NOT NULL,
                world_id {text} NOT NULL, account_id {text} NOT NULL, revision BIGINT NOT NULL,
                payload {text} NOT NULL, updated_ticks BIGINT NOT NULL,
                PRIMARY KEY (world_key, account_key)
            ){engine};
            """;
        string indexes = mysql ? ", INDEX ix_ssc_expires (expires_ticks), INDEX ix_ssc_origin (origin_key), INDEX ix_ssc_target (target_key)" : "";
        yield return $"""
            CREATE TABLE IF NOT EXISTS vega_ssc_leases (
                lease_id CHAR(36) PRIMARY KEY, account_key CHAR(64) NOT NULL,
                origin_key CHAR(64) NOT NULL, target_key CHAR(64) NOT NULL, expires_ticks BIGINT NOT NULL,
                lease_json {text} NOT NULL, staged {text} NULL {indexes}
            ){engine};
            """;
        if (!mysql)
        {
            yield return "CREATE INDEX IF NOT EXISTS ix_ssc_expires ON vega_ssc_leases (expires_ticks);";
            yield return "CREATE INDEX IF NOT EXISTS ix_ssc_origin ON vega_ssc_leases (origin_key);";
            yield return "CREATE INDEX IF NOT EXISTS ix_ssc_target ON vega_ssc_leases (target_key);";
        }
    }

    // Fixed keys preserve ordinal case-insensitive lookup across the three database collations.
    private static string Key(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));
    public bool Supports(SandboxSscMode mode) => Enum.IsDefined(mode);

    public SandboxSscStateSnapshot? Read(string accountId, WorldId worldId, SandboxSscMode mode)
    {
        if (mode == SandboxSscMode.Disabled) return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ensureReady();
        try
        {
            using var connection = open();
            return Read(connection, null, accountId, SandboxSscTransferPlan.Scope(worldId, mode));
        }
        catch (DbException ex) { throw new IOException(GetText("SSC persistence is unavailable."), ex); }
    }

    private static SandboxSscStateSnapshot? Read(DbConnection connection, DbTransaction? transaction, string account, WorldId world)
    {
        using var command = Command(connection, transaction, """
            SELECT account_id, world_id, revision, payload, updated_ticks FROM vega_ssc_characters
            WHERE world_key=@world AND account_key=@account
            """, ("@world", Key(world.Value)), ("@account", Key(account)));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), new(reader.GetString(1)), reader.GetInt64(2), reader.GetString(3),
            new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero)) : null;
    }

    private static long? ReadRevision(DbTransaction tx, string account, WorldId scope)
    {
        using var command = Command(tx.Connection!, tx, "SELECT revision FROM vega_ssc_characters WHERE world_key=@world AND account_key=@account",
            ("@world", Key(scope.Value)), ("@account", Key(account)));
        return command.ExecuteScalar() is { } revision ? Convert.ToInt64(revision, CultureInfo.InvariantCulture) : null;
    }

    public SandboxSscWriteResult Save(string accountId, WorldId worldId, SandboxSscMode mode, string payload, long expectedRevision, DateTimeOffset now) =>
        SaveCore(accountId, worldId, mode, payload, expectedRevision, now, false);

    public SandboxSscWriteResult SaveCheckpoint(string accountId, WorldId worldId, SandboxSscMode mode, string payload, long expectedRevision, DateTimeOffset now) =>
        SaveCore(accountId, worldId, mode, payload, expectedRevision, now, true);

    public SandboxSscWriteResult SaveOffline(string accountId, string payload, long expectedRevision, DateTimeOffset now) =>
        SaveCore(accountId, WorldId.Primary, SandboxSscMode.Inherit, payload, expectedRevision, now, checkpoint: false, offline: true);

    private SandboxSscWriteResult SaveCore(string account, WorldId world, SandboxSscMode mode, string payload, long expected, DateTimeOffset now,
        bool checkpoint, bool offline = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentNullException.ThrowIfNull(payload);
        if (mode == SandboxSscMode.Disabled) return new(SandboxSscWriteStatus.Rejected, ErrorCode: "sandbox.ssc.disabled", Message: GetText("SSC is disabled for this world."));
        if (Encoding.UTF8.GetByteCount(payload) > MaximumPayloadBytes) return new(SandboxSscWriteStatus.Rejected, ErrorCode: "sandbox.ssc.payload_too_large",
            Message: GetText($"SSC payload exceeds {MaximumPayloadBytes} bytes."));
        var scope = SandboxSscTransferPlan.Scope(world, mode);
        if (checkpoint)
            return checkpoints.Submit(new(account, scope, payload, expected, now), CommitCheckpoints);
        return Write(tx =>
        {
            if (offline)
            {
                using var handoff = Command(tx.Connection!, tx,
                    "SELECT 1 FROM vega_ssc_leases WHERE account_key = @account AND expires_ticks > @now LIMIT 1",
                    ("@account", Key(account)), ("@now", now.UtcTicks));
                if (expected <= 0 || handoff.ExecuteScalar() is not null)
                    return new SandboxSscWriteResult(SandboxSscWriteStatus.Rejected, ErrorCode: "sandbox.ssc.offline_unavailable");
            }
            return ApplySave(tx, account, scope, payload, expected, now, checkpoint);
        });
    }

    private void CommitCheckpoints(List<SandboxSscCheckpointBatch.Request> batch)
    {
        // Verify unchanged inventories against live revisions in one read, outside the writer lock.
        // A reconnect or an external edit must never reuse a session-local "unchanged" result.
        ensureReady();
        checkpoints.Gather(batch);
        try
        {
            using var connection = open();
            checkpoints.Gather(batch);
            VerifyUnchanged(connection, batch);
        }
        catch (DbException ex) { throw new IOException(GetText("SSC persistence is unavailable."), ex); }

        // Keep the changed subset stable across transaction retries, including same-character FIFO.
        var ordered = batch.Where(item => item.Result is null)
            .OrderBy(item => item.Scope.Value, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Account, StringComparer.OrdinalIgnoreCase).ToArray();
        if (ordered.Length == 0) return;
        Write(tx =>
        {
            foreach (var item in ordered)
                item.Result = ApplySave(tx, item.Account, item.Scope, item.Payload, item.Revision, item.Now, true);
            return true;
        });
    }

    private static void VerifyUnchanged(DbConnection connection, List<SandboxSscCheckpointBatch.Request> batch)
    {
        var requests = new Dictionary<(string, string), SandboxSscCheckpointBatch.Request?>();
        using var query = connection.CreateCommand();
        var filters = new List<string>(batch.Count);
        foreach (var item in batch)
        {
            var key = (World: Key(item.Scope.Value), Account: Key(item.Account));
            if (!requests.TryAdd(key, item))
            {
                // An earlier save can change the revision seen by the next. Process both in order.
                requests[key] = null;
                continue;
            }
            int i = filters.Count;
            query.AddParameter($"@world{i}", key.World);
            query.AddParameter($"@account{i}", key.Account);
            filters.Add($"(world_key=@world{i} AND account_key=@account{i})");
        }
        query.CommandText = "SELECT world_key, account_key, revision, payload, updated_ticks, account_id, world_id " +
            "FROM vega_ssc_characters WHERE " + string.Join(" OR ", filters);
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var item = requests[(reader.GetString(0), reader.GetString(1))];
            if (item is null || item.Revision != reader.GetInt64(2) || item.Payload != reader.GetString(3)) continue;
            item.Result = new(SandboxSscWriteStatus.Applied, new(reader.GetString(5), new(reader.GetString(6)),
                item.Revision, item.Payload, new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero)));
        }
    }

    private static SandboxSscWriteResult ApplySave(DbTransaction tx, string account, WorldId scope, string payload, long expected,
        DateTimeOffset now, bool checkpoint)
    {
        var existing = Read(tx.Connection!, tx, account, scope);
        long current = existing?.Revision ?? 0;
        if (current != expected) return new(SandboxSscWriteStatus.Conflict, existing, "sandbox.ssc.revision_conflict",
            GetText($"Expected SSC revision {expected}, current revision is {current}."));
        if (checkpoint && existing?.Payload == payload) return new(SandboxSscWriteStatus.Applied, existing);
        return new(SandboxSscWriteStatus.Applied, Put(tx, account, scope, payload, now, existing?.Revision));
    }

    public SandboxSscTransferPreparation PrepareTransfer(string accountId, WorldId originWorldId, WorldId targetWorldId,
        SandboxSscMode originMode, SandboxSscMode targetMode, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (originMode == SandboxSscMode.Disabled && targetMode == SandboxSscMode.Disabled) return new(true);
        if (!Supports(originMode) || !Supports(targetMode) || lifetime <= TimeSpan.Zero)
            return new(false, ErrorCode: "sandbox.ssc.unsupported", Message: GetText("SSC policy is not supported."));
        PruneExpiredLeases(now);
        return Write<SandboxSscTransferPreparation>(tx =>
        {
            var lease = new SandboxSscTransferLease(Guid.NewGuid(), accountId.Trim(), originWorldId, targetWorldId, originMode, targetMode, now + lifetime);
            long Revision(WorldId world, SandboxSscMode mode) => mode == SandboxSscMode.Disabled ? 0 :
                ReadRevision(tx, accountId, SandboxSscTransferPlan.Scope(world, mode)) ?? 0;
            var stored = new StoredLease(lease, Revision(originWorldId, originMode), Revision(targetWorldId, targetMode));
            using var insert = Command(tx.Connection!, tx, """
                INSERT INTO vega_ssc_leases (lease_id, account_key, origin_key, target_key, expires_ticks, lease_json)
                VALUES (@id,@account,@origin,@target,@expires,@json)
                """, ("@id", lease.LeaseId.ToString("D")), ("@account", Key(accountId)), ("@origin", Key(originWorldId.Value)),
                ("@target", Key(targetWorldId.Value)), ("@expires", lease.ExpiresAt.UtcTicks), ("@json", JsonSerializer.Serialize(stored)));
            insert.ExecuteNonQuery();
            return new(true, lease);
        });
    }

    private void PruneExpiredLeases(DateTimeOffset now)
    {
        // Expired leases are already rejected by reads. Prune at most once per
        // minute in a separate transaction, not on every player's transfer.
        long at = Environment.TickCount64;
        long scheduled = Volatile.Read(ref nextPrune);
        if (at < scheduled || Interlocked.CompareExchange(ref nextPrune, at + 60_000, scheduled) != scheduled) return;
        Write(tx =>
        {
            using var cleanup = Command(tx.Connection!, tx, "DELETE FROM vega_ssc_leases WHERE expires_ticks <= @now", ("@now", now.UtcTicks));
            cleanup.ExecuteNonQuery();
            return true;
        });
    }

    public SandboxSscTransferPreparation StageTransferState(Guid leaseId, string accountId, string payload, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(payload);
        if (Encoding.UTF8.GetByteCount(payload) > MaximumPayloadBytes) return new(false, ErrorCode: "sandbox.ssc.payload_too_large",
            Message: GetText($"SSC payload exceeds {MaximumPayloadBytes} bytes."));
        return Write<SandboxSscTransferPreparation>(tx =>
        {
            var stored = FindLease(tx, leaseId, accountId, now, out _);
            if (stored is null || stored.CommittedTicketId.HasValue) return MissingLease();
            var lease = stored.Lease;
            if (lease.OriginMode != SandboxSscMode.Disabled)
            {
                var scope = SandboxSscTransferPlan.Scope(lease.OriginWorldId, lease.OriginMode);
                long current = ReadRevision(tx, accountId, scope) ?? 0;
                if (current != stored.OriginRevision) return new(false, ErrorCode: "sandbox.ssc.revision_conflict",
                    Message: GetText($"Origin SSC revision changed from {stored.OriginRevision} to {current} while transfer was being prepared."));
            }
            using var command = Command(tx.Connection!, tx, "UPDATE vega_ssc_leases SET staged=@payload WHERE lease_id=@id",
                ("@payload", payload), ("@id", leaseId.ToString("D")));
            command.ExecuteNonQuery();
            return new(true, lease);
        });
    }

    public SandboxSscTransferPreparation CommitTransfer(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now) =>
        CommitTransferCore(leaseId, accountId, receivingWorldId, now, null);

    public SandboxSscTransferPreparation CommitTransfer(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now, Guid admissionTicketId) =>
        CommitTransferCore(leaseId, accountId, receivingWorldId, now, admissionTicketId);

    private SandboxSscTransferPreparation CommitTransferCore(Guid leaseId, string accountId, WorldId receivingWorldId, DateTimeOffset now, Guid? admissionTicketId) =>
        Write(tx =>
        {
            var stored = FindLease(tx, leaseId, accountId, now, out string? staged);
            if (stored is null) return MissingLease();
            var lease = stored.Lease;
            if (stored.CommittedTicketId.HasValue)
                return stored.CommittedTicketId == admissionTicketId && string.Equals(lease.TargetWorldId.Value, receivingWorldId.Value, StringComparison.OrdinalIgnoreCase)
                    ? new SandboxSscTransferPreparation(true, lease) : MissingLease();
            var originScope = SandboxSscTransferPlan.Scope(lease.OriginWorldId, lease.OriginMode);
            var targetScope = SandboxSscTransferPlan.Scope(receivingWorldId, lease.TargetMode);
            var origin = lease.OriginMode == SandboxSscMode.Disabled ? null : Read(tx.Connection!, tx, accountId, originScope);
            long? targetRevision = lease.TargetMode == SandboxSscMode.Disabled ? null : ReadRevision(tx, accountId, targetScope);
            var plan = SandboxSscTransferPlan.Evaluate(lease, stored.OriginRevision, stored.TargetRevision, staged, receivingWorldId, origin, targetRevision);
            if (!plan.Result.Accepted) return plan.Result;
            int scopeOrder = StringComparer.OrdinalIgnoreCase.Compare(originScope.Value, targetScope.Value);
            bool writeOrigin = plan.WriteOrigin && !(plan.WriteTarget && scopeOrder == 0);
            if (writeOrigin && scopeOrder < 0) Put(tx, accountId, originScope, staged!, now, origin?.Revision);
            if (plan.WriteTarget) Put(tx, accountId, targetScope, staged!, now, targetRevision);
            if (writeOrigin && scopeOrder >= 0) Put(tx, accountId, originScope, staged!, now, origin?.Revision);
            using var command = admissionTicketId.HasValue
                ? Command(tx.Connection!, tx, "UPDATE vega_ssc_leases SET lease_json=@json, staged=NULL WHERE lease_id=@id",
                    ("@json", JsonSerializer.Serialize(stored with { CommittedTicketId = admissionTicketId })), ("@id", leaseId.ToString("D")))
                : Command(tx.Connection!, tx, "DELETE FROM vega_ssc_leases WHERE lease_id=@id", ("@id", leaseId.ToString("D")));
            command.ExecuteNonQuery();
            return plan.Result;
        });

    private static StoredLease? FindLease(DbTransaction tx, Guid leaseId, string account, DateTimeOffset now, out string? staged)
    {
        using var command = Command(tx.Connection!, tx, "SELECT lease_json, staged FROM vega_ssc_leases WHERE lease_id=@id AND account_key=@account AND expires_ticks>@now",
            ("@id", leaseId.ToString("D")), ("@account", Key(account)), ("@now", now.UtcTicks));
        using var reader = command.ExecuteReader();
        staged = null;
        if (!reader.Read()) return null;
        if (!reader.IsDBNull(1)) staged = reader.GetString(1);
        return JsonSerializer.Deserialize<StoredLease>(reader.GetString(0)) ?? throw new InvalidDataException(GetText("SSC store metadata is invalid."));
    }

    private static SandboxSscTransferPreparation MissingLease() =>
        new(false, ErrorCode: "sandbox.ssc.lease_missing", Message: GetText("SSC transfer lease was not found or expired."));

    public int DeleteWorldState(WorldId worldId)
    {
        if (string.Equals(worldId.Value, WorldId.Primary.Value, StringComparison.OrdinalIgnoreCase)) return 0;
        return Write(tx =>
        {
            string key = Key(worldId.Value);
            using var leases = Command(tx.Connection!, tx, "DELETE FROM vega_ssc_leases WHERE origin_key=@world OR target_key=@world", ("@world", key));
            leases.ExecuteNonQuery();
            using var entries = Command(tx.Connection!, tx, "DELETE FROM vega_ssc_characters WHERE world_key=@world", ("@world", key));
            return entries.ExecuteNonQuery();
        });
    }

    internal (int Imported, int AlreadyPresent) ImportPrimary(IReadOnlyDictionary<string, string> payloads, DateTimeOffset now) =>
        Write(tx =>
        {
            using var leases = Command(tx.Connection!, tx, "SELECT COUNT(*) FROM vega_ssc_leases WHERE expires_ticks>@now", ("@now", now.UtcTicks));
            if (Convert.ToInt64(leases.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                throw new InvalidDataException(GetText("Active SSC transfers exist. Stop all worlds and wait for the leases to expire before migrating."));
            int imported = 0;
            foreach (var (account, payload) in payloads)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(account);
                if (account != account.Trim() || Encoding.UTF8.GetByteCount(payload) > MaximumPayloadBytes)
                    throw new InvalidDataException(GetText("SSC store contains invalid or duplicate character entries."));
                var current = Read(tx.Connection!, tx, account, WorldId.Primary);
                if (current?.Payload == payload) continue;
                if (current is not null) throw new InvalidDataException(GetText("Primary SSC stores contain conflicting character data. Neither store was modified."));
                Put(tx, account, WorldId.Primary, payload, now, null);
                imported++;
            }
            return (imported, payloads.Count - imported);
        });

    internal void ImportLegacy(long sequence, IReadOnlyList<SandboxSscStateSnapshot> entries) =>
        Write(tx =>
        {
            if (sequence < 0 || entries.Any(entry => entry.Revision <= 0 || entry.Revision > sequence))
                throw new InvalidDataException(GetText("SSC store metadata is invalid."));
            using var leases = Command(tx.Connection!, tx, "SELECT COUNT(*) FROM vega_ssc_leases");
            using var count = Command(tx.Connection!, tx, "SELECT COUNT(*) FROM vega_ssc_characters");
            long rows = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (Convert.ToInt64(leases.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                throw new InvalidDataException(GetText("The destination SSC database already contains transfer leases."));
            if (rows != 0)
            {
                // A retry after SQL commit but before the source was archived must be safe.
                if (rows == entries.Count && entries.All(entry =>
                    Read(tx.Connection!, tx, entry.AccountId, entry.ScopeWorldId) == entry)) return false;
                throw new InvalidDataException(GetText("The destination SSC database already contains different character data."));
            }
            foreach (var entry in entries)
                StoreEntry(tx, entry.AccountId, entry.ScopeWorldId, entry.Payload, entry.UpdatedAt, null, entry.Revision);
            return true;
        });

    private static SandboxSscStateSnapshot Put(DbTransaction tx, string account, WorldId scope, string payload, DateTimeOffset now, long? previous)
    {
        // Start each recreated row at an independent random 62-bit generation.
        // Within that generation revisions increase monotonically. This prevents
        // stale CAS receipts after physical world deletion without a global clock.
        long revision;
        if (previous.HasValue) revision = checked(previous.Value + 1);
        else
        {
            Span<byte> bytes = stackalloc byte[8];
            RandomNumberGenerator.Fill(bytes);
            revision = (BitConverter.ToInt64(bytes) & (long.MaxValue >> 1)) + 1;
        }
        return StoreEntry(tx, account, scope, payload, now, previous, revision);
    }

    private static SandboxSscStateSnapshot StoreEntry(DbTransaction tx, string account, WorldId scope, string payload, DateTimeOffset now,
        long? previous, long revision)
    {
        using var command = Command(tx.Connection!, tx, previous.HasValue
            ? "UPDATE vega_ssc_characters SET revision=@revision, payload=@payload, updated_ticks=@now, account_id=@accountId, world_id=@worldId WHERE world_key=@world AND account_key=@account AND revision=@previous"
            : "INSERT INTO vega_ssc_characters (world_key,account_key,world_id,account_id,revision,payload,updated_ticks) VALUES (@world,@account,@worldId,@accountId,@revision,@payload,@now)",
            ("@world", Key(scope.Value)), ("@account", Key(account)), ("@accountId", account.Trim()), ("@worldId", scope.Value),
            ("@revision", revision), ("@payload", payload), ("@now", now.UtcTicks));
        if (previous.HasValue) command.AddParameter("@previous", previous.Value);
        if (command.ExecuteNonQuery() != 1) throw new RetrySscTransactionException();
        return new(account.Trim(), scope, revision, payload, now);
    }

    private sealed class RetrySscTransactionException : Exception;

    private T Write<T>(Func<DbTransaction, T> mutate)
    {
        ensureReady();
        try
        {
            if (sqlite)
            {
                // Avoid sending several local worker threads into SQLite's busy-handler sleep for the same write lock.
                lock (sqliteWriter) return Transaction(mutate);
            }
            // PostgreSQL and MySQL protect the exact transaction read set, including
            // absent rows and the transfer receipt. Retry only definite serialization
            // failures/deadlocks or conflicting inserts; never retry unknown commit errors.
            for (int attempt = 0; ; attempt++)
            {
                try { return Transaction(mutate); }
                catch (Exception ex) when (attempt < 4 && Retryable(ex))
                {
                    Thread.Sleep(2 << attempt);
                }
            }
        }
        catch (RetrySscTransactionException ex) { throw new IOException(GetText("SSC persistence is unavailable."), ex); }
        catch (DbException ex) { throw new IOException(GetText("SSC persistence is unavailable."), ex); }
    }

    private static bool Retryable(Exception ex) => ex is RetrySscTransactionException ||
        ex is PostgresException { SqlState: "40001" or "40P01" or "23505" } ||
        ex is MySqlException { Number: 1213 or 1205 or 1062 };

    private T Transaction<T>(Func<DbTransaction, T> mutate)
    {
        using DbConnection connection = open();
        // SQLite retains its immediate write lock. External engines use serializable
        // transactions rather than serializing unrelated accounts on a single row.
        using DbTransaction transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        var result = mutate(transaction);
        transaction.Commit();
        return result;
    }

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.AddParameter(name, value);
        return command;
    }
}
