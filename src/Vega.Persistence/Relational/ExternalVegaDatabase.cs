using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Moderation;
using Vega.Contracts.Regions;
using Vega.Contracts.Worlds;
using Vega.Contracts.Players;
using System.Diagnostics;
using Vega.Persistence.Sqlite;
using Vega.Contracts.Modules;
using Vega.Contracts.Sandboxes;

namespace Vega.Persistence.Relational;

public abstract class ExternalVegaDatabase : IVegaDatabase, IVegaOfflineImport
{
    private readonly Func<System.Data.Common.DbConnection> openPermissions;
    private readonly ExternalSchemaInitializer schemaInitializer;
    private readonly RelationalOfflineImport offlineImport;
    private readonly SemaphoreSlim initialization = new(1, 1);
    private int schemaVersion;

    private protected ExternalVegaDatabase(
        string provider,
        string name,
        IRelationalConnectionFactory connections,
        RelationalProvider relationalProvider,
        string schemaSql,
        string identitySchemaSql,
        string regionSchemaSql,
        string moderationSchemaSql,
        RelationalGlobalBanSql globalBanSql)
    {
        openPermissions = connections.Open;
        Provider = provider;
        Name = name;
        schemaInitializer = new ExternalSchemaInitializer(
            connections,
            relationalProvider,
            schemaSql,
            identitySchemaSql,
            regionSchemaSql,
            moderationSchemaSql);
        GlobalBans = new RelationalGlobalBanReplica(connections, globalBanSql, EnsureReady);
        var identityStore = new RelationalIdentityStore(
            connections.Open,
            connections.OpenAsync,
            EnsureReady);
        var accounts = new RelationalAccountService(identityStore);
        var groups = new RelationalGroupService(identityStore, accounts);
        Accounts = accounts;
        Authorization = groups;
        RoleLeases = new RelationalRoleLeaseService(
            connections.Open,
            connections.OpenAsync,
            EnsureReady);
        Mutes = new RelationalMuteService(
            connections.Open,
            connections.OpenAsync,
            EnsureReady);
        Regions = new RelationalRegionService(
            connections.Open,
            connections.OpenAsync,
            EnsureReady);
        groups.RegionGroupRenamed += ((RelationalRegionService)Regions).OnGroupRenamed;
        groups.LeaseGroupRenamed += ((RelationalRoleLeaseService)RoleLeases).OnGroupRenamed;
        Playtime = new RelationalPlaytimeStore(connections.OpenAsync, EnsureReady, relationalProvider == RelationalProvider.MySql);
        SandboxCharacters = new RelationalSandboxSscStore(connections.Open, EnsureReady, sqlite: false);
        Homes = new RelationalHomeStore(connections.OpenAsync, EnsureReady);
        PluginData = new RelationalPluginDocumentStore(connections.OpenAsync, EnsureReady, relationalProvider == RelationalProvider.MySql);
        offlineImport = new(connections.OpenAsync, EnsureReady,
            () => ((RelationalRegionService)Regions).Invalidate(WorldId.Primary));
    }

    public string Provider { get; }

    public string Name { get; }

    public int SchemaVersion => Volatile.Read(ref schemaVersion);

    public IDisposable StartAuthorizationRefresh() => new AuthorizationSnapshotRefresh(this, openPermissions);
    public IDisposable StartRegionRefresh(WorldId world) => ((RelationalRegionService)Regions).StartBackgroundRefresh(world, () => IsReady);
    public void RequestAuthorizationRefresh() => ((RelationalGroupService)Authorization).Refresh?.RequestRefresh();
    public void RequestRegionRefresh() => ((RelationalRegionService)Regions).RequestRefresh();

    public bool IsReady => SchemaVersion > 0;

    public abstract string BackupFileName { get; }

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

    public ValueTask<int> ImportAccountsAsync(IReadOnlyList<LegacyAccountImport> imports, CancellationToken token = default) =>
        offlineImport.ImportAccountsAsync(imports, token);

    public ValueTask<int> ImportPrimaryRegionsAsync(IReadOnlyList<RegionSnapshot> regions, CancellationToken token = default) =>
        offlineImport.ImportPrimaryRegionsAsync(regions, token);

    public ValueTask<int> ImportBansAsync(IReadOnlyList<GlobalBanCreated> bans, CancellationToken token = default) =>
        ((RelationalGlobalBanReplica)GlobalBans).ImportNewAsync(bans, token);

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

            int version = await schemaInitializer
                .InitializeAsync(cancellationToken)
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

    public abstract ValueTask WriteBackupAsync(
        string destinationPath,
        CancellationToken cancellationToken = default);

    protected void EnsureBackupReady() => EnsureReady();

    protected static async ValueTask RunDumpAsync(
        string executable,
        IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string> environment,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) throw new IOException(GetText($"Backup destination '{destination}' already exists."));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        foreach ((string key, string value) in environment) start.Environment[key] = value;
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException(GetText($"Database dump tool '{executable}' did not start."));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException(GetText($"Database dump tool '{executable}' is not installed or cannot be started."), ex);
        }

        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        Task stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        // WaitForExitAsync(token) only stops waiting. A cancelled dump must release
        // the staging file before backup cleanup runs.
        using var registration = cancellationToken.UnsafeRegister(static child =>
        {
            try { ((Process)child!).Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }, process);
        await process.WaitForExitAsync().ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0 || !File.Exists(destination))
        {
            if (File.Exists(destination)) File.Delete(destination);
            string detail = stderr.Length > 1024 ? stderr[..1024] : stderr;
            throw new IOException(GetText($"Database dump tool '{executable}' failed with exit code {process.ExitCode}: {detail}"));
        }
    }

    private void EnsureReady()
    {
        if (!IsReady)
        {
            throw new InvalidOperationException(
                GetText($"{Name} has not completed runtime initialization."));
        }
    }
}
