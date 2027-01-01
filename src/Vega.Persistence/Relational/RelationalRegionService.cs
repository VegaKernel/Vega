using static Vega.Contracts.Localization.VegaText;
using System.Collections.Frozen;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Data;
using Microsoft.Data.Sqlite;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;

namespace Vega.Persistence.Relational;

internal sealed class RelationalRegionService(
    Func<DbConnection> open,
    Func<CancellationToken, ValueTask<DbConnection>> openAsync,
    Action ensureReady) : IRegionService, IRegionChangeObservations
{
    private readonly SemaphoreSlim mutations = new(1, 1);
    private readonly object cacheSync = new();
    private sealed record CachedRegions(IReadOnlyList<RegionSnapshot> Regions, long LoadedAt, long Generation)
    {
        internal bool IsUsable(bool background) => LoadedAt >= 0 &&
            Environment.TickCount64 - LoadedAt < (background ? SnapshotTiming.MaximumAgeMs : 1000);
    }
    private readonly Dictionary<WorldId, CachedRegions> regionCache = [];
    private readonly HashSet<WorldId> refreshWorlds = [];
    private bool backgroundRefresh;
    private RegionRefresh? refreshWorker;
    public event Action<RegionChangedEvent>? Changed;

    public IReadOnlyList<RegionSnapshot> SnapshotRegions() => SnapshotRegions(WorldId.Primary);

    public RegionSnapshot? FindTopRegion(int tileX, int tileY) => FindTopRegion(WorldId.Primary, tileX, tileY);

    public IReadOnlyList<RegionSnapshot> SnapshotRegions(WorldId worldId)
    {
        ValidateWorld(worldId);
        ensureReady();
        lock (cacheSync)
        {
            var cached = GetEntryLocked(worldId);
            if (cached.IsUsable(backgroundRefresh)) return cached.Regions;
        }
        // Explicit administrative reads may refresh; gameplay uses TrySnapshotRegions.
        RefreshWorld(worldId);
        lock (cacheSync) return GetEntryLocked(worldId).Regions;
    }

    public bool TrySnapshotRegions(WorldId worldId, out IReadOnlyList<RegionSnapshot> snapshot)
    {
        ValidateWorld(worldId);
        lock (cacheSync)
        {
            if (backgroundRefresh)
            {
                if (refreshWorlds.Add(worldId)) refreshWorker?.Wake();
                var cached = GetEntryLocked(worldId);
                snapshot = cached.Regions;
                return cached.IsUsable(true);
            }
        }
        snapshot = SnapshotRegions(worldId);
        return true;
    }

    public RegionSnapshot? FindTopRegion(WorldId worldId, int tileX, int tileY) =>
        RegionSnapshot.TopAt(SnapshotRegions(worldId), tileX, tileY);

    private CachedRegions GetEntryLocked(WorldId worldId)
    {
        if (!regionCache.TryGetValue(worldId, out var cached))
            regionCache.Add(worldId, cached = new([], -1, 0));
        return cached;
    }

    private void RefreshWorld(WorldId worldId)
    {
        long generation;
        lock (cacheSync) generation = GetEntryLocked(worldId).Generation;
        long observed = Environment.TickCount64;
        using DbConnection connection = open();
        using DbTransaction transaction = connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true)
            : connection.BeginTransaction(IsolationLevel.RepeatableRead);
        var regions = ReadRegions(connection, transaction, worldId);
        transaction.Commit();
        lock (cacheSync)
        {
            var current = GetEntryLocked(worldId);
            // An observation started before a local commit cannot overwrite that commit.
            if (current.Generation == generation && current.LoadedAt <= observed)
                regionCache[worldId] = new(current.LoadedAt >= 0 && SameRevisions(current.Regions, regions) ? current.Regions : regions, observed, generation);
        }
    }

    private static bool SameRevisions(IReadOnlyList<RegionSnapshot> left, IReadOnlyList<RegionSnapshot> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (left[i].Id != right[i].Id || left[i].Revision != right[i].Revision) return false;
        return true;
    }

    internal bool RefreshRequestedWorlds()
    {
        bool success = true;
        WorldId[] worlds;
        lock (cacheSync) worlds = refreshWorlds.ToArray();
        foreach (var world in worlds)
            try { RefreshWorld(world); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                success = false;
                System.Diagnostics.Trace.TraceWarning(ServerText("Region snapshot refresh failed: {0}"), ex.Message);
            }
        return success;
    }

    internal IDisposable StartBackgroundRefresh(WorldId worldId, Func<bool> ready, int period = SnapshotTiming.ReconcileMs)
    {
        ValidateWorld(worldId);
        lock (cacheSync)
        {
            if (backgroundRefresh) throw new InvalidOperationException("Region refresh already started.");
            GetEntryLocked(worldId);
            refreshWorlds.Add(worldId);
            backgroundRefresh = true;
            return refreshWorker = new RegionRefresh(this, ready, period);
        }
    }

    internal void RequestRefresh()
    {
        lock (cacheSync)
        {
            foreach (var world in regionCache.Keys.ToArray())
            {
                var current = GetEntryLocked(world);
                regionCache[world] = current with { LoadedAt = -1, Generation = current.Generation + 1 };
            }
            refreshWorker?.Wake();
        }
    }

    private sealed class RegionRefresh : IDisposable
    {
        private readonly RelationalRegionService owner;
        private readonly CancellationTokenSource stopping = new();
        private readonly Task worker;
        private readonly SemaphoreSlim wake = new(0, 1);
        internal RegionRefresh(RelationalRegionService owner, Func<bool> ready, int period)
        {
            this.owner = owner;
            worker = Task.Run(async () =>
            {
                int retry = 0;
                do
                {
                    bool success = ready() && owner.RefreshRequestedWorlds();
                    int delay = SnapshotTiming.NextDelay(ref retry, success, period);
                    await wake.WaitAsync(delay, stopping.Token).ConfigureAwait(false);
                } while (!stopping.IsCancellationRequested);
            });
        }
        internal void Wake()
        {
            if (wake.CurrentCount == 0) wake.Release();
        }
        public void Dispose()
        {
            stopping.Cancel();
            try { worker.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally
            {
                lock (owner.cacheSync)
                {
                    owner.backgroundRefresh = false;
                    owner.refreshWorker = null;
                    owner.refreshWorlds.Clear();
                }
                wake.Dispose();
                stopping.Dispose();
            }
        }
    }

    public ValueTask<RegionMutationResult> CreateAsync(WorldId worldId, string name, int x, int y, int width, int height,
        int priority, string? owner, string actor, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(worldId, name, x, y, width, height, priority, owner, actor, false, cancellationToken);

    public ValueTask<RegionMutationResult> CreateExclusiveAsync(WorldId worldId, string name, int x, int y, int width, int height,
        int priority, string? owner, string actor, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(worldId, name, x, y, width, height, priority, owner, actor, true, cancellationToken);

    private static async ValueTask<bool> HasOverlapAsync(DbConnection connection, DbTransaction transaction, WorldId world,
        int x, int y, int width, int height, int exceptId, CancellationToken token)
    {
        await using var command = CreateCommand(connection, transaction, """
            SELECT 1 FROM vega_regions
            WHERE world_id = @world AND id <> @except
              AND x < @right AND x + width > @left AND y < @bottom AND y + height > @top
            LIMIT 1;
            """);
        command.AddParameter("@world", world.Value);
        command.AddParameter("@except", exceptId);
        command.AddParameter("@left", x);
        command.AddParameter("@top", y);
        command.AddParameter("@right", checked(x + width));
        command.AddParameter("@bottom", checked(y + height));
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;
    }

    private async ValueTask<RegionMutationResult> CreateCoreAsync(
        WorldId worldId,
        string name,
        int x,
        int y,
        int width,
        int height,
        int priority,
        string? owner,
        string actor,
        bool exclusive,
        CancellationToken cancellationToken = default)
    {
        ValidateWorld(worldId);
        string normalizedName = Normalize(name, nameof(name));
        ValidateBounds(x, y, width, height);
        string? normalizedOwner = string.IsNullOrWhiteSpace(owner) ? null : Normalize(owner, nameof(owner));
        ValidateActor(actor);
        ensureReady();
        await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        RegionChangedEvent? committed = null;
        try
        {
            await using DbConnection connection = await openAsync(cancellationToken).ConfigureAwait(false);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(
                exclusive ? IsolationLevel.Serializable : IsolationLevel.Unspecified, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (FindRegion(connection, transaction, worldId, normalizedName) is not null)
                {
                    return new RegionMutationResult(false, "region.exists");
                }

                if (exclusive && await HasOverlapAsync(connection, transaction, worldId, x, y, width, height, -1, cancellationToken).ConfigureAwait(false))
                    return new RegionMutationResult(false, "region.overlap");

                int id = await AllocateIdAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                await using (DbCommand command = CreateCommand(connection, transaction,
                    "INSERT INTO vega_regions " +
                    "(id, world_id, name, x, y, width, height, priority, owner, revision) " +
                    "VALUES (@id, @world, @name, @x, @y, @width, @height, @priority, @owner, 1);"))
                {
                    command.AddParameter("@id", id);
                    command.AddParameter("@world", worldId.Value);
                    command.AddParameter("@name", normalizedName);
                    command.AddParameter("@x", x);
                    command.AddParameter("@y", y);
                    command.AddParameter("@width", width);
                    command.AddParameter("@height", height);
                    command.AddParameter("@priority", priority);
                    command.AddParameter("@owner", normalizedOwner);
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                RegionSnapshot after = new(id, normalizedName, x, y, width, height, normalizedOwner)
                {
                    WorldId = worldId,
                    Priority = priority,
                    Revision = 1
                };
                await WriteAuditAsync(connection, transaction, actor, "region.create", Target(worldId, normalizedName),
                        0, 1, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                ApplyCommitted(worldId, null, after);
                committed = new(worldId, RegionChangeKind.Created, null, after) { Actor = actor };
                return new RegionMutationResult(true, "region.created", After: after);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (DbException ex) when (exclusive && ex.SqlState is "40001" or "40P01")
        {
            // A concurrent serializable writer won. Do not approve the stale request.
            return new(false, "region.revision-conflict");
        }
        finally
        {
            mutations.Release();
            if (committed is { } change) NotifyChanged(change);
        }
    }

    public ValueTask<RegionMutationResult> DeleteAsync(
        WorldId worldId,
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) =>
        DeleteCoreAsync(worldId, name, expectedRevision, actor, cancellationToken);

    public ValueTask<RegionMutationResult> DeleteAsync(RegionSnapshot expected, string actor, CancellationToken cancellationToken = default) =>
        DeleteCoreAsync(expected.WorldId, expected.Name, expected.Revision, actor, cancellationToken, expected.Id);

    private ValueTask<RegionMutationResult> DeleteCoreAsync(WorldId worldId, string name, long expectedRevision,
        string actor, CancellationToken cancellationToken, int? expectedId = null) =>
        MutateAsync(
            worldId,
            name,
            expectedRevision,
            actor,
            "region.delete",
            static (connection, transaction, before, cancellationToken) =>
                ExecuteMutationAsync(
                    connection,
                    transaction,
                    "DELETE FROM vega_regions " +
                    "WHERE world_id = @world AND id = @id AND name = @name AND revision = @revision;",
                    before,
                    cancellationToken),
            delete: true,
            cancellationToken, expectedId: expectedId);

    public ValueTask<RegionMutationResult> UpdateAsync(
        WorldId worldId,
        string name,
        RegionUpdate update,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) =>
        UpdateCoreAsync(worldId, name, update, expectedRevision, actor, cancellationToken);

    public ValueTask<RegionMutationResult> UpdateAsync(RegionSnapshot expected, RegionUpdate update, string actor, CancellationToken cancellationToken = default) =>
        UpdateCoreAsync(expected.WorldId, expected.Name, update, expected.Revision, actor, cancellationToken, expected.Id);

    private ValueTask<RegionMutationResult> UpdateCoreAsync(WorldId worldId, string name, RegionUpdate update,
        long expectedRevision, string actor, CancellationToken cancellationToken, int? expectedId = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        return MutateAsync(
            worldId,
            name,
            expectedRevision,
            actor,
            "region.update",
            async (connection, transaction, before, token) =>
            {
                int x = update.X ?? before.X;
                int y = update.Y ?? before.Y;
                int width = update.Width ?? before.Width;
                int height = update.Height ?? before.Height;
                ValidateBounds(x, y, width, height);
                string? owner = update.ClearOwner
                    ? null
                    : update.Owner is null ? before.Owner : Normalize(update.Owner, nameof(update.Owner));
                await using DbCommand command = CreateCommand(connection, transaction,
                    "UPDATE vega_regions SET x = @x, y = @y, width = @width, height = @height, " +
                    "priority = @priority, owner = @owner, flags_json = COALESCE(@flags, flags_json), revision = revision + 1 " +
                    "WHERE world_id = @world AND id = @id AND name = @name AND revision = @revision;");
                AddIdentityParameters(command, before);
                command.AddParameter("@x", x);
                command.AddParameter("@y", y);
                command.AddParameter("@width", width);
                command.AddParameter("@height", height);
                command.AddParameter("@priority", update.Priority ?? before.Priority);
                command.AddParameter("@owner", owner);
                string? flags = null;
                if (update.Flag is not null && update.FlagValue is bool value)
                {
                    var next = new Dictionary<string, bool>(before.Flags, StringComparer.OrdinalIgnoreCase);
                    next[Normalize(update.Flag, nameof(update.Flag))] = value;
                    flags = JsonSerializer.Serialize(next);
                }
                command.AddParameter("@flags", flags);
                int changed = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (changed == 1 && update.ClearMembers)
                {
                    await using var clear = CreateCommand(connection, transaction,
                        "DELETE FROM vega_region_members WHERE region_id = @id;");
                    clear.AddParameter("@id", before.Id);
                    await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                return changed;
            },
            cancellationToken: cancellationToken, expectedId: expectedId, vacancy: update.RequireVacant ? update : null);
    }

    public ValueTask<RegionMutationResult> SetAccessAsync(
        WorldId worldId,
        string name,
        RegionAccessKind kind,
        string subject,
        bool enabled,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) =>
        SetAccessCoreAsync(worldId, name, kind, subject, enabled, expectedRevision, actor, cancellationToken);

    public ValueTask<RegionMutationResult> SetAccessAsync(RegionSnapshot expected, RegionAccessKind kind, string subject, bool enabled, string actor, CancellationToken cancellationToken = default) =>
        SetAccessCoreAsync(expected.WorldId, expected.Name, kind, subject, enabled, expected.Revision, actor, cancellationToken, expected.Id);

    private ValueTask<RegionMutationResult> SetAccessCoreAsync(WorldId worldId, string name, RegionAccessKind kind, string subject, bool enabled,
        long expectedRevision, string actor, CancellationToken cancellationToken, int? expectedId = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        string normalizedSubject = Normalize(subject, nameof(subject));
        return MutateAsync(
            worldId,
            name,
            expectedRevision,
            actor,
            kind == RegionAccessKind.Member ? "region.member" : "region.group",
            async (connection, transaction, before, token) =>
            {
                string table = kind == RegionAccessKind.Member ? "vega_region_members" : "vega_region_groups";
                string column = kind == RegionAccessKind.Member ? "account_name" : "group_name";
                await using (DbCommand delete = CreateCommand(connection, transaction,
                    $"DELETE FROM {table} WHERE region_id = @id AND {column} = @subject;"))
                {
                    delete.AddParameter("@id", before.Id);
                    delete.AddParameter("@subject", normalizedSubject);
                    await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                if (enabled)
                {
                    await using DbCommand insert = CreateCommand(connection, transaction,
                        $"INSERT INTO {table} (region_id, {column}) VALUES (@id, @subject);");
                    insert.AddParameter("@id", before.Id);
                    insert.AddParameter("@subject", normalizedSubject);
                    await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return await IncrementRevisionAsync(connection, transaction, before, token).ConfigureAwait(false);
            },
            cancellationToken: cancellationToken, expectedId: expectedId);
    }

    public ValueTask<RegionMutationResult> RenameAsync(WorldId worldId, string name, string newName, long expectedRevision,
        string actor, CancellationToken cancellationToken = default) =>
        RenameCoreAsync(worldId, name, newName, expectedRevision, actor, cancellationToken);

    public ValueTask<RegionMutationResult> RenameAsync(RegionSnapshot expected, string newName, string actor, CancellationToken cancellationToken = default) =>
        RenameCoreAsync(expected.WorldId, expected.Name, newName, expected.Revision, actor, cancellationToken, expected.Id);

    private ValueTask<RegionMutationResult> RenameCoreAsync(WorldId worldId, string name, string newName, long expectedRevision,
        string actor, CancellationToken cancellationToken, int? expectedId = null)
    {
        string normalizedNewName = Normalize(newName, nameof(newName));
        return MutateAsync(worldId, name, expectedRevision, actor, "region.rename",
            async (connection, transaction, before, token) =>
            {
                await using DbCommand command = CreateCommand(connection, transaction,
                    "UPDATE vega_regions SET name = @new_name, revision = revision + 1 " +
                    "WHERE world_id = @world AND id = @id AND name = @name AND revision = @revision;");
                AddIdentityParameters(command, before);
                command.AddParameter("@new_name", normalizedNewName);
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }, cancellationToken: cancellationToken, renameTo: normalizedNewName, expectedId: expectedId);
    }

    private async ValueTask<RegionMutationResult> MutateAsync(
        WorldId worldId,
        string name,
        long expectedRevision,
        string actor,
        string operation,
        Func<DbConnection, DbTransaction, RegionSnapshot, CancellationToken, ValueTask<int>> mutate,
        bool delete = false,
        CancellationToken cancellationToken = default,
        string? renameTo = null,
        int? expectedId = null,
        RegionUpdate? vacancy = null)
    {
        ValidateWorld(worldId);
        string normalizedName = Normalize(name, nameof(name));
        ValidateRevision(expectedRevision);
        ValidateActor(actor);
        ensureReady();
        await mutations.WaitAsync(cancellationToken).ConfigureAwait(false);
        RegionChangedEvent? committed = null;
        try
        {
            await using DbConnection connection = await openAsync(cancellationToken).ConfigureAwait(false);
            await using DbTransaction transaction = await connection.BeginTransactionAsync(
                vacancy is not null ? IsolationLevel.Serializable : IsolationLevel.Unspecified, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                RegionSnapshot? before = FindRegion(connection, transaction, worldId, normalizedName);
                if (before is null)
                {
                    return new RegionMutationResult(false, "region.not-found");
                }

                if (expectedId is int id && before.Id != id)
                {
                    return new RegionMutationResult(false, "region.identity-conflict", before);
                }

                if (before.Revision != expectedRevision)
                {
                    return new RegionMutationResult(false, "region.revision-conflict", before);
                }

                if (vacancy is not null)
                {
                    int x = vacancy.X ?? before.X, y = vacancy.Y ?? before.Y;
                    int width = vacancy.Width ?? before.Width, height = vacancy.Height ?? before.Height;
                    ValidateBounds(x, y, width, height);
                    if (await HasOverlapAsync(connection, transaction, worldId, x, y, width, height, before.Id, cancellationToken).ConfigureAwait(false))
                        return new RegionMutationResult(false, "region.overlap", before);
                }
                if (renameTo is not null)
                {
                    if (normalizedName.Equals(renameTo, StringComparison.OrdinalIgnoreCase))
                        return new RegionMutationResult(false, "region.same-name", before);
                    if (FindRegion(connection, transaction, worldId, renameTo) is not null)
                        return new RegionMutationResult(false, "region.exists", before);
                }

                if (await mutate(connection, transaction, before, cancellationToken).ConfigureAwait(false) != 1)
                {
                    return new RegionMutationResult(false, "region.revision-conflict", before);
                }

                RegionSnapshot? after = delete ? null : FindRegion(connection, transaction, worldId, renameTo ?? normalizedName);
                string target = renameTo is null ? Target(worldId, normalizedName) : $"{Target(worldId, normalizedName)} -> {renameTo}";
                await WriteAuditAsync(connection, transaction, actor, operation, target,
                        before.Revision, after?.Revision ?? checked(before.Revision + 1), cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                ApplyCommitted(worldId, before, after);
                committed = new(worldId, operation switch
                {
                    "region.delete" => RegionChangeKind.Deleted,
                    "region.rename" => RegionChangeKind.Renamed,
                    "region.member" or "region.group" => RegionChangeKind.AccessChanged,
                    _ => RegionChangeKind.Updated
                }, before, after) { Actor = actor };
                return new RegionMutationResult(true, operation, before, after);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (DbException ex) when (vacancy is not null && ex.SqlState is "40001" or "40P01")
        {
            return new(false, "region.revision-conflict");
        }
        finally
        {
            mutations.Release();
            if (committed is { } change) NotifyChanged(change);
        }
    }

    private void NotifyChanged(RegionChangedEvent change)
    {
        // Commit is already durable; an observer cannot roll back a mutation or hold its lock.
        if (Changed is not { } handlers) return;
        change = change with { Before = Freeze(change.Before), After = Freeze(change.After) };
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(change); }
            catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Region change observer failed.")); }
        }
    }

    private static RegionSnapshot? Freeze(RegionSnapshot? region) => region is null ? null : region with
    {
        Members = region.Members.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        Groups = region.Groups.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        Flags = region.Flags.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
    };

    internal void OnGroupRenamed(RegionChangedEvent change)
    {
        ApplyCommitted(change.WorldId, change.Before, change.After);
        NotifyChanged(change);
    }

    internal static IReadOnlyList<RegionSnapshot> ReadRegions(DbConnection connection, DbTransaction? transaction,
        WorldId worldId, string? name = null)
    {
        using DbCommand command = CreateCommand(connection, transaction,
            "SELECT id, name, x, y, width, height, owner, priority, revision, flags_json " +
            "FROM vega_regions WHERE world_id = @world" + (name is null ? " ORDER BY priority DESC, name;" : " AND name = @name;"));
        command.AddParameter("@world", worldId.Value);
        if (name is not null) command.AddParameter("@name", name);
        using DbDataReader reader = command.ExecuteReader();
        var regions = new Dictionary<int, RegionSnapshot>();
        while (reader.Read())
        {
            int id = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            regions[id] = new RegionSnapshot(id, reader.GetString(1),
                Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
                Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
                reader.IsDBNull(6) ? null : reader.GetString(6))
            {
                WorldId = worldId,
                Priority = Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture),
                Revision = Convert.ToInt64(reader.GetValue(8), CultureInfo.InvariantCulture),
                Members = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Flags = reader.IsDBNull(9) ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) :
                    new Dictionary<string, bool>(JsonSerializer.Deserialize<Dictionary<string, bool>>(reader.GetString(9))
                        ?? throw new InvalidDataException("Region flags must be a JSON object."), StringComparer.OrdinalIgnoreCase)
            };
        }
        reader.Close();
        if (regions.Count == 0) return [];
        ReadSubjects(connection, transaction, worldId, name, regions, "vega_region_members", "account_name", static region => region.Members);
        ReadSubjects(connection, transaction, worldId, name, regions, "vega_region_groups", "group_name", static region => region.Groups);
        return Array.AsReadOnly(regions.Values.Select(region => Freeze(region)!).ToArray());
    }

    private static void ReadSubjects(DbConnection connection, DbTransaction? transaction, WorldId worldId, string? name,
        IReadOnlyDictionary<int, RegionSnapshot> regions, string table, string column,
        Func<RegionSnapshot, IReadOnlySet<string>> select)
    {
        using DbCommand command = name is not null
            ? CreateCommand(connection, transaction, $"SELECT region_id, {column} FROM {table} WHERE region_id=@id")
            : CreateCommand(connection, transaction,
                $"SELECT a.region_id, a.{column} FROM vega_regions r JOIN {table} a ON a.region_id=r.id WHERE r.world_id=@world");
        if (name is not null) command.AddParameter("@id", regions.Keys.Single());
        else command.AddParameter("@world", worldId.Value);
        using DbDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            if (regions.TryGetValue(id, out RegionSnapshot? region)) ((HashSet<string>)select(region)).Add(reader.GetString(1));
        }
    }

    private static RegionSnapshot? FindRegion(DbConnection connection, DbTransaction transaction, WorldId worldId, string name) =>
        ReadRegions(connection, transaction, worldId, name).SingleOrDefault();

    private static async ValueTask<int> ExecuteMutationAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        RegionSnapshot before,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, transaction, sql);
        AddIdentityParameters(command, before);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ValueTask<int> IncrementRevisionAsync(
        DbConnection connection,
        DbTransaction transaction,
        RegionSnapshot before,
        CancellationToken cancellationToken) =>
        ExecuteMutationAsync(
            connection,
            transaction,
            "UPDATE vega_regions SET revision = revision + 1 " +
            "WHERE world_id = @world AND id = @id AND name = @name AND revision = @revision;",
            before,
            cancellationToken);

    private static async ValueTask<int> AllocateIdAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            int candidate = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            await using DbCommand command = CreateCommand(connection, transaction,
                "SELECT COUNT(*) FROM vega_regions WHERE id = @id;");
            command.AddParameter("@id", candidate);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) == 0)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(GetText("Unable to allocate a stable region identifier."));
    }

    private static async ValueTask WriteAuditAsync(
        DbConnection connection,
        DbTransaction transaction,
        string actor,
        string operation,
        string target,
        long before,
        long after,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, transaction,
            "INSERT INTO vega_administration_audit " +
            "(id, occurred_at_utc, actor, operation, target, before_revision, after_revision, outcome) " +
            "VALUES (@id, @at, @actor, @operation, @target, @before, @after, 'applied');");
        command.AddParameter("@id", Guid.NewGuid().ToString("D"));
        command.AddParameter("@at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.AddParameter("@actor", actor.Trim());
        command.AddParameter("@operation", operation);
        command.AddParameter("@target", target);
        command.AddParameter("@before", before);
        command.AddParameter("@after", after);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddIdentityParameters(DbCommand command, RegionSnapshot region)
    {
        command.AddParameter("@world", region.WorldId.Value);
        command.AddParameter("@id", region.Id);
        command.AddParameter("@name", region.Name);
        command.AddParameter("@revision", region.Revision);
    }

    private static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string sql)
    {
        DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static string Normalize(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        string normalized = value.Trim().ToLowerInvariant();
        return normalized.Length <= 255
            ? normalized
            : throw new ArgumentOutOfRangeException(parameterName);
    }

    private static void ValidateWorld(WorldId worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId.Value) || worldId.Value.Length > 255)
        {
            throw new ArgumentException(GetText("World identity is invalid."), nameof(worldId));
        }
    }

    private static void ValidateBounds(int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || width <= 0 || height <= 0 ||
            (long)x + width > int.MaxValue || (long)y + height > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), GetText("Region bounds are invalid."));
        }
    }

    private static void ValidateRevision(long revision)
    {
        if (revision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision));
        }
    }

    private static void ValidateActor(string actor) => ArgumentException.ThrowIfNullOrWhiteSpace(actor);

    private static string Target(WorldId worldId, string name) => $"{worldId.Value}:{name}";

    private void ApplyCommitted(WorldId worldId, RegionSnapshot? before, RegionSnapshot? after)
    {
        lock (cacheSync)
        {
            var current = GetEntryLocked(worldId);
            if (!current.IsUsable(backgroundRefresh))
            {
                regionCache[worldId] = current with { LoadedAt = -1, Generation = current.Generation + 1 };
                refreshWorker?.Wake();
                return;
            }
            var changed = after ?? before!;
            if (current.Regions.Any(region => region.Id == changed.Id && region.Revision > changed.Revision))
            {
                regionCache[worldId] = current with { Generation = current.Generation + 1 };
                return;
            }
            var next = current.Regions.Where(region => region.Id != changed.Id).ToList();
            if (after is not null) next.Add(Freeze(after)!);
            regionCache[worldId] = new(Array.AsReadOnly(next.OrderByDescending(region => region.Priority)
                .ThenBy(region => region.Name, StringComparer.OrdinalIgnoreCase).ToArray()), current.LoadedAt, current.Generation + 1);
        }
    }

    internal void Invalidate(WorldId worldId)
    {
        lock (cacheSync)
        {
            var current = GetEntryLocked(worldId);
            regionCache[worldId] = current with { LoadedAt = -1, Generation = current.Generation + 1 };
            refreshWorker?.Wake();
        }
    }
}
