namespace TradingBot.Core.History;

public enum HistoryCoverageState { Unknown, Partial, Complete, Conflict, Corrupt }
public enum HistoryCoverageIssueKind { Gap, Unknown, Conflict, Corrupt, NotApplicable }

public sealed record HistoryListingEvidence
{
    public MarketSeriesKey Series { get; }
    public DateTimeOffset FirstOpenUtc { get; }
    public string EvidenceId { get; }

    public HistoryListingEvidence(MarketSeriesKey series, DateTimeOffset firstOpenUtc, string evidenceId)
    {
        ArgumentNullException.ThrowIfNull(series);
        series.Interval.RequireBoundary(firstOpenUtc);
        ContractGuard.RequireText(evidenceId, nameof(evidenceId));
        Series = series; FirstOpenUtc = firstOpenUtc.ToUniversalTime(); EvidenceId = evidenceId;
    }
}

public sealed record HistoryCoverageIssue
{
    public HistoryTimeRange Range { get; }
    public HistoryCoverageIssueKind Kind { get; }
    public string Reason { get; }

    public HistoryCoverageIssue(HistoryTimeRange range, HistoryCoverageIssueKind kind, string reason)
    {
        ArgumentNullException.ThrowIfNull(range);
        ContractGuard.RequireDefined(kind, nameof(kind));
        ContractGuard.RequireText(reason, nameof(reason));
        Range = range; Kind = kind; Reason = reason;
    }
}

public sealed class HistoryCoverage
{
    public MarketSeriesKey Series { get; }
    public HistoryTimeRange Range { get; }
    public long ExpectedBars { get; }
    public long ActualBars { get; }
    public ImmutableValueList<HistoryCoverageIssue> Issues { get; }
    public HistoryCoverageState State { get; }

    private HistoryCoverage(MarketSeriesKey series, HistoryTimeRange range, long expected, long actual, List<HistoryCoverageIssue> issues)
    {
        Series = series; Range = range; ExpectedBars = expected; ActualBars = actual;
        Issues = new(issues.Distinct().OrderBy(static i => i.Range.StartUtc).ThenBy(static i => i.Kind).ThenBy(static i => i.Reason, StringComparer.Ordinal));
        State = issues.Any(static i => i.Kind == HistoryCoverageIssueKind.Corrupt) ? HistoryCoverageState.Corrupt
            : issues.Any(static i => i.Kind == HistoryCoverageIssueKind.Conflict) ? HistoryCoverageState.Conflict
            : issues.Any(static i => i.Kind == HistoryCoverageIssueKind.Unknown) ? HistoryCoverageState.Unknown
            : actual != expected || issues.Any(static i => i.Kind == HistoryCoverageIssueKind.Gap) ? HistoryCoverageState.Partial
            : HistoryCoverageState.Complete;
    }

    public static HistoryCoverage Calculate(MarketSeriesKey series, HistoryTimeRange range,
        IEnumerable<HistoryBarRevision> bars, HistoryListingEvidence? listing = null,
        IEnumerable<HistoryCoverageIssue>? knownIssues = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(bars);
        long expected = series.Interval.CountBars(range);
        if (listing is not null && listing.Series != series) throw new ArgumentException("Listing evidence belongs to another series.", nameof(listing));
        SortedDictionary<DateTimeOffset, string> present = [];
        List<HistoryCoverageIssue> issues = [];
        foreach (HistoryBarRevision bar in bars)
        {
            if (bar.Key.Series != series || !range.Contains(bar.Key.OpenUtc) || bar.EndExclusiveUtc > range.EndExclusiveUtc
                || listing is not null && bar.Key.OpenUtc < listing.FirstOpenUtc)
                throw new ArgumentException("Bar escapes its declared series/range/listing.", nameof(bars));
            if (present.TryGetValue(bar.Key.OpenUtc, out string? hash) && hash != bar.RevisionHash)
                issues.Add(new(new(bar.Key.OpenUtc, bar.EndExclusiveUtc), HistoryCoverageIssueKind.Conflict, "revision-conflict"));
            present[bar.Key.OpenUtc] = bar.RevisionHash;
        }
        DateTimeOffset next = range.StartUtc;
        foreach (DateTimeOffset open in present.Keys)
        {
            if (next < open) AddMissing(next, open);
            next = series.Interval.EndExclusive(open);
        }
        if (next < range.EndExclusiveUtc) AddMissing(next, range.EndExclusiveUtc);
        if (knownIssues is not null)
            foreach (HistoryCoverageIssue issue in knownIssues)
            {
                if (!range.Contains(issue.Range) || issue.Kind is HistoryCoverageIssueKind.NotApplicable or HistoryCoverageIssueKind.Gap)
                    throw new ArgumentException("External quality cannot manufacture coverage or listing evidence.", nameof(knownIssues));
                issues.Add(issue);
            }
        return new(series, range, expected, present.Count, issues);

        void AddMissing(DateTimeOffset from, DateTimeOffset to)
        {
            if (listing is not null && from < listing.FirstOpenUtc)
            {
                DateTimeOffset beforeListingEnd = listing.FirstOpenUtc < to ? listing.FirstOpenUtc : to;
                HistoryTimeRange notApplicable = new(from, beforeListingEnd);
                expected -= series.Interval.CountBars(notApplicable);
                issues.Add(new(notApplicable, HistoryCoverageIssueKind.NotApplicable, listing.EvidenceId));
                from = beforeListingEnd;
            }
            if (from < to) issues.Add(new(new(from, to), present.Count == 0 && listing is null
                ? HistoryCoverageIssueKind.Unknown : HistoryCoverageIssueKind.Gap, "missing-closed-bar"));
        }
    }
}
