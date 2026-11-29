using static Vega.Contracts.Localization.VegaText;
using static Vega.Persistence.Relational.RelationalIdentityStore;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Vega.Contracts.Accounts;

namespace Vega.Persistence.Relational;

internal sealed class RelationalAccountService(RelationalIdentityStore store)
    : IAccountService, IAccountChangeSource, IOnlineAccountRefreshSource
{
    private const int PasswordIterations = 210_000;
    private const string AccountSelect = "SELECT a.id, a.name, a.group_name, a.last_seen_utc, a.culture, a.revision, m.registered_utc, m.last_ip, m.last_uuid, p.display_name FROM vega_accounts a LEFT JOIN vega_account_metadata m ON a.id = m.account_id LEFT JOIN vega_account_login_profile p ON p.account_id = a.id";

    public event Action<AccountChange>? AccountChanged;
    public event Func<IReadOnlyList<AccountSnapshot>>? OnlineAccountsRequested;

    public IReadOnlyList<AccountSnapshot> SnapshotAccounts()
    {
        store.EnsureReady();
        using DbConnection connection = store.Open();
        using DbCommand command = connection.CreateCommand();
        command.CommandText =
            AccountSelect + " ORDER BY a.name;";
        using DbDataReader reader = command.ExecuteReader();
        var accounts = new List<AccountSnapshot>();
        while (reader.Read())
        {
            accounts.Add(ReadAccount(reader));
        }

        return accounts.AsReadOnly();
    }

    public async ValueTask<(IReadOnlyList<AccountSnapshot> Accounts, int Total)> ReadPageAsync(int page, int size, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        store.EnsureReady();
        await using var connection = await store.OpenAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token).ConfigureAwait(false);
        await using var count = CreateCommand(connection, transaction, "SELECT COUNT(*) FROM vega_accounts;");
        int total = Convert.ToInt32(await count.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        long offset = (long)(page - 1) * size;
        if (offset >= total) return ([], total);
        await using var command = CreateCommand(connection, transaction, AccountSelect + " ORDER BY a.name LIMIT @size OFFSET @offset;");
        command.AddParameter("@size", size);
        command.AddParameter("@offset", offset);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var entries = new List<AccountSnapshot>();
        while (await reader.ReadAsync(token).ConfigureAwait(false)) entries.Add(ReadAccount(reader));
        return (entries, total);
    }

    public async ValueTask<AccountSnapshot?> FindByNameAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        store.EnsureReady();
        await using DbConnection connection = await store.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await FindAccountAsync(connection, null, name, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AccountSnapshot?> FindByIdAsync(AccountId id, CancellationToken cancellationToken = default)
    {
        store.EnsureReady();
        await using var connection = await store.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = AccountSelect + " WHERE a.id = @id;";
        command.AddParameter("@id", id.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    public async ValueTask<AccountMutationResult> CreateAsync(
        string name,
        string password,
        string groupName,
        string actor,
        CancellationToken cancellationToken = default)
    {
        string normalizedName = NormalizeName(name, nameof(name));
        string normalizedGroup = NormalizeName(groupName, nameof(groupName));
        ValidatePassword(password);
        ValidateActor(actor);
        return await WriteAccountAsync(actor, async (connection, transaction) =>
        {
            if (await FindAccountAsync(connection, transaction, normalizedName, cancellationToken)
                    .ConfigureAwait(false) is not null)
            {
                return new AccountMutationResult(false, "account.exists");
            }

            if (!await GroupExistsAsync(connection, transaction, normalizedGroup, cancellationToken)
                    .ConfigureAwait(false))
            {
                return new AccountMutationResult(false, "group.not-found");
            }

            int id = await AllocateAccountIdAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false);
            await using (DbCommand insert = CreateCommand(connection, transaction,
                "INSERT INTO vega_accounts (id, name, password_hash, group_name, culture, last_seen_utc, revision) " +
                "VALUES (@id, @name, @password, @group, NULL, NULL, 1);"))
            {
                insert.AddParameter("@id", id);
                insert.AddParameter("@name", normalizedName);
                insert.AddParameter("@password", HashPassword(password));
                insert.AddParameter("@group", normalizedGroup);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            DateTimeOffset registered = DateTimeOffset.UtcNow;
            await using (DbCommand metadata = CreateCommand(connection, transaction, "INSERT INTO vega_account_metadata (account_id, registered_utc) VALUES (@id, @registered);"))
            {
                metadata.AddParameter("@id", id);
                metadata.AddParameter("@registered", registered.ToString("O", CultureInfo.InvariantCulture));
                await metadata.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await using (DbCommand profile = CreateCommand(connection, transaction,
                "INSERT INTO vega_account_login_profile (account_id, display_name) VALUES (@id, @name);"))
            {
                profile.AddParameter("@id", id);
                profile.AddParameter("@name", name.Trim());
                await profile.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            AccountSnapshot after = new(new AccountId(id), normalizedName, normalizedGroup, null)
            {
                Revision = 1,
                DisplayName = name.Trim(),
                RegisteredUtc = registered
            };
            await WriteAuditAsync(
                connection,
                transaction,
                actor,
                "account.create",
                normalizedName,
                0,
                1,
                cancellationToken).ConfigureAwait(false);
            return new AccountMutationResult(true, "account.created", After: after);
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<AccountMutationResult> DeleteAsync(
        string name,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) =>
        MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.delete",
            static command => command.CommandText =
                "DELETE FROM vega_accounts WHERE name = @name AND revision = @revision;",
            delete: true,
            cancellationToken: cancellationToken);

    public ValueTask<AccountMutationResult> SetGroupAsync(
        string name,
        string groupName,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default)
    {
        string normalizedGroup = NormalizeName(groupName, nameof(groupName));
        return MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.group",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_accounts SET group_name = @group, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@group", normalizedGroup);
            },
            requiredGroup: normalizedGroup,
            cancellationToken: cancellationToken);
    }

    public ValueTask<AccountMutationResult> SetCultureAsync(
        string name,
        string? culture,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default)
    {
        string? normalizedCulture = string.IsNullOrWhiteSpace(culture)
            ? null
            : CultureInfo.GetCultureInfo(culture.Trim()).Name;
        return MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.culture",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_accounts SET culture = @culture, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@culture", normalizedCulture);
            },
            cancellationToken: cancellationToken);
    }

    public ValueTask<AccountMutationResult> ChangePasswordAsync(
        string name,
        string password,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ValidatePassword(password);
        string passwordHash = HashPassword(password);
        return MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.password",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_accounts SET password_hash = @password, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@password", passwordHash);
            },
            cancellationToken: cancellationToken,
            afterUpdate: async (connection, transaction, account, token) =>
            {
                await using var clear = CreateCommand(connection, transaction,
                    "UPDATE vega_account_login_profile SET known_ips = NULL, client_uuid = NULL WHERE account_id = @id;");
                clear.AddParameter("@id", account.Id.Value);
                await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            });
    }

    public ValueTask<AccountMutationResult> RecordLoginAsync(
        string name,
        DateTimeOffset seenAt,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) => RecordLoginWithConnectionAsync(name, seenAt, expectedRevision, actor, null, null, cancellationToken);

    public ValueTask<AccountMutationResult> RecordLoginWithConnectionAsync(string name, DateTimeOffset seenAt, long expectedRevision,
        string actor, string? ip, string? uuid, CancellationToken cancellationToken = default) =>
        MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.login",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_accounts SET last_seen_utc = @seen, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@seen", seenAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            },
            cancellationToken: cancellationToken,
            afterUpdate: async (connection, transaction, account, token) =>
            {
                if (ip is null && uuid is null) return;
                await using DbCommand exists = CreateCommand(connection, transaction, "SELECT COUNT(*) FROM vega_account_metadata WHERE account_id = @id;");
                exists.AddParameter("@id", account.Id.Value);
                bool present = Convert.ToInt32(await exists.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
                await using DbCommand metadata = CreateCommand(connection, transaction, present
                    ? "UPDATE vega_account_metadata SET last_ip = COALESCE(@ip, last_ip), last_uuid = COALESCE(@uuid, last_uuid) WHERE account_id = @id;"
                    : "INSERT INTO vega_account_metadata (account_id, last_ip, last_uuid) VALUES (@id, @ip, @uuid);");
                metadata.AddParameter("@id", account.Id.Value);
                metadata.AddParameter("@ip", System.Net.IPAddress.TryParse(ip, out var address) ? address.ToString() : null);
                metadata.AddParameter("@uuid", uuid is { Length: > 0 and <= 255 } && !uuid.Any(char.IsControl) ? uuid : null);
                await metadata.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (address is null || !Vega.Contracts.Networking.ClientUuidToken.IsValid(uuid) || uuid!.Any(char.IsControl)) return;
                await using var read = CreateCommand(connection, transaction, "SELECT known_ips FROM vega_account_login_profile WHERE account_id = @id;");
                read.AddParameter("@id", account.Id.Value);
                object? stored = await read.ExecuteScalarAsync(token).ConfigureAwait(false);
                var ips = ReadIps(stored).Where(value => value != address.ToString()).Append(address.ToString()).TakeLast(100).ToArray();
                await using var write = CreateCommand(connection, transaction, stored is null
                    ? "INSERT INTO vega_account_login_profile (account_id, display_name, known_ips, client_uuid) VALUES (@id, @name, @ips, @uuid);"
                    : "UPDATE vega_account_login_profile SET known_ips = @ips, client_uuid = @uuid WHERE account_id = @id;");
                if (stored is null) write.AddParameter("@name", account.DisplayName);
                write.AddParameter("@id", account.Id.Value);
                write.AddParameter("@ips", System.Text.Json.JsonSerializer.Serialize(ips));
                write.AddParameter("@uuid", uuid);
                await write.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            });

    private static string[] ReadIps(object? raw) => raw is string json
        ? System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [] : [];

    public async ValueTask<bool> IsKnownConnectionAsync(AccountSnapshot account, string ip, string uuid,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await store.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT p.client_uuid, p.known_ips FROM vega_account_login_profile p JOIN vega_accounts a ON a.id = p.account_id WHERE a.id = @id AND a.revision = @revision;";
        read.AddParameter("@id", account.Id.Value);
        read.AddParameter("@revision", account.Revision);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0) &&
            string.Equals(uuid, reader.GetString(0), StringComparison.Ordinal) && ReadIps(reader.GetValue(1)).Contains(ip, StringComparer.Ordinal);
    }

    public async ValueTask<bool> VerifyPasswordAsync(
        string name,
        string password,
        CancellationToken cancellationToken = default)
    {
        store.EnsureReady();
        await using DbConnection connection = await store.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = "SELECT password_hash FROM vega_accounts WHERE name = @name;";
        string normalized = NormalizeName(name, nameof(name));
        command.AddParameter("@name", normalized);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (value is not string hash) return false;
        if (!LegacyPasswordHash.IsSupported(hash)) return VerifyPassword(password, hash);
        if (!LegacyPasswordHash.Verify(password, hash)) return false;

        // Same logical credential: replace only the original verified encoding, never a concurrent reset.
        await using DbCommand upgrade = connection.CreateCommand();
        upgrade.CommandText = "UPDATE vega_accounts SET password_hash = @upgraded WHERE name = @name AND password_hash = @original;";
        upgrade.AddParameter("@upgraded", HashPassword(password));
        upgrade.AddParameter("@name", normalized);
        upgrade.AddParameter("@original", hash);
        if (await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1) return true;
        // Another login may have upgraded the same credential, or an operator may have reset it.
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string current && VerifyPassword(password, current);
    }

    private async ValueTask<AccountMutationResult> MutateAccountAsync(
        string name,
        long expectedRevision,
        string actor,
        string operation,
        Action<DbCommand> configure,
        bool delete = false,
        string? requiredGroup = null,
        CancellationToken cancellationToken = default,
        Func<DbConnection, DbTransaction, AccountSnapshot, CancellationToken, ValueTask>? afterUpdate = null)
    {
        string normalized = NormalizeName(name, nameof(name));
        ValidateRevision(expectedRevision);
        ValidateActor(actor);
        return await WriteAccountAsync(actor, async (connection, transaction) =>
        {
            AccountSnapshot? before = await FindAccountAsync(connection, transaction, normalized, cancellationToken)
                .ConfigureAwait(false);
            if (before is null)
            {
                return new AccountMutationResult(false, "account.not-found");
            }

            if (before.Revision != expectedRevision)
            {
                return new AccountMutationResult(false, "account.revision-conflict", before);
            }

            if (requiredGroup is not null &&
                !await GroupExistsAsync(connection, transaction, requiredGroup, cancellationToken).ConfigureAwait(false))
            {
                return new AccountMutationResult(false, "group.not-found", before);
            }

            await using DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            configure(command);
            command.AddParameter("@name", normalized);
            command.AddParameter("@revision", expectedRevision);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                return new AccountMutationResult(false, "account.revision-conflict", before);
            }

            if (afterUpdate is not null) await afterUpdate(connection, transaction, before, cancellationToken).ConfigureAwait(false);
            AccountSnapshot? after = delete ? null :
                await FindAccountAsync(connection, transaction, normalized, cancellationToken).ConfigureAwait(false);
            await WriteAuditAsync(connection, transaction, actor, operation, normalized,
                    before.Revision, after?.Revision ?? checked(before.Revision + 1), cancellationToken)
                .ConfigureAwait(false);
            return new AccountMutationResult(true, operation, before, after);
        }, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<AccountMutationResult> WriteAccountAsync(string actor,
        Func<DbConnection, DbTransaction, ValueTask<AccountMutationResult>> write, CancellationToken token) =>
        store.WriteAsync(write, static result => result.Succeeded,
            result =>
            {
                if (result.Code == "account.login" && result.After is { } login)
                    Refresh?.IncludeLogin(login);
                else if (result.Before is { } before && before.GroupName != result.After?.GroupName)
                    Refresh?.AfterMutation(result.After ?? before);
                Publish(AccountChanged, new AccountChange(result.Code, actor, result.Before, result.After));
            }, token);

    private static async ValueTask<AccountSnapshot?> FindAccountAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string name,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, transaction,
            AccountSelect + " WHERE a.name = @name;");
        command.AddParameter("@name", NormalizeName(name, nameof(name)));
        await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadAccount(reader) : null;
    }

    private static AccountSnapshot ReadAccount(DbDataReader reader) =>
        new(
            new AccountId(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture)),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : ParseTime(reader.GetString(3)))
        {
            Culture = reader.IsDBNull(4) ? null : reader.GetString(4),
            Revision = Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
            RegisteredUtc = reader.IsDBNull(6) ? null : ParseTime(reader.GetString(6)),
            DisplayName = reader.IsDBNull(9) ? reader.GetString(1) : reader.GetString(9),
            LastKnownIp = reader.IsDBNull(7) ? null : reader.GetString(7),
            LastKnownUuid = reader.IsDBNull(8) ? null : reader.GetString(8)
        };

    private static async ValueTask<int> AllocateAccountIdAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            int candidate = RandomNumberGenerator.GetInt32(1, int.MaxValue);
            await using DbCommand command = CreateCommand(connection, transaction,
                "SELECT COUNT(*) FROM vega_accounts WHERE id = @id;");
            command.AddParameter("@id", candidate);
            if (Convert.ToInt32(
                    await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture) == 0)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(GetText("Unable to allocate a stable account identifier."));
    }

    private static string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            PasswordIterations,
            HashAlgorithmName.SHA256,
            32);
        return $"pbkdf2-sha256${PasswordIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string encoded)
    {
        string[] parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations))
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expected = Convert.FromBase64String(parts[3]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void ValidatePassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        if (password.Length < 8 || password.Length > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(password), GetText("Password length must be between 8 and 1024 characters."));
        }
    }

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.ParseExact(
            value,
            "O",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    internal AuthorizationSnapshotRefresh? Refresh;
    internal Dictionary<AccountId, AccountSnapshot?> GetOnlineAccounts()
    {
        if (OnlineAccountsRequested is not { } readers) return [];
        var online = new Dictionary<AccountId, AccountSnapshot?>();
        foreach (Func<IReadOnlyList<AccountSnapshot>> read in readers.GetInvocationList())
            foreach (var account in read()) online.TryAdd(account.Id, account);
        return online;
    }

    internal static List<AccountChange> ReadOnlineChanges(DbConnection db, DbTransaction tx,
        Dictionary<AccountId, AccountSnapshot?> online, out Dictionary<AccountId, string> membership)
    {
        membership = new(online.Count);
        if (online.Count == 0) return [];
        using var query = CreateCommand(db, tx, "");
        var parameters = new List<string>(online.Count);
        foreach (var id in online.Keys)
        {
            string parameter = "@id" + parameters.Count;
            query.AddParameter(parameter, id.Value);
            parameters.Add(parameter);
        }
        query.CommandText = AccountSelect + " WHERE a.id IN (" + string.Join(',', parameters) + ")";
        var changes = new List<AccountChange>();
        using (var rows = query.ExecuteReader())
            while (rows.Read())
            {
                var current = ReadAccount(rows);
                membership[current.Id] = current.GroupName;
                if (online.Remove(current.Id, out var before) && before is not null && current.Revision > before.Revision)
                    changes.Add(new("account.refreshed", "database", before, current));
            }
        foreach (var before in online.Values)
        {
            if (before is null) continue;
            changes.Add(new("account.deleted", "database", before, null));
        }
        return changes;
    }

    internal void PublishOnlineChanges(List<AccountChange> changes)
    {
        foreach (var change in changes) Publish(AccountChanged, change);
    }

    internal static async ValueTask<List<AccountSnapshot>> ReadGroupMembersAsync(
        DbConnection db, DbTransaction tx, string group, CancellationToken token)
    {
        using var command = CreateCommand(db, tx, AccountSelect + " WHERE a.group_name = @group");
        command.AddParameter("@group", group);
        var members = new List<AccountSnapshot>();
        using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await rows.ReadAsync(token).ConfigureAwait(false)) members.Add(ReadAccount(rows));
        return members;
    }

    internal void OnGroupRenamed(string actor, AccountSnapshot before, string newName) =>
        Publish(AccountChanged, new AccountChange("account.group", actor, before,
            before with { GroupName = newName, Revision = before.Revision + 1 }));
}
