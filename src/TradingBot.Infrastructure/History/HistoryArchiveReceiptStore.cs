using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed partial class SqliteHistoryStore
{
    internal SemaphoreSlim ArchiveGate { get; } = new(1, 1);
    internal HistoryPaths ArchivePaths => paths;

    internal void RequireArchiveAccess(HistoryArchiveKey key, CancellationToken cancellationToken)
    {
        RequireWriter(cancellationToken);
        policy.RequireAllowed(key.Series, key.Range);
        if (key.Series.Interval.CountBars(key.Range) > paths.Options.MaximumSnapshotBars)
            throw new InvalidOperationException("History snapshot/coverage budget must cover one complete archive period.");
    }

    public HistoryArchiveReceipt? GetArchiveReceipt(HistoryArchiveKey key)
    {
        RequireOpen(); policy.RequireAllowed(key.Series, key.Range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteCommand command = HistorySchema.Command(connection, null,
            "SELECT r.id,r.body,r.checksum,length(CAST(r.body AS BLOB)) FROM history_archive_latest l JOIN history_archive_receipts r ON r.id=l.receipt WHERE l.key_id=$key",
            ("$key", key.Identity));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? DecodeArchiveReceipt(reader, key) : null;
    }

    internal HistoryArchiveReceipt? FindArchiveContent(HistoryArchiveKey key, string sha256)
    {
        policy.RequireAllowed(key.Series, key.Range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteCommand command = HistorySchema.Command(connection, null,
            "SELECT id,body,checksum,length(CAST(body AS BLOB)) FROM history_archive_receipts WHERE key_id=$key AND hash=$hash AND state='Verified' ORDER BY checked,id LIMIT 1",
            ("$key", key.Identity), ("$hash", sha256));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? DecodeArchiveReceipt(reader, key) : null;
    }

    internal void SaveArchiveReceipt(HistoryArchiveReceipt receipt, CancellationToken cancellationToken)
    {
        RequireArchiveAccess(receipt.Key, cancellationToken);
        ValidateArchiveReceipt(receipt);
        string body = HistoryCodec.Encode(receipt, paths.Options.MaximumRecordBytes);
        string id = receipt.Identity;
        using SqliteConnection connection = HistorySchema.Open(paths, true);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        using (SqliteCommand current = HistorySchema.Command(connection, transaction,
            "SELECT r.checked FROM history_archive_latest l JOIN history_archive_receipts r ON r.id=l.receipt WHERE l.key_id=$key", ("$key", receipt.Key.Identity)))
        {
            object? previous = current.ExecuteScalar();
            if (previous is long at && receipt.CheckedAt.UtcTicks < at) throw new InvalidOperationException("Archive check clock moved backwards.");
        }
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_series VALUES($id,$body) ON CONFLICT DO NOTHING",
            ("$id", receipt.Key.Series.Identity), ("$body", HistoryCodec.Encode(receipt.Key.Series, paths.Options.MaximumRecordBytes)));
        HistorySchema.Execute(connection, transaction,
            "INSERT INTO history_archive_receipts VALUES($id,$key,$series,$start,$end,$checked,$state,$hash,$body,$checksum) ON CONFLICT DO NOTHING",
            ("$id", id), ("$key", receipt.Key.Identity), ("$series", receipt.Key.Series.Identity), ("$start", receipt.Key.Range.StartUtc.UtcTicks),
            ("$end", receipt.Key.Range.EndExclusiveUtc.UtcTicks), ("$checked", receipt.CheckedAt.UtcTicks), ("$state", receipt.State.ToString()),
            ("$hash", (object?)receipt.Sha256 ?? DBNull.Value), ("$body", body), ("$checksum", id));
        HistorySchema.Execute(connection, transaction,
            "INSERT INTO history_archive_latest VALUES($key,$id) ON CONFLICT(key_id) DO UPDATE SET receipt=excluded.receipt",
            ("$key", receipt.Key.Identity), ("$id", id));
        cancellationToken.ThrowIfCancellationRequested(); transaction.Commit();
    }

    public HistoryCoverageReceipt CurrentArchiveCoverage(HistoryArchiveKey key, CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(key.Series, key.Range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        HistoryCoverage coverage = CalculateCoverage(connection, transaction, key.Series, key.Range, null, cancellationToken);
        return new(key.Series, key.Range, Generation(connection, transaction), null, coverage.ExpectedBars, coverage.ActualBars, coverage.State, coverage.Issues);
    }

    internal static string ArchiveContentId(HistoryArchiveKey key, string hash, DateTimeOffset retrievedAt) =>
        HistoryCodec.Hash(CoreJsonSerializer.Serialize(new { Version = BinanceHistoryArchiveParser.Version, Key = key.Identity, Hash = hash, RetrievedAt = retrievedAt }));

    private HistoryArchiveReceipt DecodeArchiveReceipt(SqliteDataReader reader, HistoryArchiveKey key)
    {
        if (reader.GetInt64(3) > paths.Options.MaximumRecordBytes) throw new InvalidDataException("Archive receipt exceeds its byte budget.");
        HistoryArchiveReceipt receipt = HistoryCodec.Decode<HistoryArchiveReceipt>(reader.GetString(1), reader.GetString(2), paths.Options.MaximumRecordBytes);
        if (receipt.Identity != reader.GetString(0) || receipt.Key != key) throw new InvalidDataException("Archive receipt key/hash mismatch.");
        ValidateArchiveReceipt(receipt);
        return receipt;
    }

    private static void ValidateArchiveReceipt(HistoryArchiveReceipt receipt)
    {
        if (receipt.Version != BinanceHistoryArchiveParser.Version || !Enum.IsDefined(receipt.State)
            || string.IsNullOrWhiteSpace(receipt.ApprovalId) || string.IsNullOrWhiteSpace(receipt.TermsVersion)
            || receipt.ResponseStage is not ("checksum" or "archive")) throw new InvalidDataException("Unsupported archive receipt contract.");
        HistoryCodec.RequireHash(receipt.AccessPolicyId);
        if (receipt.State == HistoryArchiveState.Missing404)
        {
            if (receipt.RetryAt is null || receipt.RetryAt <= receipt.CheckedAt || receipt.ContentId is not null || receipt.RetrievedAt is not null
                || receipt.CompressedBytes != 0 || receipt.CsvBytes != 0 || receipt.RowCount != 0)
                throw new InvalidDataException("Invalid temporary 404 receipt.");
        }
        else
        {
            if (receipt.Sha256 is null || receipt.ContentId is null || receipt.RetrievedAt is null || receipt.RetrievedAt > receipt.CheckedAt
                || receipt.RetryAt is not null || receipt.CompressedBytes <= 0 || receipt.CsvBytes <= 0 || receipt.RowCount <= 0
                || receipt.RowCount > receipt.Key.Series.Interval.CountBars(receipt.Key.Range) || receipt.Checksum is null
                || receipt.ResponseStage != "archive") throw new InvalidDataException("Incomplete verified archive receipt.");
            HistoryCodec.RequireHash(receipt.Sha256);
            if (receipt.ContentId != ArchiveContentId(receipt.Key, receipt.Sha256, receipt.RetrievedAt.Value))
                throw new InvalidDataException("Archive content identity mismatch.");
        }
    }
}
