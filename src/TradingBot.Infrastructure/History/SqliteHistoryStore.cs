using System.Text;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryWriteBatch(string CommitId, string CheckpointScope, long ExpectedCheckpointVersion,
    string NextCheckpoint, MarketSeriesKey Series, HistoryTimeRange Range,
    ImmutableValueList<HistoryBarRevision> Revisions, HistoryListingEvidence? Listing);
public sealed record HistoryCheckpoint(long Version, string Cursor, string CommitId);
public sealed record HistoryCoverageReceipt(MarketSeriesKey Series, HistoryTimeRange Range, long Generation,
    HistoryListingEvidence? Listing, long ExpectedBars, long ActualBars, HistoryCoverageState State,
    ImmutableValueList<HistoryCoverageIssue> Issues);
public sealed record HistoryCommitReceipt(string CommitId, long CheckpointVersion, long Generation, string CoverageId);
public sealed record HistoryPageCursor(string SeriesId, HistoryTimeRange Range, long Generation, DateTimeOffset AfterOpenUtc);
public sealed record HistoryPage(ImmutableValueList<HistoryBarRevision> Bars, HistoryPageCursor? Next, long Generation);
public sealed record HistoryWalCheckpoint(int Busy, int LogPages, int CheckpointedPages);

/// <summary>One cooperative writer per owned root. No network, runtime journal or implicit access grants.</summary>
public sealed partial class SqliteHistoryStore : IDisposable
{
    private readonly HistoryPaths paths;
    private readonly HistoryAccessPolicy policy;
    private readonly FileStream? writerLease;
    private bool disposed;
    public string DatabasePath => paths.Database;
    public int MaximumBatchBars => paths.Options.MaximumBatchBars;
    public string AccessPolicyIdentity => policy.Identity;

    private SqliteHistoryStore(HistoryStorageOptions options, HistoryAccessPolicy accessPolicy, bool writable, bool verifyIntegrity = true)
    {
        ArgumentNullException.ThrowIfNull(accessPolicy);
        paths = new(options, writable); policy = accessPolicy;
        if (writable)
        {
            paths.RequireSpace(options.WriteReservationBytes);
            // FileShare.None is an OS-backed exclusive lease, also across processes.
            writerLease = new(Path.Combine(options.DataRoot, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        try
        {
            using SqliteConnection connection = HistorySchema.Open(paths, writable, initialize: writable, validate: true, verifyIntegrity: verifyIntegrity);
        }
        catch { writerLease?.Dispose(); throw; }
    }

    public static SqliteHistoryStore OpenWriter(HistoryStorageOptions options, HistoryAccessPolicy accessPolicy) => new(options, accessPolicy, true);
    /// <summary>Full integrity audit by default; bounded viewports may explicitly defer it while retaining schema/owner and per-record hash checks.</summary>
    public static SqliteHistoryStore OpenReader(HistoryStorageOptions options, HistoryAccessPolicy accessPolicy, bool verifyIntegrity = true) => new(options, accessPolicy, false, verifyIntegrity);

    public HistoryCommitReceipt Commit(HistoryWriteBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        RequireWriter(cancellationToken);
        HistoryCodec.RequireHash(batch.CommitId);
        RequireText(batch.CheckpointScope, 128); RequireText(batch.NextCheckpoint, paths.Options.MaximumRecordBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(batch.ExpectedCheckpointVersion);
        policy.RequireAllowed(batch.Series, batch.Range);
        _ = batch.Series.Interval.CountBars(batch.Range);
        if (batch.Revisions.Count > paths.Options.MaximumBatchBars) throw new ArgumentException("History batch exceeds its row budget.", nameof(batch));
        foreach (HistoryBarRevision bar in batch.Revisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bar.Key.Series != batch.Series || !batch.Range.Contains(bar.Key.OpenUtc) || bar.EndExclusiveUtc > batch.Range.EndExclusiveUtc)
                throw new ArgumentException("History batch escapes its declared series/range.", nameof(batch));
            _ = HistoryCodec.Encode(bar, paths.Options.MaximumRecordBytes);
        }
        string requestHash = HistoryCodec.Hash(HistoryCodec.Encode(batch, paths.Options.MaximumSnapshotBytes));
        using SqliteConnection connection = HistorySchema.Open(paths, true);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        using (SqliteCommand prior = HistorySchema.Command(connection, transaction, "SELECT request_hash,body,checksum FROM history_commits WHERE id=$id", ("$id", batch.CommitId)))
        using (SqliteDataReader reader = prior.ExecuteReader())
        {
            if (reader.Read())
            {
                if (reader.GetString(0) != requestHash) throw new InvalidOperationException("History commit identity was reused for a different request.");
                return HistoryCodec.Decode<HistoryCommitReceipt>(reader.GetString(1), reader.GetString(2), paths.Options.MaximumRecordBytes);
            }
        }
        HistoryCheckpoint? checkpoint = ReadCheckpoint(connection, transaction, batch.CheckpointScope);
        if ((checkpoint?.Version ?? 0) != batch.ExpectedCheckpointVersion) throw new InvalidOperationException("History checkpoint compare-and-swap failed.");
        string seriesBody = HistoryCodec.Encode(batch.Series, paths.Options.MaximumRecordBytes);
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_series VALUES($id,$body) ON CONFLICT DO NOTHING", ("$id", batch.Series.Identity), ("$body", seriesBody));
        int changes = 0;
        foreach (HistoryBarRevision bar in batch.Revisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateParents(connection, transaction, bar);
            string body = HistoryCodec.Encode(bar, paths.Options.MaximumRecordBytes);
            changes += HistorySchema.Execute(connection, transaction,
                "INSERT INTO history_revisions VALUES($series,$open,$revision,$body,$checksum) ON CONFLICT DO NOTHING",
                ("$series", batch.Series.Identity), ("$open", bar.Key.OpenUtc.UtcTicks), ("$revision", bar.RevisionHash), ("$body", body), ("$checksum", HistoryCodec.Hash(body)));
            foreach (HistorySourceReceipt source in bar.Sources)
            {
                string sourceBody = HistoryCodec.Encode(source, paths.Options.MaximumRecordBytes);
                changes += HistorySchema.Execute(connection, transaction,
                    "INSERT INTO history_sources VALUES($series,$open,$revision,$source,$body,$checksum) ON CONFLICT DO NOTHING",
                    ("$series", batch.Series.Identity), ("$open", bar.Key.OpenUtc.UtcTicks), ("$revision", bar.RevisionHash), ("$source", source.Identity),
                    ("$body", sourceBody), ("$checksum", HistoryCodec.Hash(sourceBody)));
            }
            // Also validates retained duplicate bytes, aggregate provenance limits and hash/key consistency.
            _ = ReadRevision(connection, transaction, bar.Key, bar.RevisionHash);
            changes += HistorySchema.Execute(connection, transaction,
                "INSERT INTO history_accepted VALUES($series,$open,$revision) ON CONFLICT DO NOTHING",
                ("$series", batch.Series.Identity), ("$open", bar.Key.OpenUtc.UtcTicks), ("$revision", bar.RevisionHash));
        }
        if (changes != 0) HistorySchema.Execute(connection, transaction, "UPDATE history_meta SET generation=generation+1 WHERE id=1");
        long generation = Generation(connection, transaction);
        HistoryCoverage coverage = CalculateCoverage(connection, transaction, batch.Series, batch.Range, batch.Listing, cancellationToken);
        HistoryCoverageReceipt evidence = new(batch.Series, batch.Range, generation, batch.Listing, coverage.ExpectedBars, coverage.ActualBars, coverage.State, coverage.Issues);
        string coverageBody = HistoryCodec.Encode(evidence, paths.Options.MaximumSnapshotBytes);
        string coverageId = HistoryCodec.Hash(coverageBody);
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_coverage VALUES($id,$series,$start,$end,$generation,$body,$checksum) ON CONFLICT DO NOTHING",
            ("$id", coverageId), ("$series", batch.Series.Identity), ("$start", batch.Range.StartUtc.UtcTicks), ("$end", batch.Range.EndExclusiveUtc.UtcTicks),
            ("$generation", generation), ("$body", coverageBody), ("$checksum", coverageId));
        long nextVersion = checked(batch.ExpectedCheckpointVersion + 1);
        HistorySchema.Execute(connection, transaction,
            "INSERT INTO history_checkpoints VALUES($scope,$version,$cursor,$id) ON CONFLICT(scope) DO UPDATE SET version=excluded.version,cursor=excluded.cursor,commit_id=excluded.commit_id",
            ("$scope", batch.CheckpointScope), ("$version", nextVersion), ("$cursor", batch.NextCheckpoint), ("$id", batch.CommitId));
        HistoryCommitReceipt receipt = new(batch.CommitId, nextVersion, generation, coverageId);
        string receiptBody = HistoryCodec.Encode(receipt, paths.Options.MaximumRecordBytes);
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_commits VALUES($id,$request,$body,$checksum)",
            ("$id", batch.CommitId), ("$request", requestHash), ("$body", receiptBody), ("$checksum", HistoryCodec.Hash(receiptBody)));
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return receipt;
    }

    public HistoryCheckpoint? GetCheckpoint(string scope)
    {
        RequireOpen(); RequireText(scope, 128);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        return ReadCheckpoint(connection, null, scope);
    }

    public HistoryPage ReadPage(MarketSeriesKey series, HistoryTimeRange range, int limit, HistoryPageCursor? after = null,
        CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(series, range);
        _ = series.Interval.CountBars(range);
        if (limit <= 0 || limit > paths.Options.MaximumPageBars) throw new ArgumentOutOfRangeException(nameof(limit));
        if (after is not null && (after.SeriesId != series.Identity || after.Range != range || !range.Contains(after.AfterOpenUtc)))
            throw new ArgumentException("Cursor belongs to another series/range.", nameof(after));
        cancellationToken.ThrowIfCancellationRequested();
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        long generation = Generation(connection, transaction);
        if (after is not null && after.Generation != generation) throw new InvalidOperationException("History changed; restart keyset pagination.");
        List<(HistoryBarKey Key, string Hash)> keys = ReadKeys(connection, transaction, series, range, true, checked(limit + 1), after?.AfterOpenUtc.UtcTicks ?? -1);
        bool more = keys.Count > limit;
        if (more) keys.RemoveAt(keys.Count - 1);
        List<HistoryBarRevision> bars = ReadRows(connection, transaction, keys, cancellationToken);
        return new(new(bars), more ? new(series.Identity, range, generation, bars[^1].Key.OpenUtc) : null, generation);
    }

    public ImmutableValueList<HistoryBarRevision> ReadRevisions(HistoryBarKey key, CancellationToken cancellationToken = default)
    {
        RequireOpen(); policy.RequireAllowed(key.Series, new(key.OpenUtc, key.Series.Interval.EndExclusive(key.OpenUtc)));
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        List<(HistoryBarKey Key, string Hash)> keys = ReadKeys(connection, transaction, key.Series,
            new(key.OpenUtc, key.Series.Interval.EndExclusive(key.OpenUtc)), false, checked(paths.Options.MaximumSnapshotBars + 1));
        return new(ReadRows(connection, transaction, keys, cancellationToken));
    }

    public HistoryCoverageReceipt ReadCoverage(string id, MarketSeriesKey series, HistoryTimeRange range)
    {
        RequireOpen(); HistoryCodec.RequireHash(id); policy.RequireAllowed(series, range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteCommand command = HistorySchema.Command(connection, null,
            "SELECT body,checksum FROM history_coverage WHERE id=$id AND series=$series AND start=$start AND end=$end",
            ("$id", id), ("$series", series.Identity), ("$start", range.StartUtc.UtcTicks), ("$end", range.EndExclusiveUtc.UtcTicks));
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) throw new KeyNotFoundException("History coverage receipt not found for this range.");
        HistoryCoverageReceipt receipt = HistoryCodec.Decode<HistoryCoverageReceipt>(reader.GetString(0), reader.GetString(1), paths.Options.MaximumSnapshotBytes);
        if (receipt.Series != series || receipt.Range != range || HistoryCodec.Hash(reader.GetString(0)) != id)
            throw new InvalidDataException("History coverage identity mismatch.");
        return receipt;
    }

    public long Resolve(string resolutionId, HistoryBarKey key, string expectedAcceptedRevision, string chosenRevision, string reason,
        DateTimeOffset resolvedAtUtc, CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken); HistoryCodec.RequireHash(resolutionId);
        HistoryCodec.RequireHash(expectedAcceptedRevision); HistoryCodec.RequireHash(chosenRevision); RequireText(reason, 1024);
        policy.RequireAllowed(key.Series, new(key.OpenUtc, key.Series.Interval.EndExclusive(key.OpenUtc)));
        using SqliteConnection connection = HistorySchema.Open(paths, true);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        using (SqliteCommand prior = HistorySchema.Command(connection, transaction, "SELECT series,open,previous,accepted,reason,generation FROM history_resolutions WHERE id=$id", ("$id", resolutionId)))
        using (SqliteDataReader reader = prior.ExecuteReader())
            if (reader.Read())
            {
                if (reader.GetString(0) != key.Series.Identity || reader.GetInt64(1) != key.OpenUtc.UtcTicks
                    || reader.GetString(2) != expectedAcceptedRevision || reader.GetString(3) != chosenRevision || reader.GetString(4) != reason)
                    throw new InvalidOperationException("Resolution identity was reused.");
                return reader.GetInt64(5);
            }
        _ = ReadRevision(connection, transaction, key, chosenRevision);
        string[] known = RevisionHashes(connection, transaction, key);
        if (HistorySchema.Execute(connection, transaction,
            "UPDATE history_accepted SET revision=$chosen WHERE series=$series AND open=$open AND revision=$expected",
            ("$chosen", chosenRevision), ("$series", key.Series.Identity), ("$open", key.OpenUtc.UtcTicks), ("$expected", expectedAcceptedRevision)) != 1)
            throw new InvalidOperationException("Accepted revision compare-and-swap failed.");
        HistorySchema.Execute(connection, transaction, "UPDATE history_meta SET generation=generation+1 WHERE id=1");
        long generation = Generation(connection, transaction);
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_resolutions VALUES($id,$series,$open,$previous,$chosen,$reason,$generation)",
            ("$id", resolutionId), ("$series", key.Series.Identity), ("$open", key.OpenUtc.UtcTicks), ("$previous", expectedAcceptedRevision), ("$chosen", chosenRevision), ("$reason", reason), ("$generation", generation));
        HistoryResolutionReceipt evidence = new("history-resolution-v1", resolutionId, key, expectedAcceptedRevision,
            chosenRevision, reason, resolvedAtUtc.ToUniversalTime(), generation, known);
        ValidateResolutionReceipt(evidence);
        string evidenceBody = HistoryCodec.Encode(evidence, paths.Options.MaximumRecordBytes);
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_resolution_evidence VALUES($id,$body,$hash)",
            ("$id", resolutionId), ("$body", evidenceBody), ("$hash", HistoryCodec.Hash(evidenceBody)));
        cancellationToken.ThrowIfCancellationRequested(); transaction.Commit();
        return generation;
    }

    private HistoryCoverage CalculateCoverage(SqliteConnection connection, SqliteTransaction transaction, MarketSeriesKey series,
        HistoryTimeRange range, HistoryListingEvidence? listing, CancellationToken cancellationToken)
    {
        List<HistoryBarRevision> accepted = ReadRows(connection, transaction,
            ReadKeys(connection, transaction, series, range, true, checked(paths.Options.MaximumSnapshotBars + 1)), cancellationToken);
        List<HistoryCoverageIssue> issues = [];
        foreach (HistoryBarKey key in ConflictKeys(connection, transaction, series, range))
        {
            string[] known = RevisionHashes(connection, transaction, key);
            string chosen = accepted.Single(b => b.Key == key).RevisionHash;
            if (CoveringResolution(connection, transaction, key, chosen, known, null) is null)
                issues.Add(new(new(key.OpenUtc, series.Interval.EndExclusive(key.OpenUtc)), HistoryCoverageIssueKind.Conflict, "retained-revision-conflict"));
        }
        return HistoryCoverage.Calculate(series, range, accepted, listing, issues);
    }

    private List<HistoryBarRevision> ReadRows(SqliteConnection connection, SqliteTransaction transaction,
        List<(HistoryBarKey Key, string Hash)> keys, CancellationToken cancellationToken)
    {
        if (keys.Count > paths.Options.MaximumSnapshotBars) throw new InvalidDataException("History range exceeds the snapshot row budget; narrow the range.");
        List<HistoryBarRevision> bars = new(keys.Count);
        long bytes = 0;
        foreach ((HistoryBarKey key, string hash) in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryBarRevision bar = ReadRevision(connection, transaction, key, hash);
            bytes += Encoding.UTF8.GetByteCount(CoreJsonSerializer.Serialize(bar));
            if (bytes > paths.Options.MaximumSnapshotBytes) throw new InvalidDataException("History range exceeds its byte budget.");
            bars.Add(bar);
        }
        return bars;
    }

    private static List<(HistoryBarKey Key, string Hash)> ReadKeys(SqliteConnection connection, SqliteTransaction transaction,
        MarketSeriesKey series, HistoryTimeRange range, bool acceptedOnly, int limit, long after = -1)
    {
        string table = acceptedOnly ? "history_accepted" : "history_revisions";
        string order = acceptedOnly ? "open" : "open,revision";
        using SqliteCommand command = HistorySchema.Command(connection, transaction,
            $"SELECT open,revision FROM {table} WHERE series=$series AND open >= $start AND open < $end AND open > $after ORDER BY {order} LIMIT $limit",
            ("$series", series.Identity), ("$start", range.StartUtc.UtcTicks), ("$end", range.EndExclusiveUtc.UtcTicks), ("$after", after), ("$limit", limit));
        using SqliteDataReader reader = command.ExecuteReader();
        List<(HistoryBarKey, string)> result = [];
        while (reader.Read()) result.Add((new(series, new(reader.GetInt64(0), TimeSpan.Zero)), reader.GetString(1)));
        return result;
    }

    private HistoryBarRevision ReadRevision(SqliteConnection connection, SqliteTransaction transaction, HistoryBarKey key, string hash)
    {
        HistoryBarRevision original;
        using (SqliteCommand command = HistorySchema.Command(connection, transaction,
            "SELECT body,checksum,length(CAST(body AS BLOB)) FROM history_revisions WHERE series=$series AND open=$open AND revision=$revision",
            ("$series", key.Series.Identity), ("$open", key.OpenUtc.UtcTicks), ("$revision", hash)))
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new KeyNotFoundException("History revision is absent.");
            if (reader.GetInt64(2) > paths.Options.MaximumRecordBytes) throw new InvalidDataException("History record exceeds its budget.");
            original = HistoryCodec.Decode<HistoryBarRevision>(reader.GetString(0), reader.GetString(1), paths.Options.MaximumRecordBytes);
        }
        if (original.Key != key || original.RevisionHash != hash) throw new InvalidDataException("History revision key/hash mismatch.");
        using SqliteCommand sources = HistorySchema.Command(connection, transaction,
            "SELECT source,body,checksum,length(CAST(body AS BLOB)) FROM history_sources WHERE series=$series AND open=$open AND revision=$revision ORDER BY source LIMIT $limit",
            ("$series", key.Series.Identity), ("$open", key.OpenUtc.UtcTicks), ("$revision", hash), ("$limit", checked(paths.Options.MaximumSourcesPerRevision + 1)));
        using SqliteDataReader sourceReader = sources.ExecuteReader();
        List<HistorySourceReceipt> receipts = [];
        long bytes = 0;
        while (sourceReader.Read())
        {
            if (receipts.Count == paths.Options.MaximumSourcesPerRevision) throw new InvalidDataException("History provenance exceeds its row budget.");
            if (sourceReader.GetInt64(3) > paths.Options.MaximumRecordBytes) throw new InvalidDataException("History source exceeds its byte budget.");
            string body = sourceReader.GetString(1);
            bytes += Encoding.UTF8.GetByteCount(body);
            if (bytes > paths.Options.MaximumRecordBytes) throw new InvalidDataException("History provenance exceeds its byte budget.");
            HistorySourceReceipt receipt = HistoryCodec.Decode<HistorySourceReceipt>(body, sourceReader.GetString(2), paths.Options.MaximumRecordBytes);
            if (receipt.Identity != sourceReader.GetString(0)) throw new InvalidDataException("History source identity mismatch.");
            receipts.Add(receipt);
        }
        if (original.Sources.Any(s => !receipts.Any(r => r.Identity == s.Identity))) throw new InvalidDataException("History source receipt is missing.");
        return new(key, original.Values, new(receipts), original.Derivation);
    }

    private void ValidateParents(SqliteConnection connection, SqliteTransaction transaction, HistoryBarRevision bar)
    {
        if (bar.Derivation is not { } derivation) return;
        HistoryTimeRange range = new(derivation.Parents[0].OpenUtc, derivation.ParentSeries.Interval.EndExclusive(derivation.Parents[^1].OpenUtc));
        policy.RequireAllowed(derivation.ParentSeries, range);
        HistorySlice parent = LoadSnapshot(connection, transaction, derivation.ParentDatasetId, derivation.ParentSeries, range, requireExactRange: false).Slice;
        if (parent.AvailabilityMode != derivation.AvailabilityMode)
            throw new InvalidOperationException("Derived availability mode differs from its frozen parent dataset.");
        int index = 0;
        foreach (HistoryParentRevision reference in derivation.Parents)
        {
            while (index < parent.Bars.Count && parent.Bars[index].Revision.Key.OpenUtc < reference.OpenUtc) index++;
            HistoryBarObservation? found = index < parent.Bars.Count ? parent.Bars[index] : null;
            if (found is null || found.Revision.Key.OpenUtc != reference.OpenUtc || found.Revision.RevisionHash != reference.RevisionHash || found.StableSequence != reference.StableSequence
                || found.Revision.AvailableAt(derivation.AvailabilityMode) != reference.AvailableAt)
                throw new InvalidOperationException("Derived history must reference an existing immutable parent snapshot.");
        }
    }

    public HistoryWalCheckpoint CheckpointWal(CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken, allowOversizedWal: true);
        using SqliteConnection connection = HistorySchema.Open(paths, true);
        using SqliteCommand command = HistorySchema.Command(connection, null, "PRAGMA wal_checkpoint(TRUNCATE)");
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) throw new IOException("SQLite did not return a WAL checkpoint result.");
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static HistoryCheckpoint? ReadCheckpoint(SqliteConnection connection, SqliteTransaction? transaction, string scope)
    {
        using SqliteCommand command = HistorySchema.Command(connection, transaction, "SELECT version,cursor,commit_id FROM history_checkpoints WHERE scope=$scope", ("$scope", scope));
        using SqliteDataReader reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)) : null;
    }
    private static long Generation(SqliteConnection connection, SqliteTransaction transaction) => HistorySchema.ScalarLong(connection, transaction, "SELECT generation FROM history_meta WHERE id=1");
    private static void RequireText(string value, int maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        HistoryCodec.RequireSize(value, maximumBytes);
    }
    private void RequireOpen() => ObjectDisposedException.ThrowIf(disposed, this);
    private void RequireWriter(CancellationToken cancellationToken, bool allowOversizedWal = false)
    {
        RequireOpen(); cancellationToken.ThrowIfCancellationRequested();
        if (writerLease is null) throw new InvalidOperationException("History store is read-only.");
        paths.ValidateManagedFiles(); paths.RequireSpace(paths.Options.WriteReservationBytes);
        string wal = paths.Database + "-wal";
        if (!allowOversizedWal && File.Exists(wal) && new FileInfo(wal).Length > paths.Options.MaximumDatabaseBytes)
            throw new IOException("History WAL exceeds its budget; release readers and checkpoint before another write.");
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true; writerLease?.Dispose(); ArchiveGate.Dispose();
    }
}
