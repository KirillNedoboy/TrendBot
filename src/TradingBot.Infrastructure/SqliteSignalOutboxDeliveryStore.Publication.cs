using Microsoft.Data.Sqlite;

namespace TradingBot.Infrastructure;

public sealed partial class SqliteSignalOutboxDeliveryStore
{
    public bool BeginPublicationAttempt(SignalOutboxLease lease, SignalOutboxDeliveryPolicy policy,
        DateTimeOffset now, string destinationHash, string opportunityId)
    {
        ValidatePublicationKey(destinationHash);
        ValidatePublicationKey(opportunityId);
        return BeginAttemptCore(lease, policy, now, destinationHash, opportunityId);
    }

    public bool OwnsPublication(string destinationHash, string opportunityId, string streamId, string signalId)
    {
        ValidatePublicationKey(destinationHash);
        ValidatePublicationKey(opportunityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(signalId);
        using SqliteConnection connection = OpenConnection();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM telegram_publication_opportunities WHERE destination_hash=$destination AND opportunity_id=$opportunity AND stream_id=$stream AND signal_id=$signal);";
        command.Parameters.AddWithValue("$destination", destinationHash);
        command.Parameters.AddWithValue("$opportunity", opportunityId);
        command.Parameters.AddWithValue("$stream", streamId);
        command.Parameters.AddWithValue("$signal", signalId);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private static bool ClaimPublication(SqliteConnection connection, SqliteTransaction transaction,
        SignalOutboxLease lease, string destinationHash, string opportunityId)
    {
        using SqliteCommand find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT stream_id,outbox_id FROM telegram_publication_opportunities WHERE destination_hash=$destination AND opportunity_id=$opportunity;";
        find.Parameters.AddWithValue("$destination", destinationHash);
        find.Parameters.AddWithValue("$opportunity", opportunityId);
        using SqliteDataReader reader = find.ExecuteReader();
        if (reader.Read()) return reader.GetString(0) == lease.StreamId && reader.GetString(1) == lease.Item.OutboxId;
        reader.Close();
        using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO telegram_publication_opportunities(destination_hash,opportunity_id,stream_id,outbox_id,signal_id) VALUES($destination,$opportunity,$stream,$outbox,$signal);";
        insert.Parameters.AddWithValue("$destination", destinationHash);
        insert.Parameters.AddWithValue("$opportunity", opportunityId);
        insert.Parameters.AddWithValue("$stream", lease.StreamId);
        insert.Parameters.AddWithValue("$outbox", lease.Item.OutboxId);
        insert.Parameters.AddWithValue("$signal", lease.Signal.Identity.SignalId);
        return insert.ExecuteNonQuery() == 1;
    }

    private static void CreatePublicationSchema(SqliteConnection connection, SqliteTransaction transaction) =>
        ExecuteNonQuery(connection, transaction, """
        CREATE TABLE telegram_publication_opportunities (
            destination_hash TEXT NOT NULL COLLATE BINARY CHECK(length(destination_hash)=64),
            opportunity_id TEXT NOT NULL COLLATE BINARY CHECK(length(opportunity_id)=64),
            stream_id TEXT NOT NULL COLLATE BINARY,
            outbox_id TEXT NOT NULL COLLATE BINARY,
            signal_id TEXT NOT NULL COLLATE BINARY CHECK(length(signal_id)=64),
            PRIMARY KEY(destination_hash,opportunity_id)
        ) WITHOUT ROWID;
        """);

    private static void ValidatePublicationKey(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != 64 || value.Any(character => !char.IsAsciiHexDigit(character)))
            throw new ArgumentException("A publication key must be a SHA-256 fingerprint.", nameof(value));
    }
}
