using static Vega.Contracts.Localization.VegaText;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using System.Data.Common;
using Vega.Persistence.Relational;
using Vega.Persistence.MySql;
using Vega.Persistence.PostgreSql;
using Vega.Persistence.Sqlite;

namespace Vega.Persistence;

public static class VegaDatabaseFactory
{
    public static IVegaDatabase Create(
        VegaDatabaseOptions options,
        string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        VegaDatabaseProvider provider = options.ParseProvider();
        if (provider == VegaDatabaseProvider.Sqlite &&
            string.IsNullOrWhiteSpace(options.SqlitePath))
        {
            throw new InvalidDataException(GetText("sqlitePath must not be empty."));
        }

        return provider switch
        {
            VegaDatabaseProvider.Sqlite => SqliteVegaDatabase.Create(
                new SqliteVegaDatabaseOptions(
                    ResolvePath(baseDirectory, options.SqlitePath),
                    TimeSpan.FromMilliseconds(options.BusyTimeoutMilliseconds))),
            VegaDatabaseProvider.PostgreSql => PostgreSqlVegaDatabase.Create(
                options.ResolveExternalConnectionString()),
            VegaDatabaseProvider.MySql => MySqlVegaDatabase.Create(
                options.ResolveExternalConnectionString()),
            _ => throw new InvalidDataException(
                GetText($"Unsupported Vega database provider '{options.Provider}'."))
        };
    }

    // Reopen like a cold start. A live pooled connection would hide revoked credentials.
    // Never create or migrate storage while deciding whether to stop a live world.
    public static async ValueTask<bool> CanRestartAsync(VegaDatabaseOptions options, string baseDirectory, CancellationToken token)
    {
        await using DbConnection connection = options.ParseProvider() switch
        {
            VegaDatabaseProvider.Sqlite => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = ResolvePath(baseDirectory, options.SqlitePath),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 4
            }.ToString()),
            VegaDatabaseProvider.MySql => new MySqlConnection(new MySqlConnectionStringBuilder(options.ResolveExternalConnectionString())
                { Pooling = false, ConnectionTimeout = 4, DefaultCommandTimeout = 4 }.ConnectionString),
            VegaDatabaseProvider.PostgreSql => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(options.ResolveExternalConnectionString())
                { Pooling = false, Timeout = 4, CommandTimeout = 4 }.ConnectionString),
            _ => throw new InvalidDataException()
        };
        await connection.OpenAsync(token).ConfigureAwait(false);
        return await RelationalSchemaBaseline.HasCurrentSchemaAsync(connection, null, token).ConfigureAwait(false);
    }

    private static string ResolvePath(string baseDirectory, string configuredPath) =>
        Path.GetFullPath(
            Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.Combine(baseDirectory, configuredPath));
}
