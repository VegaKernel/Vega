using static Vega.Contracts.Localization.VegaText;
using System.Data.Common;
using System.Globalization;

namespace Vega.Persistence.Relational;

/// <summary>The single release baseline shared by all three relational providers. Provider locks are held by callers.</summary>
internal static class RelationalSchemaBaseline
{
    internal const int Version = 8;
    internal const string Name = "vega-initial";
    internal const string HistoryTableSql = """
        CREATE TABLE IF NOT EXISTS vega_schema_history (
            version INTEGER NOT NULL PRIMARY KEY,
            name VARCHAR(200) NOT NULL,
            applied_at_utc VARCHAR(40) NOT NULL
        );
        """;

    internal static IEnumerable<string> AdditionalTables(bool mysql)
    {
        string playtime = RelationalPlaytimeStore.SchemaSql;
        string documents = RelationalPluginDocumentStore.SchemaSql;
        string homes = RelationalHomeStore.SchemaSql;
        if (mysql)
        {
            playtime = Utf8Binary(playtime, "world_id VARCHAR(255)");
            foreach (string key in new[] { "VARCHAR(64)", "VARCHAR(80)", "VARCHAR(160)" })
                documents = documents.Replace(key, key + " CHARACTER SET ascii COLLATE ascii_bin", StringComparison.Ordinal);
            homes = Utf8Binary(Utf8Binary(homes, "world_id VARCHAR(255)"), "name_key VARCHAR(32)");
        }
        string Table(string sql) => sql + (mysql ? " ENGINE=InnoDB;" : ";");
        yield return Table(playtime);
        if (!mysql) yield return RelationalPlaytimeStore.AccountIndexSql;
        yield return Table(documents);
        yield return Table(homes);
    }

    private static string Utf8Binary(string sql, string column) => sql.Replace(column, column + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin", StringComparison.Ordinal);

    internal static async ValueTask<bool> HasCurrentSchemaAsync(DbConnection connection, DbTransaction? transaction, CancellationToken token)
    {
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT version, name FROM vega_schema_history ORDER BY version;";
            await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                int existing = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                if (existing > Version) throw NewerSchema(existing);
                bool supported = existing == Version && reader.GetString(1) == Name;
                if (!supported || await reader.ReadAsync(token).ConfigureAwait(false))
                    throw new InvalidDataException(GetText("This database uses a pre-release or unsupported Vega schema. Its schema and data were not changed. Create a fresh release database or retain the matching development binary to export its data."));
                return true;
            }
        }
        return false;
    }

    internal static async ValueTask<int> InitializeLockedAsync(DbConnection connection, DbTransaction? transaction,
        IEnumerable<string> sections, bool mysql, CancellationToken token)
    {
        await ExecuteAsync(connection, transaction, HistoryTableSql, token).ConfigureAwait(false);
        if (await HasCurrentSchemaAsync(connection, transaction, token).ConfigureAwait(false)) return Version;
        foreach (string sql in sections) await ExecuteAsync(connection, transaction, sql, token).ConfigureAwait(false);
        foreach (string sql in RelationalSandboxSscStore.Schema(mysql)) await ExecuteAsync(connection, transaction, sql, token).ConfigureAwait(false);
        // On MySQL the schema DDL ran under its named lock. Keep the data seed and marker atomic.
        await using var seedTransaction = transaction is null ? await connection.BeginTransactionAsync(token).ConfigureAwait(false) : null;
        var activeTransaction = transaction ?? seedTransaction!;
        await DefaultGroups.SeedAsync(connection, activeTransaction, token).ConfigureAwait(false);
        await using var write = connection.CreateCommand();
        write.Transaction = activeTransaction;
        write.CommandText = "INSERT INTO vega_schema_history (version, name, applied_at_utc) VALUES (@version, @name, @appliedAt);";
        write.AddParameter("@version", Version);
        write.AddParameter("@name", Name);
        write.AddParameter("@appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await write.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        if (seedTransaction is not null) await seedTransaction.CommitAsync(token).ConfigureAwait(false);
        return Version;
    }

    private static InvalidDataException NewerSchema(int version) => new(GetText($"Database schema {version} is newer than supported schema {Version}. Its schema and data were not changed."));

    internal static async ValueTask ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
