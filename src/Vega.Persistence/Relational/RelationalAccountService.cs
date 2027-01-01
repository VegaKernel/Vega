using static Vega.Contracts.Localization.VegaText;
using static Vega.Persistence.Relational.RelationalIdentityStore;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Vega.Contracts.Accounts;

namespace Vega.Persistence.Relational;

internal sealed class RelationalAccountService(RelationalIdentityStore store)
    : IAccountService, IAccountChangeSource, IOnlineAccountRefreshSource
{
    private const int PasswordIterations = 210_000;
    private const string AccountSelect = "SELECT a.id, a.name, a.group_name, a.last_seen_utc, a.culture, a.revision, a.registered_utc, a.last_ip, a.last_uuid, a.display_name FROM vega_accounts a";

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

    public async ValueTask<(IReadOnlyList<string> Names, int Total)> ReadGroupMembersAsync(
        string groupName, int page, int size, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 100);
        string group = NormalizeName(groupName, nameof(groupName));
        store.EnsureReady();
        await using var db = await store.OpenAsync(token).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token).ConfigureAwait(false);
        await using var count = CreateCommand(db, tx, "SELECT COUNT(*) FROM vega_accounts WHERE group_name = @group;");
        count.AddParameter("@group", group);
        int total = Convert.ToInt32(await count.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        long offset = (long)(page - 1) * size;
        if (offset >= total) return ([], total);
        await using var query = CreateCommand(db, tx,
            "SELECT COALESCE(NULLIF(display_name, ''), name) FROM vega_accounts WHERE group_name = @group ORDER BY name LIMIT @size OFFSET @offset;");
        query.AddParameter("@group", group);
        query.AddParameter("@size", size);
        query.AddParameter("@offset", offset);
        await using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        var names = new List<string>(size);
        while (await reader.ReadAsync(token).ConfigureAwait(false)) names.Add(reader.GetString(0));
        return (names.AsReadOnly(), total);
    }

    public async ValueTask<(IReadOnlyList<string> Names, int Total)> FindRelatedAccountsAsync(
        System.Net.IPAddress? address, string? uuid, int page, int size, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        if (!Vega.Contracts.Networking.ClientUuidToken.IsValid(uuid) || uuid!.Any(char.IsControl)) uuid = null;
        if (address is null && uuid is null) return ([], 0);
        store.EnsureReady();
        await using var db = await store.OpenAsync(token).ConfigureAwait(false);
        await using var query = db.CreateCommand();
        string? ip = address?.ToString();
        // Quote the entire JSON string so 192.0.2.1 cannot match 192.0.2.10.
        // Verify the candidates ordinally even on a case-insensitive MySQL collation.
        var predicates = new List<string>(2);
        if (ip is not null)
        {
            predicates.Add("last_ip = @ip OR known_ips LIKE @known");
            query.AddParameter("@ip", ip);
            query.AddParameter("@known", "%\"" + ip + "\"%");
        }
        if (uuid is not null)
        {
            predicates.Add("COALESCE(last_uuid, client_uuid) = @uuid");
            query.AddParameter("@uuid", uuid);
        }
        query.CommandText = "SELECT COALESCE(display_name, name), last_ip, known_ips, COALESCE(last_uuid, client_uuid) " +
            "FROM vega_accounts WHERE " + string.Join(" OR ", predicates) + " ORDER BY name;";
        var names = new List<string>();
        long offset = (long)(page - 1) * size;
        int total = 0;
        await using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            bool sameToken = uuid is not null && !reader.IsDBNull(3) && reader.GetString(3) == uuid;
            bool sameAddress = ip is not null && ((!reader.IsDBNull(1) && reader.GetString(1) == ip) ||
                ReadIps(reader.GetValue(2)).Contains(ip, StringComparer.Ordinal));
            if (!sameToken && !sameAddress) continue;
            if (total >= offset && names.Count < size) names.Add(reader.GetString(0));
            total++;
        }
        return (names, total);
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
            DateTimeOffset registered = DateTimeOffset.UtcNow;
            await using (DbCommand insert = CreateCommand(connection, transaction,
                "INSERT INTO vega_accounts (id, name, password_hash, group_name, culture, last_seen_utc, revision, registered_utc, display_name) " +
                "VALUES (@id, @name, @password, @group, NULL, NULL, 1, @registered, @display);"))
            {
                insert.AddParameter("@id", id);
                insert.AddParameter("@name", normalizedName);
                insert.AddParameter("@password", HashPassword(password));
                insert.AddParameter("@group", normalizedGroup);
                insert.AddParameter("@registered", registered.ToString("O", CultureInfo.InvariantCulture));
                insert.AddParameter("@display", name.Trim());
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null) =>
        MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.delete",
            static command => command.CommandText =
                "DELETE FROM vega_accounts WHERE name = @name AND revision = @revision;",
            delete: true,
            groupCheck: groupCheck,
            cancellationToken: cancellationToken);

    public ValueTask<AccountMutationResult> SetGroupAsync(
        string name,
        string groupName,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null)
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
            groupCheck: groupCheck,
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
        CancellationToken cancellationToken = default,
        AccountGroupCheck? groupCheck = null)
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
                    "UPDATE vega_accounts SET password_hash = @password, known_ips = NULL, client_uuid = NULL, revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@password", passwordHash);
            },
            groupCheck: groupCheck,
            cancellationToken: cancellationToken);
    }

    public ValueTask<AccountMutationResult> RecordLoginAsync(
        string name,
        DateTimeOffset seenAt,
        long expectedRevision,
        string actor,
        CancellationToken cancellationToken = default) => RecordLoginWithConnectionAsync(name, seenAt, expectedRevision, actor, null, null, cancellationToken);

    public async ValueTask<AccountMutationResult> RecordLoginWithConnectionAsync(string name, DateTimeOffset seenAt, long expectedRevision,
        string actor, string? ip, string? uuid, CancellationToken cancellationToken = default)
    {
        string? observedIp = System.Net.IPAddress.TryParse(ip, out var address) ? address.ToString() : null;
        string? observedUuid = uuid is { Length: > 0 and <= 255 } && !uuid.Any(char.IsControl) ? uuid : null;
        var result = await MutateAccountAsync(
            name,
            expectedRevision,
            actor,
            "account.login",
            command =>
            {
                command.CommandText =
                    "UPDATE vega_accounts SET last_seen_utc = @seen, last_ip = COALESCE(@ip, last_ip), last_uuid = COALESCE(@uuid, last_uuid), revision = revision + 1 " +
                    "WHERE name = @name AND revision = @revision;";
                command.AddParameter("@seen", seenAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                command.AddParameter("@ip", observedIp);
                command.AddParameter("@uuid", observedUuid);
            },
            cancellationToken: cancellationToken,
            afterUpdate: async (connection, transaction, account, token) =>
            {
                if (observedIp is null || !Vega.Contracts.Networking.ClientUuidToken.IsValid(uuid) || uuid!.Any(char.IsControl)) return;
                await using var read = CreateCommand(connection, transaction, "SELECT known_ips FROM vega_accounts WHERE id = @id;");
                read.AddParameter("@id", account.Id.Value);
                object? stored = await read.ExecuteScalarAsync(token).ConfigureAwait(false);
                var ips = ReadIps(stored).Where(value => value != observedIp).Append(observedIp).TakeLast(100).ToArray();
                await using var write = CreateCommand(connection, transaction,
                    "UPDATE vega_accounts SET known_ips = @ips, client_uuid = @uuid WHERE id = @id;");
                write.AddParameter("@id", account.Id.Value);
                write.AddParameter("@ips", System.Text.Json.JsonSerializer.Serialize(ips));
                write.AddParameter("@uuid", uuid);
                await write.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        // Release the identity writer before waiting so other commits can share this refresh.
        if (result.Succeeded && result.After is { } login && Refresh is { } refresh &&
            !await refresh.IncludeLoginAsync(login).ConfigureAwait(false))
            return new(false, "account.session-changed", result.Before);
        return result;
    }

    private static string[] ReadIps(object? raw) => raw is string json
        ? System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [] : [];

    public ValueTask<bool> IsKnownConnectionAsync(AccountSnapshot account, string ip, string uuid,
        CancellationToken cancellationToken = default) => MatchConnectionAsync(account, ip, uuid, false, cancellationToken);

    public ValueTask<bool> IsKnownIpv4NetworkAsync(AccountSnapshot account, string ip, string uuid,
        CancellationToken cancellationToken = default) => MatchConnectionAsync(account, ip, uuid, true, cancellationToken);

    private async ValueTask<bool> MatchConnectionAsync(AccountSnapshot account, string ip, string uuid,
        bool network, CancellationToken cancellationToken)
    {
        IPNetwork range = default;
        if (network)
        {
            if (!IPAddress.TryParse(ip, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                !Vega.Contracts.Networking.ClientUuidToken.IsValid(uuid) || uuid.Any(char.IsControl)) return false;
            byte[] bytes = address.GetAddressBytes();
            bytes[2] = bytes[3] = 0;
            range = new IPNetwork(new IPAddress(bytes), 16);
        }
        await using var connection = await store.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT client_uuid, known_ips FROM vega_accounts WHERE id = @id AND revision = @revision;";
        read.AddParameter("@id", account.Id.Value);
        read.AddParameter("@revision", account.Revision);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0) ||
            !string.Equals(uuid, reader.GetString(0), StringComparison.Ordinal)) return false;
        var known = ReadIps(reader.GetValue(1));
        if (!network) return known.Contains(ip, StringComparer.Ordinal);

        // Only canonical IPv4 prefixes can match. Do not confuse 10.1.* with 10.10.*.
        foreach (string value in known)
            if (IPAddress.TryParse(value, out var previous) &&
                previous.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && range.Contains(previous))
                return true;
        return false;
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
        AccountGroupCheck? groupCheck = null,
        CancellationToken cancellationToken = default,
        Func<DbConnection, DbTransaction, AccountSnapshot, CancellationToken, ValueTask>? afterUpdate = null)
    {
        string normalized = NormalizeName(name, nameof(name));
        ValidateRevision(expectedRevision);
        ValidateActor(actor);
        return await WriteAccountAsync(actor, async (connection, transaction) =>
        {
            // Take the same row lock as a grant before the first read, including under MySQL repeatable read.
            if (groupCheck is { } check)
            {
                await RelationalRoleLeaseService.LockAccountAsync(connection, transaction, check.AccountId, cancellationToken).ConfigureAwait(false);
                var lease = await RelationalRoleLeaseService.FindCurrentAsync(connection, transaction, check.AccountId, cancellationToken).ConfigureAwait(false);
                if (!RelationalRoleLeaseService.Matches(lease, check))
                    return new AccountMutationResult(false, "role-lease.revision-conflict");
            }
            AccountSnapshot? before = await FindAccountAsync(connection, transaction, normalized, cancellationToken)
                .ConfigureAwait(false);
            if (before is null)
            {
                return new AccountMutationResult(false, "account.not-found");
            }

            if (before.Revision != expectedRevision || groupCheck is { } observed && before.Id != observed.AccountId)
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
                if (result.Before is { } before && before.GroupName != result.After?.GroupName)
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
        foreach (var read in Delegate.EnumerateInvocationList(readers))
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
