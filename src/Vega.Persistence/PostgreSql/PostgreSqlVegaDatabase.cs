using static Vega.Contracts.Localization.VegaText;
using Vega.Persistence.Relational;
using Npgsql;

namespace Vega.Persistence.PostgreSql;

public sealed class PostgreSqlVegaDatabase : ExternalVegaDatabase
{
    private readonly string connectionString;

    private PostgreSqlVegaDatabase(string connectionString)
        : base(
            "postgresql",
            "PostgreSQL persistence",
            new PostgreSqlConnectionFactory(connectionString),
            RelationalProvider.PostgreSql,
            SchemaSql,
            IdentitySchemaSql,
            RegionSchemaSql,
            ModerationSchemaSql,
            GlobalBanSql)
    {
        this.connectionString = connectionString;
    }

    public static PostgreSqlVegaDatabase Create(string connectionString) =>
        new(connectionString);

    public override string BackupFileName => "vega-postgresql.dump";

    public override async ValueTask WriteBackupAsync(
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        EnsureBackupReady();
        var value = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(value.Database)) throw new InvalidDataException(GetText("PostgreSQL database name is required for backup."));
        await RunDumpAsync(
            "pg_dump",
            [
                $"--host={value.Host}",
                $"--port={value.Port}",
                $"--username={value.Username}",
                $"--dbname={value.Database}",
                "--format=custom",
                "--no-password",
                $"--file={Path.GetFullPath(destinationPath)}"
            ],
            new Dictionary<string, string> { ["PGPASSWORD"] = value.Password ?? string.Empty },
            destinationPath,
            cancellationToken).ConfigureAwait(false);
    }

    private const string SchemaSql =
        """
        CREATE TABLE global_bans (
            id VARCHAR(36) NOT NULL PRIMARY KEY,
            subject_kind SMALLINT NULL CHECK (subject_kind BETWEEN 0 AND 4),
            subject_value TEXT NULL,
            reason TEXT NULL,
            created_by TEXT NULL,
            created_at_utc VARCHAR(40) NULL,
            expires_at_utc VARCHAR(40) NULL,
            revision BIGINT NOT NULL CHECK (revision > 0),
            revoked BOOLEAN NOT NULL DEFAULT FALSE,
            revoked_by TEXT NULL,
            revoked_at_utc VARCHAR(40) NULL,
            additional_ip VARCHAR(64) NULL,
            ticket_number BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
            CHECK (
                revoked OR
                (subject_kind IS NOT NULL AND subject_value IS NOT NULL AND
                 reason IS NOT NULL AND created_by IS NOT NULL AND created_at_utc IS NOT NULL)
            )
        );

        CREATE INDEX ix_global_bans_active_expiry
            ON global_bans (revoked, expires_at_utc);
        """;

    private const string IdentitySchemaSql =
        """
        CREATE TABLE vega_groups (
            name VARCHAR(255) NOT NULL PRIMARY KEY,
            permissions TEXT NULL,
            chat_prefix VARCHAR(64) NOT NULL DEFAULT '',
            chat_suffix VARCHAR(64) NOT NULL DEFAULT '',
            chat_color VARCHAR(6) NULL,
            parent_name VARCHAR(255) NULL REFERENCES vega_groups(name) ON DELETE RESTRICT,
            revision BIGINT NOT NULL CHECK (revision > 0)
        );

        CREATE TABLE vega_accounts (
            id INTEGER NOT NULL PRIMARY KEY,
            name VARCHAR(255) NOT NULL UNIQUE,
            password_hash VARCHAR(512) NOT NULL,
            group_name VARCHAR(255) NOT NULL REFERENCES vega_groups(name) ON DELETE RESTRICT,
            culture VARCHAR(64) NULL,
            last_seen_utc VARCHAR(40) NULL,
            display_name VARCHAR(255) NULL,
            registered_utc VARCHAR(64) NULL,
            last_ip VARCHAR(64) NULL,
            last_uuid VARCHAR(255) NULL,
            known_ips TEXT NULL,
            client_uuid VARCHAR(255) NULL,
            revision BIGINT NOT NULL CHECK (revision > 0)
        );

        CREATE TABLE vega_role_leases (
            id VARCHAR(36) NOT NULL PRIMARY KEY,
            account_id INTEGER NOT NULL REFERENCES vega_accounts(id) ON DELETE CASCADE,
            group_name VARCHAR(255) NOT NULL REFERENCES vega_groups(name) ON DELETE RESTRICT,
            issued_by VARCHAR(255) NOT NULL,
            issued_at_utc VARCHAR(40) NOT NULL,
            expires_at_utc VARCHAR(40) NOT NULL,
            revision BIGINT NOT NULL CHECK (revision > 0),
            revoked BOOLEAN NOT NULL DEFAULT FALSE
        );

        CREATE INDEX ix_role_leases_account_expiry
            ON vega_role_leases (account_id, revoked, expires_at_utc);
            CREATE INDEX ix_role_leases_active_expiry ON vega_role_leases (revoked, expires_at_utc);
            CREATE INDEX ix_role_leases_group ON vega_role_leases (group_name);
            CREATE INDEX ix_accounts_group ON vega_accounts (group_name);
            CREATE INDEX ix_groups_parent ON vega_groups (parent_name);

        CREATE TABLE vega_administration_audit (
            id VARCHAR(36) NOT NULL PRIMARY KEY,
            occurred_at_utc VARCHAR(40) NOT NULL,
            actor VARCHAR(255) NOT NULL,
            operation VARCHAR(255) NOT NULL,
            target VARCHAR(255) NOT NULL,
            before_revision BIGINT NOT NULL,
            after_revision BIGINT NOT NULL,
            outcome VARCHAR(64) NOT NULL
        );

        """;

    private const string RegionSchemaSql =
        """
        CREATE TABLE vega_regions (
            id INTEGER NOT NULL PRIMARY KEY,
            world_id VARCHAR(255) NOT NULL,
            name VARCHAR(255) NOT NULL,
            x INTEGER NOT NULL CHECK (x >= 0),
            y INTEGER NOT NULL CHECK (y >= 0),
            width INTEGER NOT NULL CHECK (width > 0),
            height INTEGER NOT NULL CHECK (height > 0),
            priority INTEGER NOT NULL,
            owner VARCHAR(255) NULL,
            flags_json TEXT NULL,
            revision BIGINT NOT NULL CHECK (revision > 0),
            UNIQUE (world_id, name)
        );
        CREATE INDEX ix_vega_regions_world_priority
            ON vega_regions (world_id, priority DESC);
        CREATE TABLE vega_region_members (
            region_id INTEGER NOT NULL REFERENCES vega_regions(id) ON DELETE CASCADE,
            account_name VARCHAR(255) NOT NULL,
            PRIMARY KEY (region_id, account_name)
        );
        CREATE TABLE vega_region_groups (
            region_id INTEGER NOT NULL REFERENCES vega_regions(id) ON DELETE CASCADE,
            group_name VARCHAR(255) NOT NULL,
            PRIMARY KEY (region_id, group_name)
        );
            CREATE INDEX ix_region_groups_group ON vega_region_groups (group_name, region_id);

        """;

    private const string ModerationSchemaSql =
        """
        CREATE TABLE vega_mutes (
            id VARCHAR(36) NOT NULL PRIMARY KEY,
            subject_kind SMALLINT NOT NULL CHECK (subject_kind BETWEEN 0 AND 1),
            subject_value VARCHAR(255) NOT NULL,
            reason TEXT NOT NULL,
            issued_by VARCHAR(255) NOT NULL,
            issued_at_utc VARCHAR(40) NOT NULL,
            expires_at_utc VARCHAR(40) NOT NULL,
            last_ip VARCHAR(64) NULL,
            last_uuid VARCHAR(255) NULL,
            revision BIGINT NOT NULL CHECK (revision > 0),
            revoked BOOLEAN NOT NULL DEFAULT FALSE,
            revoked_by VARCHAR(255) NULL,
            revoked_at_utc VARCHAR(40) NULL
        );
        CREATE INDEX ix_vega_mutes_active_subject
            ON vega_mutes (revoked, subject_kind, subject_value, expires_at_utc);
        """;

    private static RelationalGlobalBanSql GlobalBanSql { get; } = new(
        """
        INSERT INTO global_bans (
            id, subject_kind, subject_value, reason, created_by,
            created_at_utc, expires_at_utc, revision, revoked, additional_ip,
            revoked_by, revoked_at_utc)
        VALUES (
            @id, @subjectKind, @subjectValue, @reason, @createdBy,
            @createdAt, @expiresAt, @revision, FALSE, @additionalIp, NULL, NULL)
        ON CONFLICT (id) DO UPDATE SET
            subject_kind = EXCLUDED.subject_kind,
            additional_ip = EXCLUDED.additional_ip,
            subject_value = EXCLUDED.subject_value,
            reason = EXCLUDED.reason,
            created_by = EXCLUDED.created_by,
            created_at_utc = EXCLUDED.created_at_utc,
            expires_at_utc = EXCLUDED.expires_at_utc,
            revision = EXCLUDED.revision,
            revoked = FALSE,
            revoked_by = NULL,
            revoked_at_utc = NULL
        WHERE EXCLUDED.revision > global_bans.revision;
        """,
        """
        INSERT INTO global_bans (
            id, revision, revoked, revoked_by, revoked_at_utc)
        VALUES (@id, @revision, TRUE, @revokedBy, @revokedAt)
        ON CONFLICT (id) DO UPDATE SET
            revision = EXCLUDED.revision,
            revoked = TRUE,
            revoked_by = EXCLUDED.revoked_by,
            revoked_at_utc = EXCLUDED.revoked_at_utc
        WHERE EXCLUDED.revision > global_bans.revision;
        """,
        """
        SELECT id, subject_kind, subject_value, reason, created_by,
               created_at_utc, expires_at_utc, revision, additional_ip, ticket_number
        FROM global_bans
        WHERE revoked = FALSE
          AND subject_kind IS NOT NULL
          AND (expires_at_utc IS NULL OR expires_at_utc > @now)
        ORDER BY created_at_utc, id;
        """);
}
