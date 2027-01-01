using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Runtime;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Moderation;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;
using Vega.Contracts.Players;
using Vega.Persistence.Relational;
using Vega.Contracts.Modules;
using Vega.Contracts.Sandboxes;

namespace Vega.Persistence.Sqlite;

public sealed class SqliteVegaDatabase : IVegaDatabase, IVegaOfflineImport
{
    private readonly SqliteConnectionFactory connections;
    private readonly RelationalOfflineImport offlineImport;
    private readonly SemaphoreSlim initialization = new(1, 1);
    private readonly string databaseDirectory;
    private int schemaVersion;

    private SqliteVegaDatabase(
        SqliteVegaDatabaseOptions options,
        SqliteConnectionFactory connections)
    {
        this.connections = connections;
        DatabasePath = options.DatabasePath;
        databaseDirectory = Path.GetDirectoryName(options.DatabasePath) ??
            throw new InvalidOperationException(
                GetText($"Cannot determine the database directory for '{options.DatabasePath}'."));
        GlobalBans = new SqliteGlobalBanReplica(connections, EnsureReady);
        var identityStore = new RelationalIdentityStore(
            connections.Open,
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false),
            EnsureReady);
        var accounts = new RelationalAccountService(identityStore);
        var groups = new RelationalGroupService(identityStore, accounts);
        Accounts = accounts;
        Authorization = groups;
        RoleLeases = new RelationalRoleLeaseService(
            connections.Open,
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false),
            EnsureReady);
        Mutes = new RelationalMuteService(
            connections.Open,
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false),
            EnsureReady);
        Regions = new RelationalRegionService(
            connections.Open,
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false),
            EnsureReady);
        groups.RegionGroupRenamed += ((RelationalRegionService)Regions).OnGroupRenamed;
        groups.LeaseGroupRenamed += ((RelationalRoleLeaseService)RoleLeases).OnGroupRenamed;
        Playtime = new RelationalPlaytimeStore(
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false), EnsureReady);
        // Private page caches let concurrent character reads use WAL snapshots while another connection writes.
        var sscConnections = new SqliteConnectionFactory(options, Microsoft.Data.Sqlite.SqliteCacheMode.Private);
        SandboxCharacters = new RelationalSandboxSscStore(sscConnections.Open, EnsureReady, sqlite: true);
        Homes = new RelationalHomeStore(async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false), EnsureReady);
        PluginData = new RelationalPluginDocumentStore(
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false), EnsureReady);
        offlineImport = new(
            async cancellationToken => await connections.OpenAsync(cancellationToken).ConfigureAwait(false),
            EnsureReady, () => ((RelationalRegionService)Regions).Invalidate(WorldId.Primary));
    }

    public string Name => "SQLite persistence";

    public string Provider => "sqlite";

    public string DatabasePath { get; }

    public string BackupFileName => "vega.sqlite3";

    public int SchemaVersion => Volatile.Read(ref schemaVersion);

    internal int ReconcileMs { get; set; } = SnapshotTiming.ReconcileMs;
    public IDisposable StartAuthorizationRefresh() => new AuthorizationSnapshotRefresh(this, connections.Open, ReconcileMs);
    public IDisposable StartRegionRefresh(WorldId world) => ((RelationalRegionService)Regions).StartBackgroundRefresh(world, () => IsReady, ReconcileMs);
    public void RequestAuthorizationRefresh() => ((RelationalGroupService)Authorization).Refresh?.RequestRefresh();
    public void RequestRegionRefresh() => ((RelationalRegionService)Regions).RequestRefresh();

    public bool IsReady => SchemaVersion > 0;

    public IGlobalBanReplica GlobalBans { get; }

    public IAccountService Accounts { get; }

    public IAuthorizationService Authorization { get; }

    public IRoleLeaseService RoleLeases { get; }

    public IMuteService Mutes { get; }

    public IRegionService Regions { get; }
    public IPlayerPlaytimeStore Playtime { get; }
    public ISandboxSscStore SandboxCharacters { get; }
    public void ImportLegacyCharacters(long sequence, IReadOnlyList<SandboxSscStateSnapshot> characters) =>
        ((RelationalSandboxSscStore)SandboxCharacters).ImportLegacy(sequence, characters);
    public (int Imported, int AlreadyPresent) ImportPrimaryCharacters(IReadOnlyDictionary<string, string> characters, DateTimeOffset now) =>
        ((RelationalSandboxSscStore)SandboxCharacters).ImportPrimary(characters, now);
    public IPlayerHomeStore Homes { get; }

    public ValueTask<int> ImportHomesAsync(WorldId world, Guid worldFile, IReadOnlyList<PlayerHome> homes, CancellationToken token = default) =>
        ((RelationalHomeStore)Homes).ImportAsync(world, worldFile, homes, token);
    public IPluginDocumentStore PluginData { get; }

    /// <summary>Offline, transactional insert-only ban migration; existing and revoked IDs are preserved.</summary>
    public ValueTask<int> ImportBansAsync(IReadOnlyList<GlobalBanCreated> bans, CancellationToken token = default) =>
        ((SqliteGlobalBanReplica)GlobalBans).ImportNewAsync(bans, token);

    /// <summary>Import into an empty account table, preserving source IDs and existing group mappings.</summary>
    public ValueTask<int> ImportAccountsAsync(IReadOnlyList<LegacyAccountImport> imports, CancellationToken token = default) =>
        offlineImport.ImportAccountsAsync(imports, token);

    /// <summary>Offline import into an empty primary-world region set.</summary>
    public ValueTask<int> ImportPrimaryRegionsAsync(IReadOnlyList<RegionSnapshot> regions, CancellationToken token = default) =>
        offlineImport.ImportPrimaryRegionsAsync(regions, token);

    public static SqliteVegaDatabase Create(SqliteVegaDatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var connections = new SqliteConnectionFactory(options);
        return new SqliteVegaDatabase(options, connections);
    }

    public static async ValueTask<SqliteVegaDatabase> OpenAsync(
        SqliteVegaDatabaseOptions options,
        CancellationToken cancellationToken = default)
    {
        SqliteVegaDatabase database = Create(options);
        await database.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return database;
    }

    public async ValueTask WriteBackupAsync(
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        EnsureReady();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) throw new IOException(GetText($"Backup destination '{destination}' already exists."));
        await using Microsoft.Data.Sqlite.SqliteConnection source = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = destination,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        await using var target = new Microsoft.Data.Sqlite.SqliteConnection(builder.ConnectionString);
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        await Task.Run(() => source.BackupDatabase(target), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsReady)
        {
            return;
        }

        await initialization.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsReady)
            {
                return;
            }

            Directory.CreateDirectory(databaseDirectory);
            int version = await SqliteSchemaInitializer
                .InitializeAsync(connections, cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref schemaVersion, version);
            AuthorizationSnapshotRefresh.Initialize(this);
            Mutes.SnapshotActive(DateTimeOffset.UtcNow);
            Regions.SnapshotRegions(WorldId.Primary);
            ((RelationalRegionService)Regions).RefreshRequestedWorlds();
        }
        finally
        {
            initialization.Release();
        }
    }

    private void EnsureReady()
    {
        if (!IsReady)
        {
            throw new InvalidOperationException(
                GetText("SQLite persistence has not completed runtime initialization."));
        }
    }
}
