using static Vega.Contracts.Localization.VegaText;
using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Vega.Persistence.Relational;

internal sealed class RelationalIdentityStore(
    Func<DbConnection> open,
    Func<CancellationToken, ValueTask<DbConnection>> openAsync,
    Action ensureReady)
{
    public Func<DbConnection> Open { get; } = open;
    public Func<CancellationToken, ValueTask<DbConnection>> OpenAsync { get; } = openAsync;
    public Action EnsureReady { get; } = ensureReady;
    private readonly SemaphoreSlim mutations = new(1, 1);

    // Keep post-commit notifications in write order across accounts and groups.
    internal async ValueTask<T> WriteAsync<T>(
        Func<DbConnection, DbTransaction, ValueTask<T>> write,
        Func<T, bool> succeeded,
        Action<T> committed,
        CancellationToken token,
        IsolationLevel isolation = IsolationLevel.Unspecified)
    {
        EnsureReady();
        await mutations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            T result;
            await using (var connection = await OpenAsync(token).ConfigureAwait(false))
            await using (var transaction = await connection.BeginTransactionAsync(isolation, token).ConfigureAwait(false))
            {
                result = await write(connection, transaction).ConfigureAwait(false);
                if (!succeeded(result)) return result;
                await transaction.CommitAsync(token).ConfigureAwait(false);
            }
            // Refresh and observers may need the same pool, including a pool of size one.
            committed(result);
            return result;
        }
        finally
        {
            mutations.Release();
        }
    }

    internal static void Publish<T>(Action<T>? listeners, T change)
    {
        if (listeners is null) return;
        foreach (var listener in Delegate.EnumerateInvocationList(listeners))
            try { listener(change); } catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Identity observation callback failed.")); }
    }

    internal static async ValueTask<bool> GroupExistsAsync(
        DbConnection connection,
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken)
    {
        await using DbCommand command = CreateCommand(connection, transaction,
            "SELECT COUNT(*) FROM vega_groups WHERE name = @name;");
        command.AddParameter("@name", name);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) == 1;
    }

    internal static async ValueTask WriteAuditAsync(
        DbConnection connection,
        DbTransaction transaction,
        string actor,
        string operation,
        string target,
        long beforeRevision,
        long afterRevision,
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
        command.AddParameter("@before", beforeRevision);
        command.AddParameter("@after", afterRevision);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static DbCommand CreateCommand(
        DbConnection connection,
        DbTransaction? transaction,
        string sql)
    {
        DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static string NormalizeName(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        string normalized = value.Trim();
        if (normalized.Length > 255)
        {
            throw new ArgumentOutOfRangeException(parameterName, GetText("Value must not exceed 255 characters."));
        }

        return normalized.ToLowerInvariant();
    }

    internal static void ValidateActor(string actor) => _ = NormalizeName(actor, nameof(actor));

    internal static void ValidateRevision(long revision)
    {
        if (revision <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(revision));
        }
    }
}
