using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryResolutionReceipt(string Version, string Id, HistoryBarKey Key, string PreviousRevision,
    string AcceptedRevision, string Reason, DateTimeOffset ResolvedAtUtc, long Generation, string[] ReviewedRevisions);
public sealed record HistorySourceResolutionApproval(string Version, string ApprovalId, DateTimeOffset ApprovedAt);

public sealed partial class SqliteHistoryStore
{
    public HistoryCoverage ReadCurrentCoverage(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(series, range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        return CalculateCoverage(connection, transaction, series, range, null, cancellationToken);
    }
    public ImmutableValueList<HistoryBarKey> ReadUnresolvedConflicts(MarketSeriesKey series, HistoryTimeRange range,
        CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(series, range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        List<HistoryBarKey> unresolved = [];
        foreach (HistoryBarKey key in ConflictKeys(connection, transaction, series, range))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string chosen = AcceptedHash(connection, transaction, key);
            if (CoveringResolution(connection, transaction, key, chosen, RevisionHashes(connection, transaction, key), null) is null) unresolved.Add(key);
        }
        return new(unresolved);
    }

    public ImmutableValueList<HistoryResolutionReceipt> ReadResolutionEvidence(MarketSeriesKey series, HistoryTimeRange range,
        CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(series, range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        List<HistoryResolutionReceipt> evidence = [];
        foreach (HistoryBarKey key in ConflictKeys(connection, transaction, series, range))
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryResolutionReceipt? receipt = CoveringResolution(connection, transaction, key, AcceptedHash(connection, transaction, key),
                RevisionHashes(connection, transaction, key), null);
            if (receipt is not null) evidence.Add(receipt);
        }
        return new(evidence);
    }

    public void ResolveRestConflicts(MarketSeriesKey series, HistoryTimeRange range, HistorySourceResolutionApproval approval,
        DateTimeOffset resolvedAtUtc, CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken); policy.RequireAllowed(series, range);
        if (approval.Version != "official-rest-priority-v1" || string.IsNullOrWhiteSpace(approval.ApprovalId)
            || approval.ApprovedAt > resolvedAtUtc) throw new ArgumentException("Explicit source resolution approval is required.", nameof(approval));
        List<HistoryBarKey> keys;
        using (SqliteConnection connection = HistorySchema.Open(paths, false))
        using (SqliteTransaction transaction = connection.BeginTransaction(deferred: true)) keys = ConflictKeys(connection, transaction, series, range);
        foreach (HistoryBarKey key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryBarRevision[] variants = ReadRevisions(key, cancellationToken).ToArray();
            HistoryBarRevision[] rest = variants.Where(b => b.Sources.Any(s => s.Kind == HistorySourceKind.Rest)).ToArray();
            if (rest.Length != 1 || !variants.Any(b => b.Sources.Any(s => s.Kind == HistorySourceKind.Archive))
                || variants.Any(b => !b.Sources.Any(s => s.Kind is HistorySourceKind.Archive or HistorySourceKind.Rest)))
                throw new InvalidDataException("Owner REST priority does not resolve multiple REST values or a conflict without archive/REST evidence.");
            string[] reviewed = variants.Select(b => b.RevisionHash).Order(StringComparer.Ordinal).ToArray();
            string chosen = rest[0].RevisionHash;
            HistoryResolutionReceipt? covered;
            string previous;
            using (SqliteConnection connection = HistorySchema.Open(paths, false))
            using (SqliteTransaction transaction = connection.BeginTransaction(deferred: true))
            {
                previous = AcceptedHash(connection, transaction, key);
                covered = CoveringResolution(connection, transaction, key, previous, reviewed, null);
            }
            if (covered is null || covered.AcceptedRevision != chosen)
            {
                string id = HistoryCodec.Hash(CoreJsonSerializer.Serialize(new { Version = approval.Version, approval.ApprovalId, Key = key, Chosen = chosen, Reviewed = reviewed }));
                Resolve(id, key, previous, chosen, approval.Version + "/approval=" + approval.ApprovalId, resolvedAtUtc, cancellationToken);
                using SqliteConnection connection = HistorySchema.Open(paths, false);
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
                covered = CoveringResolution(connection, transaction, key, chosen, reviewed, null)
                    ?? throw new InvalidDataException("Committed resolution evidence is unavailable.");
            }
            SaveEvidence("source-resolutions", CoreJsonSerializer.Serialize(covered), cancellationToken);
        }
    }

    private List<HistoryBarKey> ConflictKeys(SqliteConnection connection, SqliteTransaction transaction, MarketSeriesKey series, HistoryTimeRange range)
    {
        using SqliteCommand command = HistorySchema.Command(connection, transaction,
            "SELECT open FROM history_revisions WHERE series=$series AND open >=$start AND open <$end GROUP BY open HAVING count(*)>1 ORDER BY open LIMIT $limit",
            ("$series", series.Identity), ("$start", range.StartUtc.UtcTicks), ("$end", range.EndExclusiveUtc.UtcTicks), ("$limit", paths.Options.MaximumSnapshotBars + 1));
        using SqliteDataReader reader = command.ExecuteReader(); List<HistoryBarKey> keys = [];
        while (reader.Read())
        {
            if (keys.Count == paths.Options.MaximumSnapshotBars) throw new InvalidDataException("Conflict metadata exceeds its row budget.");
            keys.Add(new(series, new(reader.GetInt64(0), TimeSpan.Zero)));
        }
        return keys;
    }
    private string[] RevisionHashes(SqliteConnection connection, SqliteTransaction transaction, HistoryBarKey key) =>
        ReadKeys(connection, transaction, key.Series, new(key.OpenUtc, key.Series.Interval.EndExclusive(key.OpenUtc)), false,
            paths.Options.MaximumSnapshotBars + 1).Select(k => k.Hash).ToArray();
    private static string AcceptedHash(SqliteConnection connection, SqliteTransaction transaction, HistoryBarKey key)
    {
        using SqliteCommand command = HistorySchema.Command(connection, transaction,
            "SELECT revision FROM history_accepted WHERE series=$s AND open=$o", ("$s", key.Series.Identity), ("$o", key.OpenUtc.UtcTicks));
        return (string)command.ExecuteScalar()!;
    }
    private HistoryResolutionReceipt? CoveringResolution(SqliteConnection connection, SqliteTransaction transaction, HistoryBarKey key,
        string chosen, string[] reviewed, DateTimeOffset? asOf)
    {
        if (HistorySchema.ScalarLong(connection, transaction, "PRAGMA user_version") < 3) return null;
        using SqliteCommand command = HistorySchema.Command(connection, transaction,
            "SELECT r.id,r.previous,r.reason,r.generation,e.body,e.checksum,length(CAST(e.body AS BLOB)) FROM history_resolutions r JOIN history_resolution_evidence e ON e.id=r.id WHERE r.series=$s AND r.open=$o AND r.accepted=$a ORDER BY r.generation DESC LIMIT $limit",
            ("$s", key.Series.Identity), ("$o", key.OpenUtc.UtcTicks), ("$a", chosen), ("$limit", paths.Options.MaximumSnapshotBars + 1));
        using SqliteDataReader reader = command.ExecuteReader(); int count = 0;
        while (reader.Read())
        {
            if (++count > paths.Options.MaximumSnapshotBars) throw new InvalidDataException("Resolution metadata exceeds its row budget.");
            if (reader.GetInt64(6) > paths.Options.MaximumRecordBytes) throw new InvalidDataException("Resolution evidence byte budget exceeded.");
            HistoryResolutionReceipt receipt = HistoryCodec.Decode<HistoryResolutionReceipt>(reader.GetString(4), reader.GetString(5), paths.Options.MaximumRecordBytes);
            ValidateResolutionReceipt(receipt);
            if (receipt.Version != "history-resolution-v1" || receipt.Id != reader.GetString(0) || receipt.Key != key
                || receipt.PreviousRevision != reader.GetString(1) || receipt.Reason != reader.GetString(2)
                || receipt.Generation != reader.GetInt64(3) || receipt.AcceptedRevision != chosen)
                throw new InvalidDataException("Resolution ledger/evidence mismatch.");
            if ((asOf is null || receipt.ResolvedAtUtc <= asOf) && receipt.ReviewedRevisions.SequenceEqual(reviewed, StringComparer.Ordinal)) return receipt;
        }
        return null;
    }
    private void ValidateResolutionReceipt(HistoryResolutionReceipt receipt)
    {
        if (receipt.Version != "history-resolution-v1" || receipt.ReviewedRevisions is null
            || receipt.ReviewedRevisions.Length is < 1 || receipt.ReviewedRevisions.Length > paths.Options.MaximumSnapshotBars
            || !receipt.ReviewedRevisions.SequenceEqual(receipt.ReviewedRevisions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), StringComparer.Ordinal)
            || !receipt.ReviewedRevisions.Contains(receipt.AcceptedRevision, StringComparer.Ordinal)
            || !receipt.ReviewedRevisions.Contains(receipt.PreviousRevision, StringComparer.Ordinal)
            || receipt.ResolvedAtUtc < receipt.Key.Series.Interval.EndExclusive(receipt.Key.OpenUtc))
            throw new InvalidDataException("Invalid bounded resolution evidence.");
        HistoryCodec.RequireHash(receipt.Id);
        foreach (string hash in receipt.ReviewedRevisions) HistoryCodec.RequireHash(hash);
    }
}
