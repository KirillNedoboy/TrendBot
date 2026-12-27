using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

/// <summary>Read-only immutable datasets. Neither viewport nor replay can start an ingestion writer.</summary>
public static class ImmutableHistoryQuery
{
    public const string Version = "history-read-v1";

    public static HistoryReadResponse Read(HistoryLibraryCatalog catalog, HistoryReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog); ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Version != Version || request.MaximumBars is < 1 or > 512
            || !Enum.IsDefined(request.AvailabilityMode)
            || request.Series.Interval.Code is not ("1h" or "1d" or "4h" or "1w" or "1M"))
            throw new ArgumentException("Unsupported History read version/interval/row budget.", nameof(request));
        string catalogId = Path.GetFileNameWithoutExtension(catalog.ImmutablePath());
        if (request.ExpectedCatalogId is not null && request.ExpectedCatalogId != catalogId)
            throw new InvalidOperationException("History dataset changed; restart this viewport query.");
        HistoryAccessPolicy policy = catalog.AccessPolicy();
        policy.RequireAllowed(request.Series, request.Range);
        _ = request.Series.Interval.CountBars(request.Range);
        HistoryLibrarySeries native = catalog.Series.Single(s => request.Series.SeriesKind == HistorySeriesKind.Native
            ? s.Series == request.Series : s.Series.Venue == request.Series.Venue && s.Series.Product == request.Series.Product
                && s.Series.Instrument == request.Series.Instrument && s.Series.CalendarVersion == request.Series.CalendarVersion
                && s.Series.Interval.Code == "1h");
        if (request.Series.SeriesKind == HistorySeriesKind.Native && request.Series.Interval.Code is not ("1h" or "1d")
            || request.Series.SeriesKind == HistorySeriesKind.Derived && request.Series.Interval.Code is not ("4h" or "1w" or "1M"))
            throw new ArgumentException("History native/derived identity is incompatible.", nameof(request));
        DateTimeOffset end = request.Series.Interval.Floor(request.AsOfUtc);
        DateTimeOffset sourceEnd = request.Series.Interval.Floor(native.ClosedThroughUtc);
        if (end > sourceEnd) end = sourceEnd;
        if (end > request.Range.EndExclusiveUtc) end = request.Range.EndExclusiveUtc;
        HashSet<string> reasons = new(StringComparer.Ordinal);
        if (catalog.QualityEvidence.Length != 0) reasons.Add("source-quality-receipts-retained");
        if (native.Coverage != HistoryCoverageState.Complete) reasons.Add("native-source-coverage-partial");
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(catalog.Storage(), policy, verifyIntegrity: false);
        Dictionary<string, HistorySnapshotInput> cache = new(StringComparer.Ordinal);
        Dictionary<DateTimeOffset, DateTimeOffset> resolvedAvailability = [];
        List<HistoryReadBar> result = [];
        if (request.Range.StartUtc < end)
        {
            if (request.Series.SeriesKind == HistorySeriesKind.Native)
            {
                DateTimeOffset start = request.AfterOpenUtc is { } after && after >= request.Range.StartUtc
                    ? request.Series.Interval.EndExclusive(after) : request.Range.StartUtc;
                foreach (HistoryBarObservation observation in start < end ? Parents(new(start, end)) : [])
                {
                    HistoryBarRevision bar = observation.Revision;
                    if (request.AfterOpenUtc >= bar.Key.OpenUtc) continue;
                    if (result.Count > request.MaximumBars) break;
                    result.Add(Project(bar));
                }
            }
            else
            {
                DateTimeOffset open = request.AfterOpenUtc is { } after && after >= request.Range.StartUtc
                    ? request.Series.Interval.EndExclusive(after) : request.Range.StartUtc;
                for (; open < end && result.Count <= request.MaximumBars; open = request.Series.Interval.EndExclusive(open))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    HistoryTimeRange period = new(open, request.Series.Interval.EndExclusive(open));
                    policy.RequireAllowed(native.Series, period);
                    HistoryBarObservation[] parents = Parents(period).Select((b, i) => new HistoryBarObservation(b.Revision, i + 1L)).ToArray();
                    string id = Hash(CoreJsonSerializer.Serialize(new
                    {
                        Version = "history-viewport-parents-v1",
                        CatalogId = catalogId,
                        Range = period,
                        request.AvailabilityMode,
                        Revisions = parents.Select(b => b.Revision.RevisionHash)
                    }));
                    HistorySlice source = new(id, native.Series, period, new(new(request.AsOfUtc), long.MaxValue),
                        request.AvailabilityMode, parents, policy);
                    HistoryAggregationResult aggregated = HistoryAggregation.Aggregate(source, request.Series, open);
                    if (aggregated.Bar is { } bar) result.Add(Project(bar));
                    else reasons.Add("incomplete-or-unavailable-calendar-parents");
                }
            }
        }
        bool more = result.Count > request.MaximumBars;
        if (more) result.RemoveAt(result.Count - 1);
        if (result.Count == 0) reasons.Add("empty-or-not-available-at-causal-cut");
        List<HistoryCoverageIssue> gaps = [];
        DateTimeOffset expected = request.AfterOpenUtc is { } cursorOpen && cursorOpen >= request.Range.StartUtc
            ? request.Series.Interval.EndExclusive(cursorOpen) : request.Range.StartUtc;
        DateTimeOffset coveredEnd = more ? result[^1].EndExclusiveUtc : end;
        foreach (HistoryReadBar bar in result)
        {
            if (bar.OpenUtc > expected) gaps.Add(new(new(expected, bar.OpenUtc), HistoryCoverageIssueKind.Unknown, "not-available-or-native-gap"));
            expected = bar.EndExclusiveUtc;
        }
        if (expected < coveredEnd) gaps.Add(new(new(expected, coveredEnd), HistoryCoverageIssueKind.Unknown, "not-available-or-native-gap"));
        cancellationToken.ThrowIfCancellationRequested();
        return new(Version, catalogId, catalog.LibraryId, request.Series, request.Range, request.AsOfUtc,
            request.AvailabilityMode, "immutable-pinned-native-datasets/" + request.AvailabilityMode,
            result.ToArray(), more ? result[^1].OpenUtc : null, reasons.Order(StringComparer.Ordinal).ToArray(), gaps.ToArray());

        IEnumerable<HistoryBarObservation> Parents(HistoryTimeRange range)
        {
            foreach (HistoryLibraryChunk chunk in native.Chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!chunk.Range.Overlaps(range)) continue;
                if (!cache.TryGetValue(chunk.DatasetId, out HistorySnapshotInput? snapshot))
                {
                    if (cache.Count == 2)
                    {
                        string evicted = cache.Keys.First();
                        foreach (HistoryResolutionReceipt resolution in cache[evicted].Resolutions) resolvedAvailability.Remove(resolution.Key.OpenUtc);
                        cache.Remove(evicted);
                    }
                    snapshot = reader.ReadSnapshotInput(chunk.DatasetId, native.Series, chunk.Range);
                    foreach (HistoryResolutionReceipt resolution in snapshot.Resolutions) resolvedAvailability[resolution.Key.OpenUtc] = resolution.ResolvedAtUtc;
                    if (snapshot.Resolutions.Count != 0) reasons.Add("owner-rest-priority-resolution/new-dataset");
                    cache.Add(chunk.DatasetId, snapshot);
                }
                foreach (HistoryBarObservation observation in snapshot.Slice.Bars)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    HistoryBarRevision bar = observation.Revision;
                    if (!range.Contains(bar.Key.OpenUtc) || bar.EndExclusiveUtc > range.EndExclusiveUtc
                        || bar.EndExclusiveUtc > request.AsOfUtc || bar.AvailableAt(request.AvailabilityMode) is not { } available
                        || available > request.AsOfUtc) continue;
                    if (request.AvailabilityMode == HistoryAvailabilityMode.Observed
                        && resolvedAvailability.TryGetValue(bar.Key.OpenUtc, out DateTimeOffset decisionAt) && decisionAt > request.AsOfUtc) continue;
                    yield return observation;
                }
            }
        }
        HistoryReadBar Project(HistoryBarRevision bar)
        {
            DateTimeOffset available = bar.AvailableAt(request.AvailabilityMode)!.Value;
            if (request.AvailabilityMode == HistoryAvailabilityMode.Observed)
            {
                IEnumerable<DateTimeOffset> opens = bar.Derivation is { } derivation ? derivation.Parents.Select(p => p.OpenUtc) : [bar.Key.OpenUtc];
                foreach (DateTimeOffset open in opens)
                    if (resolvedAvailability.TryGetValue(open, out DateTimeOffset decisionAt) && decisionAt > available) available = decisionAt;
            }
            return new(bar.Key.OpenUtc, bar.EndExclusiveUtc, bar.Values, available, bar.RevisionHash, bar.Derivation?.ParentDatasetId);
        }
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
