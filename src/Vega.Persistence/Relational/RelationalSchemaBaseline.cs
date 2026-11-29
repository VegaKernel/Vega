using static Vega.Contracts.Localization.VegaText;
using System.Data.Common;
using System.Globalization;

namespace Vega.Persistence.Relational;

/// <summary>The single release baseline shared by all three relational providers. Provider locks are held by callers.</summary>
internal static class RelationalSchemaBaseline
{
    internal const int Version = 5;
    internal const string Name = "vega-initial";
    internal const string HistoryTableSql = """
        CREATE TABLE IF NOT EXISTS vega_schema_history (
            version INTEGER NOT NULL PRIMARY KEY,
            name VARCHAR(200) NOT NULL,
            applied_at_utc VARCHAR(40) NOT NULL
        );
        """;

    private const string GroupPresentationSql = """
        CREATE TABLE IF NOT EXISTS vega_group_presentation (
            group_name VARCHAR(255) NOT NULL PRIMARY KEY,
            chat_prefix VARCHAR(64) NOT NULL,
            chat_suffix VARCHAR(64) NOT NULL,
            chat_color VARCHAR(6) NULL,
            FOREIGN KEY (group_name) REFERENCES vega_groups(name) ON DELETE CASCADE
        )
        """;

    internal static IEnumerable<string> AdditionalTables(bool mysql, bool sqlite)
    {
        string presentation = sqlite ? GroupPresentationSql.Replace("group_name VARCHAR(255)", "group_name TEXT COLLATE NOCASE", StringComparison.Ordinal) : GroupPresentationSql;
        string playtime = RelationalPlaytimeStore.SchemaSql;
        string muteIdentity = AccountMetadataSchema.MuteSql;
        string documents = RelationalPluginDocumentStore.SchemaSql;
        string homes = RelationalHomeStore.SchemaSql;
        if (mysql)
        {
            playtime = Utf8Binary(playtime, "world_id VARCHAR(255)");
            muteIdentity = muteIdentity.Replace("mute_id VARCHAR(36)", "mute_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin", StringComparison.Ordinal);
            foreach (string key in new[] { "VARCHAR(64)", "VARCHAR(80)", "VARCHAR(160)" })
                documents = documents.Replace(key, key + " CHARACTER SET ascii COLLATE ascii_bin", StringComparison.Ordinal);
            homes = Utf8Binary(Utf8Binary(homes, "world_id VARCHAR(255)"), "name_key VARCHAR(32)");
        }
        string Table(string sql) => sql + (mysql ? " ENGINE=InnoDB;" : ";");
        yield return Table(presentation);
        yield return Table(playtime);
        if (!mysql) yield return RelationalPlaytimeStore.AccountIndexSql;
        yield return Table(AccountMetadataSchema.Sql);
        yield return Table(muteIdentity);
        yield return Table(documents);
        yield return Table(homes);
    }

    private static string Utf8Binary(string sql, string column) => sql.Replace(column, column + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin", StringComparison.Ordinal);

    internal static async ValueTask<int> InitializeLockedAsync(DbConnection connection, DbTransaction? transaction,
        IEnumerable<string> sections, bool mysql, CancellationToken token, bool sqlite = false)
    {
        await ExecuteAsync(connection, transaction, HistoryTableSql, token).ConfigureAwait(false);
        int previous = 0;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT version, name FROM vega_schema_history ORDER BY version;";
            await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                int existing = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                if (existing > Version) throw NewerSchema(existing);
                bool supported = existing is >= 1 and <= Version && reader.GetString(1) == Name;
                bool extra = await reader.ReadAsync(token).ConfigureAwait(false);
                if (supported && extra && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) > Version)
                    throw NewerSchema(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
                if (!supported || extra)
                    throw new InvalidDataException(GetText("This database uses a pre-release or unsupported Vega schema. Its schema and data were not changed. Create a fresh release database or retain the matching development binary to export its data."));
                if (existing == Version) return Version;
                previous = existing;
            }
        }
        if (previous == 0)
            foreach (string sql in sections) await ExecuteAsync(connection, transaction, sql, token).ConfigureAwait(false);
        foreach (string sql in RelationalSandboxSscStore.Schema(mysql)) await ExecuteAsync(connection, transaction, sql, token).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, """
            CREATE TABLE IF NOT EXISTS vega_account_login_profile (
                account_id INTEGER PRIMARY KEY,
                display_name VARCHAR(255) NOT NULL,
                known_ips TEXT NULL,
                client_uuid VARCHAR(255) NULL,
                FOREIGN KEY (account_id) REFERENCES vega_accounts(id) ON DELETE CASCADE
            )
            """ + (mysql ? " ENGINE=InnoDB;" : ";"), token).ConfigureAwait(false);
        bool hasBanAddress, hasBanTicket;
        await using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT * FROM global_bans WHERE 1 = 0;";
            await using var reader = await probe.ExecuteReaderAsync(token).ConfigureAwait(false);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            hasBanAddress = columns.Contains("additional_ip");
            hasBanTicket = columns.Contains("ticket_number");
        }
        if (!hasBanAddress) await ExecuteAsync(connection, transaction, "ALTER TABLE global_bans ADD COLUMN additional_ip VARCHAR(64) NULL;", token).ConfigureAwait(false);
        if (!hasBanTicket)
        {
            string ticketSql = sqlite ? """
                ALTER TABLE global_bans ADD COLUMN ticket_number INTEGER;
                UPDATE global_bans SET ticket_number = rowid;
                CREATE UNIQUE INDEX ix_global_bans_ticket ON global_bans(ticket_number);
                CREATE TRIGGER global_bans_assign_ticket AFTER INSERT ON global_bans
                WHEN NEW.ticket_number IS NULL BEGIN
                    UPDATE global_bans SET ticket_number = (SELECT COALESCE(MAX(ticket_number), 0) + 1 FROM global_bans)
                    WHERE id = NEW.id;
                END;
                """ : mysql
                ? "ALTER TABLE global_bans ADD COLUMN ticket_number BIGINT NOT NULL AUTO_INCREMENT UNIQUE;"
                : "ALTER TABLE global_bans ADD COLUMN ticket_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE;";
            await ExecuteAsync(connection, transaction, ticketSql, token).ConfigureAwait(false);
        }
        // On MySQL the schema DDL ran under its named lock. Keep the data seed and marker atomic.
        await using var seedTransaction = transaction is null ? await connection.BeginTransactionAsync(token).ConfigureAwait(false) : null;
        var activeTransaction = transaction ?? seedTransaction!;
        await DefaultGroups.ApplyAsync(connection, activeTransaction, token, existingOnly: previous > 1).ConfigureAwait(false);
        await using var write = connection.CreateCommand();
        write.Transaction = activeTransaction;
        write.CommandText = previous != 0
            ? "UPDATE vega_schema_history SET version = @version, name = @name, applied_at_utc = @appliedAt WHERE version = @previous"
            : "INSERT INTO vega_schema_history (version, name, applied_at_utc) VALUES (@version, @name, @appliedAt);";
        if (previous != 0) write.AddParameter("@previous", previous);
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
