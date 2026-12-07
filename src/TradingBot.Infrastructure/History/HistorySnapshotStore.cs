using System.Text;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

internal sealed record HistorySnapshotDocument(string Version, string SequenceModel, MarketSeriesKey Series,
    HistoryTimeRange Range, CausalEventCursor Cut, HistoryAvailabilityMode AvailabilityMode,
    ImmutableValueList<HistoryAccessGrant> Grants, ImmutableValueList<HistoryAccessExclusion> Exclusions,
    HistoryListingEvidence? Listing, ImmutableValueList<HistoryBarObservation> Bars,
    ImmutableValueList<HistoryCoverageIssue> KnownIssues,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ImmutableValueList<HistoryResolutionReceipt>? Resolutions = null);

public sealed record HistorySnapshotInput(HistorySlice Slice, ImmutableValueList<HistoryResolutionReceipt> Resolutions);

public sealed partial class SqliteHistoryStore
{
    /// <summary>Freezes the current accepted projection; sequence is local to this range, not exchange arrival order.</summary>
    public HistorySlice Freeze(MarketSeriesKey series, HistoryTimeRange range, CausalEventCursor cut,
        HistoryAvailabilityMode availabilityMode, HistoryListingEvidence? listing = null, CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken); policy.RequireAllowed(series, range);
        _ = series.Interval.CountBars(range);
        using SqliteConnection connection = HistorySchema.Open(paths, true);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        List<HistoryBarRevision> accepted = ReadRows(connection, transaction,
            ReadKeys(connection, transaction, series, range, true, checked(paths.Options.MaximumSnapshotBars + 1)), cancellationToken);
        List<HistoryBarObservation> observations = new(accepted.Count);
        Dictionary<DateTimeOffset, long> sequences = new(accepted.Count);
        for (int i = 0; i < accepted.Count; i++)
        {
            long sequence = i + 1L;
            observations.Add(new(accepted[i], sequence));
            sequences.Add(accepted[i].Key.OpenUtc, sequence);
        }
        // A conflict learned after the cut must not contaminate the earlier slice's quality evidence.
        List<HistoryBarRevision> all = ReadRows(connection, transaction,
            ReadKeys(connection, transaction, series, range, false, checked(paths.Options.MaximumSnapshotBars + 1)), cancellationToken);
        List<HistoryCoverageIssue> conflicts = [];
        List<HistoryResolutionReceipt> resolutions = [];
        foreach (IGrouping<DateTimeOffset, HistoryBarRevision> group in all.GroupBy(static b => b.Key.OpenUtc))
        {
            HistoryBarRevision[] eligible = sequences.TryGetValue(group.Key, out long sequence)
                ? group.Where(b => new HistoryBarObservation(b, sequence).IsEligible(cut, availabilityMode)).ToArray() : [];
            if (eligible.Length <= 1) continue;
            HistoryBarRevision chosen = accepted.Single(b => b.Key.OpenUtc == group.Key);
            HistoryResolutionReceipt? resolution = CoveringResolution(connection, transaction, chosen.Key, chosen.RevisionHash,
                eligible.Select(b => b.RevisionHash).Order(StringComparer.Ordinal).ToArray(),
                availabilityMode == HistoryAvailabilityMode.Observed ? cut.AsOf.Value : null);
            if (resolution is null)
                conflicts.Add(new(new(group.Key, series.Interval.EndExclusive(group.Key)), HistoryCoverageIssueKind.Conflict, "eligible-revision-conflict"));
            else resolutions.Add(resolution);
        }
        HistorySlice provisional = new(new string('0', 64), series, range, cut, availabilityMode, observations, policy, listing, conflicts);
        HistorySnapshotDocument document = Document(provisional, new(conflicts), resolutions.Count == 0 ? null : new(resolutions));
        string body = HistoryCodec.Encode(document, paths.Options.MaximumSnapshotBytes);
        string id = HistoryCodec.Hash(body);
        HistorySlice frozen = DecodeSnapshot(id, body, series, range).Slice;
        HistorySchema.Execute(connection, transaction, "INSERT INTO history_series VALUES($id,$body) ON CONFLICT DO NOTHING",
            ("$id", series.Identity), ("$body", HistoryCodec.Encode(series, paths.Options.MaximumRecordBytes)));
        if (HistorySchema.Execute(connection, transaction, "INSERT INTO history_snapshots VALUES($id,$series,$start,$end,$body) ON CONFLICT DO NOTHING",
            ("$id", id), ("$series", series.Identity), ("$start", range.StartUtc.UtcTicks), ("$end", range.EndExclusiveUtc.UtcTicks), ("$body", body)) == 0)
        {
            using SqliteCommand prior = HistorySchema.Command(connection, transaction, "SELECT body FROM history_snapshots WHERE id=$id", ("$id", id));
            if (!string.Equals(prior.ExecuteScalar() as string, body, StringComparison.Ordinal)) throw new InvalidDataException("Immutable snapshot bytes differ.");
        }
        foreach (HistoryBarObservation bar in frozen.Bars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistorySchema.Execute(connection, transaction, "INSERT INTO history_snapshot_pins VALUES($dataset,$series,$open,$revision) ON CONFLICT DO NOTHING",
                ("$dataset", id), ("$series", series.Identity), ("$open", bar.Revision.Key.OpenUtc.UtcTicks), ("$revision", bar.Revision.RevisionHash));
            if (bar.Revision.Derivation is { } derivation)
                HistorySchema.Execute(connection, transaction, "INSERT INTO history_snapshot_dependencies VALUES($dataset,$parent) ON CONFLICT DO NOTHING",
                    ("$dataset", id), ("$parent", derivation.ParentDatasetId));
        }
        cancellationToken.ThrowIfCancellationRequested(); transaction.Commit();
        return frozen;
    }

    public HistorySlice ReadSnapshot(string datasetId, MarketSeriesKey series, HistoryTimeRange range) =>
        ReadSnapshotInput(datasetId, series, range).Slice;

    public HistorySnapshotInput ReadSnapshotInput(string datasetId, MarketSeriesKey series, HistoryTimeRange range)
    {
        RequireOpen(); HistoryCodec.RequireHash(datasetId); policy.RequireAllowed(series, range);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        return LoadSnapshot(connection, transaction, datasetId, series, range, requireExactRange: true);
    }

    public string ExportSnapshot(string datasetId, MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken); policy.RequireAllowed(series, range); HistoryCodec.RequireHash(datasetId);
        using SqliteConnection connection = HistorySchema.Open(paths, false);
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        _ = LoadSnapshot(connection, transaction, datasetId, series, range, requireExactRange: true);
        using SqliteCommand command = HistorySchema.Command(connection, transaction, "SELECT body FROM history_snapshots WHERE id=$id", ("$id", datasetId));
        string body = (string)command.ExecuteScalar()!;
        string destination = paths.Artifact("research-snapshots", datasetId, ".json", true);
        WriteImmutable(destination, body, paths.Options.MaximumSnapshotBytes, cancellationToken);
        return destination;
    }

    public HistorySlice ReadExport(string datasetId, MarketSeriesKey series, HistoryTimeRange range)
    {
        RequireOpen(); HistoryCodec.RequireHash(datasetId); policy.RequireAllowed(series, range);
        string path = paths.Artifact("research-snapshots", datasetId, ".json", false);
        if (new FileInfo(path).Length > paths.Options.MaximumSnapshotBytes) throw new InvalidDataException("Snapshot export exceeds its byte budget.");
        return DecodeSnapshot(datasetId, File.ReadAllText(path, Encoding.UTF8), series, range).Slice;
    }

    private HistorySnapshotInput LoadSnapshot(SqliteConnection connection, SqliteTransaction transaction, string id, MarketSeriesKey series,
        HistoryTimeRange range, bool requireExactRange)
    {
        HistoryCodec.RequireHash(id); policy.RequireAllowed(series, range);
        HistoryTimeRange storedRange;
        using (SqliteCommand header = HistorySchema.Command(connection, transaction, "SELECT series,start,end FROM history_snapshots WHERE id=$id", ("$id", id)))
        using (SqliteDataReader reader = header.ExecuteReader())
        {
            if (!reader.Read()) throw new KeyNotFoundException("History snapshot is absent.");
            storedRange = new(new(reader.GetInt64(1), TimeSpan.Zero), new(reader.GetInt64(2), TimeSpan.Zero));
            if (reader.GetString(0) != series.Identity || (requireExactRange ? storedRange != range : !storedRange.Contains(range)))
                throw new InvalidOperationException("History snapshot does not match the requested series/range.");
        }
        // Saved policy is evidence, never authority for a new caller (including derived parent reads).
        policy.RequireAllowed(series, storedRange);
        using SqliteCommand payload = HistorySchema.Command(connection, transaction, "SELECT body,length(CAST(body AS BLOB)) FROM history_snapshots WHERE id=$id", ("$id", id));
        using SqliteDataReader body = payload.ExecuteReader();
        if (!body.Read() || body.GetInt64(1) > paths.Options.MaximumSnapshotBytes) throw new InvalidDataException("Snapshot payload exceeds its byte budget.");
        HistorySnapshotInput input = DecodeSnapshot(id, body.GetString(0), series, storedRange);
        HistorySlice slice = input.Slice;
        body.Close();
        using (SqliteCommand pins = HistorySchema.Command(connection, transaction,
            "SELECT series,open,revision FROM history_snapshot_pins WHERE dataset=$id ORDER BY series,open LIMIT $limit",
            ("$id", id), ("$limit", checked(paths.Options.MaximumSnapshotBars + 1))))
        using (SqliteDataReader reader = pins.ExecuteReader())
        {
            int index = 0;
            while (reader.Read())
            {
                if (index >= slice.Bars.Count || reader.GetString(0) != series.Identity
                    || reader.GetInt64(1) != slice.Bars[index].Revision.Key.OpenUtc.UtcTicks
                    || reader.GetString(2) != slice.Bars[index].Revision.RevisionHash)
                    throw new InvalidDataException("Snapshot revision pin differs from its immutable input.");
                index++;
            }
            if (index != slice.Bars.Count) throw new InvalidDataException("Snapshot revision pins are incomplete.");
        }
        HashSet<string> expectedParents = new(slice.Bars.Where(static b => b.Revision.Derivation is not null)
            .Select(static b => b.Revision.Derivation!.ParentDatasetId), StringComparer.Ordinal);
        using (SqliteCommand dependencies = HistorySchema.Command(connection, transaction,
            "SELECT parent FROM history_snapshot_dependencies WHERE dataset=$id LIMIT $limit",
            ("$id", id), ("$limit", checked(paths.Options.MaximumSnapshotBars + 1))))
        using (SqliteDataReader reader = dependencies.ExecuteReader())
            while (reader.Read())
                if (!expectedParents.Remove(reader.GetString(0))) throw new InvalidDataException("Unexpected snapshot parent dependency.");
        if (expectedParents.Count != 0) throw new InvalidDataException("Snapshot parent dependency is missing.");
        return input;
    }

    private HistorySnapshotInput DecodeSnapshot(string id, string body, MarketSeriesKey series, HistoryTimeRange range)
    {
        HistorySnapshotDocument document = HistoryCodec.Decode<HistorySnapshotDocument>(body, id, paths.Options.MaximumSnapshotBytes);
        if (document.Version is not ("history-snapshot-v1" or "history-snapshot-v2") || document.SequenceModel != "range-open-order-v1"
            || document.Series != series || document.Range != range || document.Bars.Count > paths.Options.MaximumSnapshotBars
            || (document.Version == "history-snapshot-v2") != (document.Resolutions is { Count: > 0 }))
            throw new InvalidDataException("Unsupported or mismatched History snapshot contract.");
        if (document.Resolutions is { } resolutions)
        {
            if (resolutions.Count > paths.Options.MaximumSnapshotBars || resolutions.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != resolutions.Count)
                throw new InvalidDataException("Snapshot resolution evidence exceeds its bound or repeats.");
            foreach (HistoryResolutionReceipt receipt in resolutions)
            {
                ValidateResolutionReceipt(receipt);
                if (!document.Bars.Any(b => b.Revision.Key == receipt.Key && b.Revision.RevisionHash == receipt.AcceptedRevision)
                    || document.AvailabilityMode == HistoryAvailabilityMode.Observed && receipt.ResolvedAtUtc > document.Cut.AsOf.Value)
                    throw new InvalidDataException("Snapshot resolution does not match eligible selected inputs.");
            }
        }
        HistoryAccessPolicy savedPolicy = new(document.Grants, document.Exclusions);
        HistorySlice slice = new(id, series, range, document.Cut, document.AvailabilityMode, document.Bars, savedPolicy, document.Listing, document.KnownIssues);
        if (HistoryCodec.Encode(Document(slice, document.KnownIssues, document.Resolutions), paths.Options.MaximumSnapshotBytes) != body)
            throw new InvalidDataException("History snapshot is not canonical or contains ineligible inputs.");
        return new(slice, document.Resolutions ?? new([]));
    }

    private static HistorySnapshotDocument Document(HistorySlice slice, ImmutableValueList<HistoryCoverageIssue> issues,
        ImmutableValueList<HistoryResolutionReceipt>? resolutions = null) =>
        new(resolutions is null ? "history-snapshot-v1" : "history-snapshot-v2", "range-open-order-v1", slice.Series, slice.Range, slice.Cut, slice.AvailabilityMode,
            slice.AccessPolicy.Grants, slice.AccessPolicy.Exclusions, slice.Listing, slice.Bars, issues, resolutions);

    private void WriteImmutable(string destination, string body, int maximumBytes, CancellationToken cancellationToken)
    {
        HistoryCodec.RequireSize(body, maximumBytes);
        if (File.Exists(destination))
        {
            if (new FileInfo(destination).Length > maximumBytes || File.ReadAllText(destination, Encoding.UTF8) != body)
                throw new InvalidDataException("Immutable History export already exists with different bytes.");
            return;
        }
        paths.RequireSpace(Encoding.UTF8.GetByteCount(body));
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                cancellationToken.ThrowIfCancellationRequested(); stream.Write(bytes); stream.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested(); HistoryPaths.EnsureNoLinks(destination);
            File.Move(temporary, destination, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
