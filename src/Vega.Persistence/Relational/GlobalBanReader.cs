using System.Data.Common;
using System.Globalization;
using Vega.Contracts.Cluster.Events;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Persistence.Relational;

internal static class GlobalBanReader
{
    internal static GlobalBanCreated? FindTicket(DbConnection connection, long number)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, subject_kind, subject_value, reason, created_by, created_at_utc,
                   COALESCE(revoked_at_utc, expires_at_utc), revision, additional_ip, ticket_number
            FROM global_bans WHERE ticket_number = @ticket AND subject_kind IS NOT NULL;
            """;
        command.AddParameter("@ticket", number);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    internal static GlobalBanCreated Read(DbDataReader reader)
    {
        var kind = (GlobalBanSubjectKind)Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        if (!Enum.IsDefined(kind))
            throw new InvalidDataException(GetText($"Unknown global ban subject kind '{(int)kind}'."));
        static DateTimeOffset Date(string value) => DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return new(new(Guid.Parse(reader.GetString(0))),
            new(kind, reader.GetString(2)) { AdditionalIp = reader.IsDBNull(8) ? null : reader.GetString(8) },
            reader.GetString(3), reader.GetString(4), Date(reader.GetString(5)),
            reader.IsDBNull(6) ? null : Date(reader.GetString(6)), reader.GetInt64(7))
            { LocalTicketNumber = reader.GetInt64(9) };
    }
}
