namespace TradingBot.Core.History;

public sealed record HistoryBarObservation
{
    public HistoryBarRevision Revision { get; }
    public long StableSequence { get; }

    public HistoryBarObservation(HistoryBarRevision revision, long stableSequence)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stableSequence);
        Revision = revision; StableSequence = stableSequence;
    }

    public bool IsEligible(CausalEventCursor cut, HistoryAvailabilityMode mode)
    {
        ArgumentNullException.ThrowIfNull(cut);
        ContractGuard.RequireDefined(mode, nameof(mode));
        return Revision.EndExclusiveUtc <= cut.AsOf.Value && StableSequence <= cut.MaxStableSequence
            && Revision.AvailableAt(mode) is { } at && at <= cut.AsOf.Value;
    }
}

public sealed class HistorySlice
{
    public string DatasetId { get; }
    public MarketSeriesKey Series { get; }
    public HistoryTimeRange Range { get; }
    public CausalEventCursor Cut { get; }
    public HistoryAvailabilityMode AvailabilityMode { get; }
    public HistoryAccessPolicy AccessPolicy { get; }
    public HistoryListingEvidence? Listing { get; }
    public ImmutableValueList<HistoryBarObservation> Bars { get; }
    public HistoryCoverage Coverage { get; }
    public string Identity { get; }

    public HistorySlice(string datasetId, MarketSeriesKey series, HistoryTimeRange range, CausalEventCursor cut,
        HistoryAvailabilityMode availabilityMode, IEnumerable<HistoryBarObservation> bars,
        HistoryAccessPolicy accessPolicy, HistoryListingEvidence? listing = null,
        IEnumerable<HistoryCoverageIssue>? knownIssues = null)
    {
        SignalContractHash.RequireSha256(datasetId, nameof(datasetId));
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(cut);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(accessPolicy);
        ContractGuard.RequireDefined(availabilityMode, nameof(availabilityMode));
        accessPolicy.RequireAllowed(series, range);
        SortedDictionary<DateTimeOffset, HistoryBarObservation> selected = [];
        Dictionary<long, DateTimeOffset> sequences = [];
        foreach (HistoryBarObservation observation in bars)
        {
            if (!observation.IsEligible(cut, availabilityMode)) continue;
            HistoryBarRevision revision = observation.Revision;
            if (revision.Key.Series != series || !range.Contains(revision.Key.OpenUtc) || revision.EndExclusiveUtc > range.EndExclusiveUtc)
                throw new ArgumentException("Eligible bar escapes the requested series/range.", nameof(bars));
            if (revision.Derivation is null && revision.Sources.Any(s => s.AvailableAt(availabilityMode) is not { } at || at > cut.AsOf.Value))
                revision = new(revision.Key, revision.Values,
                    new(revision.Sources.Where(s => s.AvailableAt(availabilityMode) is { } at && at <= cut.AsOf.Value)), null);
            if (sequences.TryGetValue(observation.StableSequence, out DateTimeOffset open) && open != revision.Key.OpenUtc)
                throw new InvalidOperationException("Dataset stable sequence identifies different bars.");
            sequences[observation.StableSequence] = revision.Key.OpenUtc;
            if (selected.TryGetValue(revision.Key.OpenUtc, out HistoryBarObservation? prior))
            {
                if (prior.StableSequence != observation.StableSequence) throw new InvalidOperationException("Accepted bar has conflicting dataset sequences.");
                selected[revision.Key.OpenUtc] = new(prior.Revision.MergeSources(revision), observation.StableSequence);
            }
            else selected.Add(revision.Key.OpenUtc, ReferenceEquals(revision, observation.Revision)
                ? observation : new(revision, observation.StableSequence));
        }
        DatasetId = datasetId; Series = series; Range = range; Cut = cut;
        AvailabilityMode = availabilityMode; AccessPolicy = accessPolicy; Listing = listing;
        Bars = new(selected.Values);
        Coverage = HistoryCoverage.Calculate(series, range, Bars.Select(static b => b.Revision), listing, knownIssues);
        Identity = SignalContractHash.Compute(new
        {
            Version = "history-slice-v1",
            DatasetId,
            Series = series.Identity,
            Range,
            Cut,
            AvailabilityMode,
            AccessPolicy = accessPolicy.Identity,
            Listing,
            Bars = Bars.Select(b => new { b.Revision.RevisionHash, b.StableSequence, AvailableAt = b.Revision.AvailableAt(availabilityMode), Sources = b.Revision.Sources.Select(static s => s.Identity) }),
            Coverage.Issues
        });
    }
}
