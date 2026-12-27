using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchDonchianTests
{
    private static readonly DateTimeOffset Epoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ClosedClassificationUsesFixedFiftyFiveBarPrefix(int hours)
    {
        List<ScreenerBar> bars = History(hours);
        bars.Add(Make(55, 100, 120, 95, 112, hours, 200));
        bars.Add(Make(56, 20, 999, 10, 20, hours));

        DonchianResearchCut decision = ResearchDonchian.Detect(bars, At(bars[55]), 55);
        DonchianResearchEvent claim = Assert.Single(decision.Events);
        Assert.Equal(DonchianResearchStatus.Ready, decision.Status);
        Assert.Equal(Direction.Long, claim.Direction);
        Assert.Equal(DonchianBreakoutKind.Accepted, claim.Kind);
        Assert.Equal(110m, claim.Level);
        Assert.Equal(90m, claim.OppositeLevel);
        Assert.Equal(0.48m, claim.Efficiency);
        Assert.Equal(0.36m, claim.CloseLocation);
        Assert.Equal(2m, claim.BaseVolumeRatio);
        Assert.Equal("donchian-test-0", claim.AnchorBarId);
        Assert.Equal<DonchianResearchEvent>(decision.Events,
            ResearchDonchian.Detect(bars.Take(56).ToArray(), At(bars[55]), 55).Events);
    }

    [Fact]
    public void OutsideBarIsNotAnArtificialTwoSidedReversal()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 80, 87));
        var events = ResearchDonchian.Detect(bars, At(bars[55]), 55).Events;
        Assert.Collection(events,
            up => Assert.Equal(DonchianBreakoutKind.OppositeSideClose, up.Kind),
            down => Assert.Equal(DonchianBreakoutKind.Accepted, down.Kind));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WickReturningToEitherBoundaryCountsAsFailed(bool upside)
    {
        List<ScreenerBar> bars = History();
        bars.Add(upside ? Make(55, 100, 120, 95, 110) : Make(55, 100, 105, 80, 90));
        DonchianResearchEvent seen = Assert.Single(ResearchDonchian.Detect(bars, At(bars[55]), 55).Events);
        Assert.Equal(DonchianBreakoutKind.Failed, seen.Kind);
        Assert.Equal(upside ? Direction.Long : Direction.Short, seen.Direction);
        Assert.Equal(upside ? Direction.Short : Direction.Long, seen.FailedBreakoutReversalSide);
    }

    [Fact]
    public void DualWickFailureDoesNotSelectAnUnobservableReversalSide()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 80, 100));
        IReadOnlyList<DonchianResearchEvent> events = ResearchDonchian.Detect(bars, At(bars[55]), 55).Events;
        Assert.Equal(2, events.Count);
        Assert.All(events, entry =>
        {
            Assert.Equal(DonchianBreakoutKind.Failed, entry.Kind);
            Assert.True(entry.IsOutsideBar);
            Assert.Null(entry.FailedBreakoutReversalSide);
        });
    }

    [Fact]
    public void HistoricalRepairDoesNotMakeAnEarlierDecisionEligible()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112));
        bars.Add(Make(56, 100, 120, 95, 112));
        ScreenerBar missing = bars[20];
        bars[20] = new ScreenerBar(missing.SourceId, missing.Bar, missing.QuoteVolume,
            bars[56].ReceiveTime, bars[56].AvailabilityTime, 57);
        Assert.Equal(DonchianResearchStatus.NotVisible,
            ResearchDonchian.Detect(bars, At(bars[56]), 55).Status);
    }

    [Fact]
    public void EqualEdgesWithoutWickDoNotBreakAndZeroRangeIsUnknown()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 110, 110, 110, 110));
        DonchianResearchCut result = ResearchDonchian.Detect(bars, At(bars[55]), 55);
        Assert.Equal(DonchianResearchStatus.Ready, result.Status);
        Assert.Empty(result.Events);
        Assert.Null(result.Efficiency);
        Assert.Null(result.CloseLocation);
    }

    [Fact]
    public void DelayedVisibilityMissingBarsAndMixedSourcesFailClosed()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112));
        var early = new CausalEventCursor(new(bars[^1].CloseTime.Value), 56);
        Assert.Equal(DonchianResearchStatus.NotVisible, ResearchDonchian.Detect(bars, early, 55).Status);
        Assert.Equal(DonchianResearchStatus.NotVisible,
            ResearchDonchian.Detect(bars, new(bars[^1].AvailabilityTime, 55), 55).Status);
        Assert.Equal(DonchianResearchStatus.Warmup, ResearchDonchian.Detect(bars, At(bars[^1]), 54).Status);
        bars[1] = Make(0, 100, 110, 90, 100);
        Assert.Equal(DonchianResearchStatus.InvalidHistory, ResearchDonchian.Detect(bars, At(bars[^1]), 55).Status);
        bars[1] = Make(1, 100, 110, 90, 100, source: "other");
        Assert.Equal(DonchianResearchStatus.InvalidHistory, ResearchDonchian.Detect(bars, At(bars[^1]), 55).Status);
    }

    [Fact]
    public void TrackingKeepsOriginalLevelsAndStopsAtOppositeClose()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112));
        bars.Add(Make(56, 112, 125, 109, 114));
        bars.Add(Make(57, 114, 118, 84, 85));
        bars.Add(Make(58, 85, 130, 83, 113));
        CausalEventCursor cursor = At(bars[58]);
        DonchianResearchTrack tracked = ResearchDonchian.Track(bars, cursor, 55, 58, Direction.Long);
        Assert.Equal(DonchianResearchTrackState.Invalidated, tracked.State);
        Assert.Equal(2, tracked.AgeBars);
        Assert.Equal(125m, tracked.Extreme);
        Assert.Equal(1, tracked.FirstRetestAgeBars);
        Assert.Equal(110m, tracked.Event!.Level);
        Assert.Equal(bars[57].CloseTime, tracked.ObservedAt);
    }

    [Fact]
    public void IneligibleFutureCannotBeReadByTracker()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112));
        bars.Add(Make(56, 112, 125, 109, 114));
        DonchianResearchTrack tracked = ResearchDonchian.Track(bars, At(bars[55]), 55, 56, Direction.Long);
        Assert.Equal(DonchianResearchTrackState.NotVisible, tracked.State);
        Assert.Null(tracked.Extreme);
    }

    [Fact]
    public void ZeroReferenceVolumeIsUnknownAndNeverBlocksAnEvent()
    {
        List<ScreenerBar> bars = History(volume: 0);
        bars.Add(Make(55, 100, 120, 95, 112));
        Assert.Null(Assert.Single(ResearchDonchian.Detect(bars, At(bars[55]), 55).Events).BaseVolumeRatio);
    }

    [Fact]
    public void ExistingVolumeGateDoesNotRequireFlowAndUsesCurrentIncludedMean()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112, volume: 200));
        DonchianGateStudy study = ResearchDonchian.StudyGates(bars, At(bars[55]), 55, 0.000001m);
        Assert.Equal(105m, study.ExistingVolumeMean);
        Assert.True(study.LongArms.WickOnly);
        Assert.True(study.LongArms.VolumeOnly);
        Assert.False(study.LongArms.FlowOnly);
        Assert.False(study.LongArms.VolumeAndFlow);
        Assert.False(study.ShortArms.VolumeOnly);
    }

    [Fact]
    public void FourHourFlowIsUnknownWithoutErasingWickEvidence()
    {
        List<ScreenerBar> bars = History(4);
        bars.Add(Make(55, 100, 120, 95, 112, hours: 4));
        DonchianGateStudy study = ResearchDonchian.StudyGates(bars, At(bars[55]), 55, 0.000001m);
        Assert.True(study.LongArms.WickOnly);
        Assert.Null(study.LongArms.FlowOnly);
        Assert.Null(study.LongArms.VolumeOnly);
        Assert.Equal("legacy-flow-not-qualified-at-4h", study.UnknownReason);
    }

    [Fact]
    public void TrackingAvailabilityReflectsTheLatestAdmittedPrefixObservation()
    {
        List<ScreenerBar> bars = History();
        bars.Add(Make(55, 100, 120, 95, 112));
        bars.Add(Make(56, 112, 125, 109, 114));
        bars.Add(Make(57, 114, 118, 111, 115));
        ScreenerBar missing = bars[56];
        UtcTimestamp delayed = new(bars[57].CloseTime.Value.AddMinutes(2));
        bars[56] = new ScreenerBar(missing.SourceId, missing.Bar, missing.QuoteVolume, delayed, delayed, 59);

        Assert.Equal(DonchianResearchTrackState.NotVisible,
            ResearchDonchian.Track(bars, At(bars[57]), 55, 57, Direction.Long).State);
        DonchianResearchTrack result = ResearchDonchian.Track(bars, new(delayed, 59), 55, 57, Direction.Long);
        Assert.Equal(DonchianResearchTrackState.Returned, result.State);
        Assert.Equal(bars[57].CloseTime, result.ObservedAt);
        Assert.Equal(delayed, result.AvailableAt);
    }

    private static List<ScreenerBar> History(int hours = 1, decimal volume = 100)
        => Enumerable.Range(0, 55).Select(i => Make(i, 100, 110, 90, 100, hours, volume)).ToList();

    private static ScreenerBar Make(int i, decimal open, decimal high, decimal low, decimal close,
        int hours = 1, decimal volume = 100, string source = "fixture")
    {
        UtcTimestamp start = new(Epoch.AddHours(i * hours));
        UtcTimestamp end = new(start.Value.AddHours(hours));
        UtcTimestamp ready = new(end.Value.AddSeconds(1));
        Bar bar = new($"donchian-test-{i}", new InstrumentId("TESTUSDT"), end, start, end,
            new Price(open), new Price(high), new Price(low), new Price(close), new Quantity(volume));
        return new ScreenerBar(source, bar, volume, ready, ready, i + 1);
    }

    private static CausalEventCursor At(ScreenerBar bar) => new(bar.AvailabilityTime, bar.StableSequence);

}
