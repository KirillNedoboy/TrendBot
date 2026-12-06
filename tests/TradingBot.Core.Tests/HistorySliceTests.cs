using TradingBot.Core;
using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistorySliceTests
{
    [Fact]
    public void EligiblePrefixIgnoresFuturePriceChangesAndInputPermutation()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(3));
        HistoryBarObservation first = new(HistoryFixtures.Bar(series, range.StartUtc), 1);
        HistoryBarObservation delayed = new(HistoryFixtures.Bar(series, range.StartUtc.AddHours(1), modeledDelay: TimeSpan.FromHours(1)), 2);
        HistoryBarObservation future = new(HistoryFixtures.Bar(series, range.StartUtc.AddHours(2)), 3);
        HistoryAccessPolicy policy = HistoryFixtures.Policy(range, series);
        CausalEventCursor cut = new(new(range.StartUtc.AddHours(2)), 2);
        HistorySlice slice = new(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [first, delayed, future], policy);
        HistoryBarObservation changedFuture = new(HistoryFixtures.Bar(series, future.Revision.Key.OpenUtc, HistoryFixtures.Values(volume: 2m)), 3);
        HistorySlice repeated = new(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [changedFuture, delayed, first], policy);
        Assert.Equal(first, Assert.Single(slice.Bars));
        Assert.Equal(slice.Identity, repeated.Identity);
        Assert.Equal(HistoryCoverageState.Partial, slice.Coverage.State);
        HistorySlice boundary = new(HistoryFixtures.DatasetId, series, range, new(new(range.EndExclusiveUtc), 2), HistoryAvailabilityMode.Modeled, [future, delayed, first], policy);
        Assert.Collection(boundary.Bars, bar => Assert.Equal(1, bar.StableSequence),
            bar => Assert.Equal(2, bar.StableSequence));
        Assert.Equal(delayed, boundary.Bars[1]);
    }

    [Fact]
    public void ObservedAndModeledSlicesAreDifferentAndUnknownClockIsNotEligible()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(1));
        HistoryBarObservation archive = new(HistoryFixtures.Bar(series, range.StartUtc), 1);
        HistoryAccessPolicy policy = HistoryFixtures.Policy(range, series);
        HistorySlice observed = new(HistoryFixtures.DatasetId, series, range, new(new(range.EndExclusiveUtc), 1), HistoryAvailabilityMode.Observed, [archive], policy);
        HistorySlice modeled = new(HistoryFixtures.DatasetId, series, range, observed.Cut, HistoryAvailabilityMode.Modeled, [archive], policy);
        Assert.Empty(observed.Bars);
        Assert.Equal(HistoryCoverageState.Unknown, observed.Coverage.State);
        Assert.Single(modeled.Bars);
        Assert.NotEqual(observed.Identity, modeled.Identity);
        HistoryBarObservation unknown = new(HistoryFixtures.Bar(series, range.StartUtc, unknownAvailability: true), 1);
        Assert.False(unknown.IsEligible(modeled.Cut, HistoryAvailabilityMode.Modeled));
    }

    [Fact]
    public void DuplicateSourcesAreIdempotentButConflictsAndSequenceReuseFailClosed()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(2));
        HistoryBarObservation first = new(HistoryFixtures.Bar(series, range.StartUtc), 1);
        HistoryBarObservation duplicate = new(HistoryFixtures.Bar(series, range.StartUtc, artifact: "another-source"), 1);
        HistoryAccessPolicy policy = HistoryFixtures.Policy(range, series);
        CausalEventCursor cut = new(new(range.EndExclusiveUtc), 2);
        HistorySlice slice = new(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [first, duplicate, first], policy);
        HistorySlice reverse = new(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [duplicate, first], policy);
        Assert.Equal(2, Assert.Single(slice.Bars).Revision.Sources.Count);
        Assert.Equal(slice.Identity, reverse.Identity);
        HistoryBarObservation conflict = new(HistoryFixtures.Bar(series, range.StartUtc, HistoryFixtures.Values(volume: 2m)), 1);
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [first, conflict], policy));
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [first, new(first.Revision, 2)], policy));
        HistoryBarObservation sameSequence = new(HistoryFixtures.Bar(series, range.StartUtc.AddHours(1)), 1);
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(HistoryFixtures.DatasetId, series, range, cut, HistoryAvailabilityMode.Modeled, [first, sameSequence], policy));
    }

    [Fact]
    public void CoverageDistinguishesUnprovenMissingPrelistingConflictsAndCorruption()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(3));
        HistoryBarRevision bar = HistoryFixtures.Bar(series, range.StartUtc.AddHours(1));
        HistoryCoverage unknown = HistoryCoverage.Calculate(series, range, []);
        Assert.Equal(HistoryCoverageState.Unknown, unknown.State);
        Assert.Equal(HistoryCoverageIssueKind.Unknown, Assert.Single(unknown.Issues).Kind);
        HistoryListingEvidence listing = new(series, bar.Key.OpenUtc, "synthetic-listing-receipt");
        HistoryCoverage partial = HistoryCoverage.Calculate(series, range, [bar], listing);
        Assert.Equal(2, partial.ExpectedBars);
        Assert.Equal(1, partial.ActualBars);
        Assert.Equal(HistoryCoverageState.Partial, partial.State);
        Assert.Contains(partial.Issues, i => i.Kind == HistoryCoverageIssueKind.NotApplicable && i.Reason == listing.EvidenceId);
        Assert.Contains(partial.Issues, i => i.Kind == HistoryCoverageIssueKind.Gap && i.Range.StartUtc == range.StartUtc.AddHours(2));
        HistoryBarRevision conflict = HistoryFixtures.Bar(series, bar.Key.OpenUtc, HistoryFixtures.Values(volume: 2m));
        Assert.Equal(HistoryCoverageState.Conflict, HistoryCoverage.Calculate(series, range, [bar, conflict]).State);
        Assert.Equal(HistoryCoverageState.Corrupt, HistoryCoverage.Calculate(series, range, [bar], knownIssues: [new(range, HistoryCoverageIssueKind.Corrupt, "bad-source")]).State);
        Assert.Throws<ArgumentException>(() => HistoryCoverage.Calculate(series, range, [HistoryFixtures.Bar(series, range.StartUtc)], listing));
        Assert.Throws<ArgumentException>(() => HistoryCoverage.Calculate(series, range, [], knownIssues: [new(range, HistoryCoverageIssueKind.NotApplicable, "404-is-not-listing") ]));
    }

    [Fact]
    public void CallerCannotMutateAcceptedSliceThroughItsInputCollection()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        List<HistoryBarObservation> rows = [new(HistoryFixtures.Bar(source, range.StartUtc), 1)];
        HistorySlice slice = HistoryFixtures.Slice(source, target, range, rows);
        string identity = slice.Identity;
        rows.Add(new(HistoryFixtures.Bar(source, range.StartUtc.AddHours(1)), 2));
        Assert.Single(slice.Bars);
        Assert.Equal(identity, slice.Identity);
        Assert.Equal(1, slice.Coverage.ActualBars);
    }

    [Fact]
    public void LateDuplicateProvenanceCannotLeakIntoAnEarlierObservedSlice()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(1));
        HistoryBarRevision early = HistoryFixtures.Bar(series, range.StartUtc,
            artifact: "observed-first", observedAt: range.EndExclusiveUtc);
        HistoryBarRevision late = HistoryFixtures.Bar(series, range.StartUtc,
            artifact: "observed-later", observedAt: range.EndExclusiveUtc.AddHours(1));
        HistoryBarRevision merged = early.MergeSources(late);
        HistoryAccessPolicy policy = HistoryFixtures.Policy(range, series);
        CausalEventCursor cut = new(new(range.EndExclusiveUtc.AddSeconds(1)), 1);
        HistorySlice before = new(HistoryFixtures.DatasetId, series, range, cut,
            HistoryAvailabilityMode.Observed, [new(early, 1)], policy);
        HistorySlice after = new(HistoryFixtures.DatasetId, series, range, cut,
            HistoryAvailabilityMode.Observed, [new(merged, 1)], policy);
        Assert.Equal(before.Identity, after.Identity);
        Assert.Equal(early.Sources[0], Assert.Single(Assert.Single(after.Bars).Revision.Sources));
        Assert.Equal(2, merged.Sources.Count);
        HistorySlice laterCut = new(HistoryFixtures.DatasetId, series, range,
            new(new(range.EndExclusiveUtc.AddHours(1)), 1), HistoryAvailabilityMode.Observed,
            [new(merged, 1)], policy);
        Assert.Equal(2, Assert.Single(laterCut.Bars).Revision.Sources.Count);
    }
}
