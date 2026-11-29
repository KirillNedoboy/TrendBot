using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class MarketStructureEvidenceTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InstrumentId Instrument = new("TESTUSDT");
    private static readonly decimal[] Closes = [100m, 102m, 99m, 104m, 101m, 106m, 103m, 108m, 105m, 110m, 107m, 112m, 114m, 116m];

    [Fact]
    public void StructureTimelineUsesExistingLevelMathAndDoesNotExposeFuturePivots()
    {
        ScreenerBar[] bars = Bars(Closes);
        CausalEventCursor cut = Cursor(bars[10]);
        PriceContextFeatureInput prefix = Input(bars[..11]);
        PriceContextFeatureInput future = Input(bars);
        PriceContextStructureTimeline first = PriceContextFeatureCalculator.CalculateStructureTimeline(prefix, cut, Configuration(), false);
        PriceContextStructureTimeline second = PriceContextFeatureCalculator.CalculateStructureTimeline(future, cut, Configuration(), false);
        Assert.Equal(CoreJsonSerializer.Serialize(first.Frames), CoreJsonSerializer.Serialize(second.Frames));
        Assert.Equal(CoreJsonSerializer.Serialize(first.Pivots), CoreJsonSerializer.Serialize(second.Pivots));
        PriceContextFeatureResult original = PriceContextFeatureCalculator.Calculate(prefix, cut, Configuration());
        Assert.Equal(original.StructuralLevels.Support, first.Frames[^1].SupportAfter);
        Assert.Equal(original.StructuralLevels.Resistance, first.Frames[^1].ResistanceAfter);
        Assert.All(first.Pivots, pivot => Assert.True(pivot.ConfirmationTime.Value <= cut.AsOf.Value));
    }

    [Fact]
    public void RightWindowAndDelayedAvailabilityAreBothRequiredForASwing()
    {
        ScreenerBar[] bars = Bars([100m, 104m, 101m, 106m, 102m]);
        ScreenerBar right = bars[2];
        UtcTimestamp delayed = new(right.CloseTime.Value.AddMinutes(5));
        bars[2] = new ScreenerBar(right.SourceId, right.Bar, right.QuoteVolume, delayed, delayed, right.StableSequence);
        PriceContextStructureTimeline before = PriceContextFeatureCalculator.CalculateStructureTimeline(Input(bars),
            new CausalEventCursor(new UtcTimestamp(delayed.Value.AddTicks(-1)), right.StableSequence), Configuration(), false);
        Assert.DoesNotContain(before.Pivots, pivot => pivot.PivotBar.Bar.EventId == bars[1].Bar.EventId);
        PriceContextStructureTimeline after = PriceContextFeatureCalculator.CalculateStructureTimeline(Input(bars),
            new CausalEventCursor(delayed, right.StableSequence), Configuration(), false);
        PriceContextPivotEvidence pivot = Assert.Single(after.Pivots,
            item => item.PivotBar.Bar.EventId == bars[1].Bar.EventId);
        Assert.Equal(right.CloseTime, pivot.ClosedBarTime);
        Assert.Equal(delayed, pivot.ConfirmationTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwingDirectionZonesAndBufferedBreaksAreDirectionalAndCausal(bool mirror)
    {
        decimal[] prices = mirror ? Closes.Select(price => 220m - price).ToArray() : Closes;
        MarketStructureEvidence evidence = Evidence(Bars(prices));
        Assert.Equal(mirror ? StructuralDirection.Down : StructuralDirection.Up, evidence.Direction);
        Assert.Contains(evidence.Swings, swing => swing.Classification == (mirror
            ? SwingClassification.LowerLow : SwingClassification.HigherHigh));
        Assert.Contains(evidence.Events, item => item.Kind == StructureEventKind.Bos
            && item.Direction == (mirror ? Direction.Short : Direction.Long));
        Assert.All(evidence.ActiveZones, zone =>
        {
            Assert.True(zone.Lower <= zone.Anchor && zone.Anchor <= zone.Upper);
            Assert.True(zone.ExtremeAt.Value < zone.ConfirmedAt.Value);
            Assert.True(zone.ConfirmedAt.Value <= zone.AvailableAt.Value);
            Assert.Equal("15m", zone.Timeframe);
        });
    }

    [Fact]
    public void LocalAndHigherTimeframeStructureRemainSeparate()
    {
        ScreenerBar[] local = Bars(Closes);
        ScreenerBar[] higher = Bars(Closes.Select(price => 220m - price).ToArray(), minutes: 60, sequenceStart: 1000);
        PriceContextFeatureInput input = Input(local, higher);
        CausalEventCursor cut = new(new UtcTimestamp(higher[^1].AvailabilityTime.Value.AddSeconds(1)), 10000);
        PriceContextStructureTimeline setup = PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, Configuration(), false);
        PriceContextStructureTimeline htf = PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, Configuration(), true);
        Assert.Equal("15m", setup.Timeframe);
        Assert.Equal("1h", htf.Timeframe);
        Assert.Equal(StructuralDirection.Up, MarketStructureEvaluator.Evaluate(setup).Direction);
        Assert.Equal(StructuralDirection.Down, MarketStructureEvaluator.Evaluate(htf).Direction);
        Assert.NotEqual(setup.Channel.Center, htf.Channel.Center);
        Assert.All(htf.Pivots, pivot => Assert.StartsWith("60-", pivot.PivotBar.Bar.EventId));
    }

    [Fact]
    public void DonchianUsesPriorBarsAndMissingHistoryStaysUnknown()
    {
        decimal[] closes = Enumerable.Range(0, 145).Select(index => 100m + index % 10).ToArray();
        closes[^1] = 500m;
        MarketStructureEvidence evidence = Evidence(Bars(closes));
        DonchianChannelEvidence channel = Assert.Single(evidence.Donchian, item => item.Period == 13);
        Assert.Equal(109.2m, channel.Upper);
        Assert.NotEqual(evidence.Timeline.Frames[^1].Bar.Bar.EventId, channel.UpperSourceEventId);
        MarketStructureEvidence current = MarketStructureEvaluator.EvaluateCurrent(evidence.Timeline);
        Assert.Equal(evidence with { DonchianTrace = new([]) }, current);
        MarketStructureEvidence shortHistory = Evidence(Bars(Closes));
        Assert.Null(Assert.Single(shortHistory.Donchian, item => item.Period == 144).Upper);
    }

    [Fact]
    public void RegimeRequiresDistinctConfirmationsAndRestoresWithoutDuplicateCounting()
    {
        MarketRegimePolicy policy = new("fixture-regime-v1", 2, 2);
        MarketRegimeSnapshot initial = MarketRegimeSnapshot.Initial(Instrument, "15m", policy);
        MarketStructureEvidence firstEvidence = Evidence(Bars(Closes[..12]));
        MarketRegimeSnapshot first = MarketRegimeProjector.Apply(initial, firstEvidence, policy).Snapshot;
        Assert.Equal(MarketRegime.Unknown, first.Confirmed);
        Assert.Equal(1, first.PendingCount);
        Assert.Equal(MarketRegimeTransitionStatus.Duplicate, MarketRegimeProjector.Apply(first, firstEvidence, policy).Status);
        MarketRegimeSnapshot restored = CoreJsonSerializer.Deserialize<MarketRegimeSnapshot>(CoreJsonSerializer.Serialize(first));
        MarketStructureEvidence next = Evidence(Bars(Closes[..13]));
        MarketRegimeSnapshot second = MarketRegimeProjector.Apply(restored, next, policy).Snapshot;
        Assert.Equal(MarketRegime.TrendUp, second.Confirmed);
        Assert.Equal(CoreJsonSerializer.Serialize(MarketRegimeProjector.Apply(first, next, policy).Snapshot),
            CoreJsonSerializer.Serialize(second));
        Assert.Null(second.SpreadPercent);
        Assert.Null(second.ObservedDepth);
        Assert.NotNull(second.TrendEfficiency);
    }

    [Fact]
    public void UnknownRegimePolicyAndWrongPartitionCannotBecomeReady()
    {
        MarketStructureEvidence evidence = Evidence(Bars(Closes));
        MarketRegimePolicy missing = new("fixture-unknown", null, null);
        MarketRegimeSnapshot unknown = MarketRegimeProjector.Apply(
            MarketRegimeSnapshot.Initial(Instrument, "15m", missing), evidence, missing).Snapshot;
        Assert.Equal(MarketRegime.Unknown, unknown.Confirmed);
        Assert.Equal("regime-policy-unknown", unknown.UnknownReason);
        MarketRegimePolicy policy = new("fixture", 2, 2);
        MarketRegimeSnapshot other = MarketRegimeSnapshot.Initial(new InstrumentId("OTHERUSDT"), "15m", policy);
        MarketRegimeTransition rejected = MarketRegimeProjector.Apply(other, evidence, policy);
        Assert.Equal(MarketRegimeTransitionStatus.PolicyMismatch, rejected.Status);
        Assert.Same(other, rejected.Snapshot);
    }

    [Fact]
    public void ChannelTraceMatchesExistingCoreAtEveryCausalPrefix()
    {
        ScreenerBar[] bars = Bars(Closes);
        MarketStructureEvidence complete = Evidence(bars);
        foreach (PriceContextChannelPoint point in complete.Timeline.ChannelTrace)
        {
            ScreenerBar current = Assert.Single(bars, bar => bar.Bar.EventId == point.SourceEventId);
            PriceContextChannel original = PriceContextFeatureCalculator.Calculate(Input(bars), Cursor(current), Configuration()).Channel;
            Assert.Equal(original.Center, point.Center);
            Assert.Equal(original.Lower, point.Lower);
            Assert.Equal(original.Upper, point.Upper);
        }
    }

    [Fact]
    public void OpenHigherTimeframeAndUnrecoveredGapCannotSupplyReadyStructure()
    {
        ScreenerBar[] local = Bars(Closes);
        ScreenerBar[] higher = Bars(Closes, minutes: 60, sequenceStart: 100);
        CausalEventCursor cut = Cursor(local[^1]);
        PriceContextStructureTimeline htf = PriceContextFeatureCalculator.CalculateStructureTimeline(
            Input(local, higher), cut, Configuration(), true);
        Assert.All(htf.Frames, frame => Assert.True(frame.Bar.CloseTime.Value <= cut.AsOf.Value));
        Assert.DoesNotContain(htf.Frames, frame => frame.Bar.Bar.EventId == higher[^1].Bar.EventId);
        ScreenerBar[] gap = local.Where((_, index) => index != local.Length - 2).ToArray();
        MarketStructureEvidence unavailable = Evidence(gap);
        Assert.NotEqual(PriceContextFeatureState.Ready, unavailable.Timeline.State);
        Assert.Empty(unavailable.ActiveZones);
    }

    [Fact]
    public void RegimeRequiresHysteresisOnDirectionChangesAndDoesNotAdvanceOnLateInput()
    {
        MarketRegimePolicy policy = new("fixture", 2, 2);
        MarketStructureEvidence firstEvidence = Evidence(Bars(Closes[..12]));
        MarketRegimeSnapshot first = MarketRegimeProjector.Apply(
            MarketRegimeSnapshot.Initial(Instrument, "15m", policy), firstEvidence, policy).Snapshot;
        MarketStructureEvidence nextEvidence = Evidence(Bars(Closes[..13]));
        MarketRegimeSnapshot up = MarketRegimeProjector.Apply(first, nextEvidence, policy).Snapshot;
        MarketStructureEvidence opposite = Evidence(Bars(Closes)) with
        {
            Direction = StructuralDirection.Down,
            CenterSlope = -1m,
            NormalizedChannelWidth = nextEvidence.NormalizedChannelWidth + 1m
        };
        MarketRegimeSnapshot pending = MarketRegimeProjector.Apply(up, opposite, policy).Snapshot;
        Assert.Equal(MarketRegime.TrendUp, pending.Confirmed);
        Assert.Equal(MarketRegime.TrendDown, pending.Pending);
        Assert.Equal(1, pending.PendingCount);
        MarketRegimeTransition late = MarketRegimeProjector.Apply(pending, firstEvidence, policy);
        Assert.Equal(MarketRegimeTransitionStatus.Late, late.Status);
        Assert.Same(pending, late.Snapshot);
    }

    [Fact]
    public void DerivedChartValuesCannotBecomeAvailableBeforeTheirBarCloses()
    {
        ScreenerBar[] bars = Bars(Closes).Select(bar => new ScreenerBar(bar.SourceId, bar.Bar,
            bar.QuoteVolume, bar.Bar.OpenTime, bar.Bar.OpenTime, bar.StableSequence)).ToArray();
        CausalEventCursor cut = new(new UtcTimestamp(bars[^1].CloseTime.Value.AddSeconds(1)), bars[^1].StableSequence);
        MarketStructureEvidence evidence = MarketStructureEvaluator.Evaluate(
            PriceContextFeatureCalculator.CalculateStructureTimeline(Input(bars), cut, Configuration(), false));
        Dictionary<string, UtcTimestamp> closed = bars.ToDictionary(bar => bar.Bar.EventId, bar => bar.CloseTime, StringComparer.Ordinal);
        Assert.Equal(PriceContextFeatureState.Ready, evidence.Timeline.State);
        Assert.Contains(evidence.Timeline.ChannelTrace, point => point.SourceEventId == bars[^1].Bar.EventId);
        Assert.Contains(evidence.DonchianTrace, point => point.SourceEventId == bars[^1].Bar.EventId);
        Assert.All(evidence.Timeline.ChannelTrace, point => Assert.Equal(closed[point.SourceEventId], point.AvailableAt));
        Assert.All(evidence.DonchianTrace, point => Assert.Equal(closed[point.SourceEventId], point.AvailableAt));
    }

    private static MarketStructureEvidence Evidence(ScreenerBar[] bars)
    {
        PriceContextFeatureInput input = Input(bars);
        CausalEventCursor cut = Cursor(bars[^1]);
        return MarketStructureEvaluator.Evaluate(
            PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, Configuration(), false));
    }


    private static PriceContextFeatureConfiguration Configuration() => new("15m", "1h",
        new PriceContextFeatureVersion(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
        1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
        PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 1, 2, PriceContextMovingAverageKind.Ema,
        1, null, null, null);

    private static PriceContextFeatureInput Input(ScreenerBar[] bars, ScreenerBar[]? higher = null) =>
        new("fixture", Instrument, "15m", new UtcTimestamp(Start), bars, "1h", new UtcTimestamp(Start), higher ?? [], []);

    private static CausalEventCursor Cursor(ScreenerBar bar) =>
        new(new UtcTimestamp(bar.AvailabilityTime.Value.AddSeconds(1)), bar.StableSequence);

    private static ScreenerBar[] Bars(decimal[] closes, int minutes = 15, int sequenceStart = 0) =>
        closes.Select((close, index) =>
        {
            UtcTimestamp open = new(Start.AddMinutes(index * minutes));
            UtcTimestamp end = new(Start.AddMinutes((index + 1) * minutes));
            Bar bar = new($"{minutes}-{index}", Instrument, end, open, end, new Price(close - 0.05m),
                new Price(close + 0.2m), new Price(close - 0.2m), new Price(close), new Quantity(10m));
            UtcTimestamp available = new(end.Value.AddSeconds(1));
            return new ScreenerBar("fixture", bar, 100m, available, available, sequenceStart + index + 1);
        }).ToArray();
}
