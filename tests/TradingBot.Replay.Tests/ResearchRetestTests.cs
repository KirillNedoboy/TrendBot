using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchRetestTests
{
    private static readonly InstrumentId Instrument = new("SYNTHETIC");
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ConfirmFirstKeepsOldSetupWhenNewBreakoutAlsoConfirms(Direction side)
    {
        var path = Path(side);
        int last = path.Count - 1;
        var baseline = ResearchRetest.Baseline(path);
        var replace = ResearchRetest.Run(path, RetestReplacement.ReplaceLatest, RetestEntry.Current);
        Assert.Equal(baseline.Select(frame => frame.State), replace.Select(frame => frame.State));
        Assert.Equal("awaiting-retest", replace[last].State);
        Assert.Null(replace[last].Order);
        foreach (var policy in new[] { RetestReplacement.ConfirmFirst, RetestReplacement.KeepFirst, RetestReplacement.Structural })
        {
            var candidate = ResearchRetest.Run(path, policy, RetestEntry.Current)[last];
            Assert.Equal("confirmed", candidate.State);
            Assert.Equal(180, candidate.SetupIndex);
            Assert.Equal(side, candidate.Side);
            Assert.NotNull(candidate.Order);
            Assert.Equal(path[last].CloseTime.Value, candidate.Order.DecisionAt);
            Assert.Equal(TimeSpan.FromHours(1), candidate.Order.ExpiresAt - candidate.Order.DecisionAt);
        }
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void QuantizedInvalidOldLimitDoesNotSuppressFreshBreakout(Direction side)
    {
        var path = Path(side);
        int cut = path.Count - 1;
        decimal TickAt(int i) => i == cut ? 50m : 0.01m;
        var raw = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.Current)[cut];
        Assert.NotNull(raw.Order);
        decimal Snap(decimal x) => (side == Direction.Short ? decimal.Ceiling(x / 50m) : decimal.Floor(x / 50m)) * 50m;
        Assert.Equal(Snap(raw.Order.InitialStop), Snap(raw.Order.Price!.Value));
        var valid = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.Current,
            decisionTickAt: _ => .01m)[cut];
        Assert.NotNull(valid.Order);
        var rounded = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.Current,
            decisionTickAt: TickAt)[cut];
        Assert.Equal("awaiting-retest", rounded.State);
        Assert.Equal(cut, rounded.SetupIndex);
        Assert.Equal(180, rounded.RejectedSetupIndex);
        Assert.Equal("invalid-confirmation-geometry", rounded.RejectionReason);
        Assert.Null(rounded.Order);
        var market = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.MarketConfirmation,
            decisionTickAt: TickAt)[cut];
        Assert.Equal(180, market.SetupIndex);
        Assert.NotNull(market.Order);
        Assert.Equal(Snap(raw.Order.InitialStop), market.Order.InitialStop);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ReplaceLatestOnOriginalControlMovesSetupAndMatchesCanonicalStopAndLimit(Direction side)
    {
        List<ScreenerBar> path = Path(side);
        path.Add(Setup(183, 122.5m, 122m, 123m, side));
        path.Add(Setup(184, 124m, 123m, 124.5m, side, 12m));
        var baseline = ResearchRetest.Baseline(path);
        var control = ResearchRetest.Run(path, RetestReplacement.ReplaceLatest, RetestEntry.Current);
        Assert.Equal(baseline.Select(frame => frame.State), control.Select(frame => frame.State));
        var last = control[^1];
        Assert.Equal(182, last.SetupIndex);
        Assert.NotNull(last.Order);
        Assert.Equal(baseline[^1].Limit, last.Order.Price);
        Assert.Equal(baseline[^1].InitialStop, last.Order.InitialStop);
    }

    [Theory]
    [InlineData(RetestEntry.PassiveRetest, 180)]
    [InlineData(RetestEntry.StopEntry, 181)]
    [InlineData(RetestEntry.RetestClose, 181)]
    [InlineData(RetestEntry.MarketConfirmation, 182)]
    [InlineData(RetestEntry.Current, 182)]
    public void EachPolicyUsesAnIndependentCausalDecisionClock(RetestEntry entry, int first)
    {
        var path = Path(Direction.Long);
        var result = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, entry);
        var order = Assert.Single(result.Select(x => x.Order).OfType<RetestStudyOrder>());
        Assert.Equal(path[first].CloseTime.Value, order.DecisionAt);
        Assert.Equal(result.Take(first + 1),
            ResearchRetest.Run(path.Take(first + 1).ToArray(), RetestReplacement.ConfirmFirst, entry));
        if (entry == RetestEntry.PassiveRetest)
            Assert.Equal(118.9m, order.Price);
        if (entry == RetestEntry.StopEntry)
            Assert.Equal(120m, order.Price);
        if (entry is RetestEntry.RetestClose or RetestEntry.MarketConfirmation)
            Assert.Null(order.Price);
    }

    [Fact]
    public void RepeatTouchDoesNotMoveConfirmationTrigger()
    {
        var path = Path(Direction.Long);
        path[^1] = Setup(182, 119.5m, 118.8m, 121m, Direction.Long);
        path.Add(Setup(183, 120.5m, 120m, 121.5m, Direction.Long, 12m));
        var result = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.Current);
        Assert.Equal(2, result[182].TouchCount);
        Assert.Equal(120m, result[182].Trigger);
        Assert.True(result[182].MaxPenetrationAtr > result[181].MaxPenetrationAtr);
        Assert.Equal(result[181].FirstTouchRangeAtr, result[182].FirstTouchRangeAtr);
        Assert.Equal("confirmed", result[183].State);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void StopEntryFillsGapAtOpenAfterDecisionAndNeverAgainstEarlierRange(Direction side)
    {
        RetestStudyOrder order = new(Instrument, side, RetestEntry.StopEntry,
            Epoch, Epoch.AddMinutes(3), 120m, side == Direction.Long ? 110m : 130m)
        { SourceId = "synthetic-retest" };
        var bars = new[]
        {
            Minute(0, 118m, 110m, 130m),
            side == Direction.Long ? Minute(1, 125m, 123m, 126m) : Minute(1, 115m, 114m, 118m)
        };
        var fill = ResearchRetest.ModelFill(order, bars, Epoch.AddMinutes(2));
        Assert.Equal(RetestFillState.Filled, fill.State);
        Assert.Equal(Epoch.AddMinutes(1), fill.EarliestBarOpen);
        Assert.Equal(Epoch.AddMinutes(2), fill.EvidenceAvailableAt);
        Assert.Equal(side == Direction.Long ? 125m : 115m, fill.ModeledPrice);
    }

    [Fact]
    public void MissingOrUnavailableMinuteNeverBecomesAConfirmedNoFill()
    {
        RetestStudyOrder order = new(Instrument, Direction.Long, RetestEntry.Current,
            Epoch, Epoch.AddMinutes(3), 120m, 110m)
        { SourceId = "synthetic-retest" };
        Assert.Equal(RetestFillState.UnknownCoverage,
            ResearchRetest.ModelFill(order, [Minute(2, 125m, 119m, 127m)], Epoch.AddMinutes(3)).State);
        Assert.Equal(RetestFillState.Pending,
            ResearchRetest.ModelFill(order, [Minute(1, 125m, 119m, 127m)], Epoch.AddMinutes(1)).State);
        Assert.Equal(RetestFillState.Expired, ResearchRetest.ModelFill(order,
            [Minute(1, 125m, 121m, 127m), Minute(2, 125m, 121m, 127m)], Epoch.AddMinutes(3)).State);
    }

    [Fact]
    public void UsesFirstSubsequentMinuteForMarketAndRespectsInstrumentSource()
    {
        RetestStudyOrder order = new(Instrument, Direction.Long, RetestEntry.MarketConfirmation,
            Epoch, Epoch.AddMinutes(3), null, 110m)
        { SourceId = "synthetic-retest" };
        Assert.Equal(125m, ResearchRetest.ModelFill(order,
            [Minute(0, 121m, 120m, 122m), Minute(1, 125m, 121m, 127m)],
            Epoch.AddMinutes(2)).ModeledPrice);
        var foreign = MakeBar(new InstrumentId("FOREIGN"), Epoch.AddMinutes(1),
            TimeSpan.FromMinutes(1), 125m, 121m, 127m, 1m, 1);
        Assert.Equal(RetestFillState.UnknownCoverage,
            ResearchRetest.ModelFill(order, [foreign], Epoch.AddMinutes(2)).State);
    }

    [Fact]
    public void NoFillPostExpiryLabelSeparatesAmbiguityAndCensoring()
    {
        RetestNoFillPath Label(ScreenerBar[] bars, int through) => ResearchRetest.DiagnoseNoFill(
            Instrument, Direction.Long, 120m, 125m, 115m, Epoch.AddMinutes(3),
            Epoch.AddMinutes(5), bars, Epoch.AddMinutes(through));
        Assert.Equal(RetestNoFillPath.ContinuationWithoutReturn, Label([Minute(3, 124m, 121m, 126m)], 4));
        Assert.Equal(RetestNoFillPath.Ambiguous, Label([Minute(3, 124m, 119m, 126m)], 4));
        Assert.Equal(RetestNoFillPath.ReturnThenInvalidation,
            Label([Minute(3, 121m, 119m, 122m), Minute(4, 119m, 114m, 120m)], 5));
        Assert.Equal(RetestNoFillPath.ReturnThenContinuation,
            Label([Minute(3, 121m, 119m, 122m), Minute(4, 123m, 122m, 126m)], 5));
        Assert.Equal(RetestNoFillPath.ReturnWithoutResolution,
            Label([Minute(3, 121m, 119m, 122m), Minute(4, 121m, 120m, 122m)], 5));
        Assert.Equal(RetestNoFillPath.Pending, Label([Minute(3, 121m, 119m, 122m)], 4));
        Assert.Equal(RetestNoFillPath.UnknownCoverage, Label([Minute(3, 121m, 119m, 122m)], 5));
    }

    [Fact]
    public void RevokedPassiveOrderCannotBeFilledByLaterBar()
    {
        List<ScreenerBar> path = Path(Direction.Long);
        path[181] = Setup(181, 118m, 117m, 120m, Direction.Long);
        var frames = ResearchRetest.Run(path, RetestReplacement.KeepFirst, RetestEntry.PassiveRetest);
        var order = Assert.IsType<RetestStudyOrder>(frames[180].Order);
        Assert.Equal("cancelled", frames[181].State);
        DateTimeOffset active = order.DecisionAt;
        var minutes = Enumerable.Range(1, 241)
            .Select(i => MakeBar(Instrument, active.AddMinutes(i), TimeSpan.FromMinutes(1),
                122m, i == 240 ? 118m : 121m, 123m, 1m, i)).ToArray();
        DateTimeOffset asOf = active.AddMinutes(241);
        Assert.Equal(RetestFillState.Filled, ResearchRetest.ModelFill(order, minutes, asOf).State);
        Assert.Equal(RetestFillState.Cancelled, ResearchRetest.ModelSetupFill(order, frames, minutes, asOf).State);
        var reordered = frames.ToArray();
        (reordered[181], reordered[182]) = (reordered[182], reordered[181]);
        Assert.Throws<ArgumentException>(() => ResearchRetest.ModelSetupFill(order, reordered, minutes, asOf));
        reordered = frames.ToArray();
        reordered[182] = reordered[181];
        Assert.Throws<ArgumentException>(() => ResearchRetest.ModelSetupFill(order, reordered, minutes, asOf));
    }

    [Fact]
    public void SameInstrumentFromAnotherSourceCannotEvidenceFill()
    {
        var path = Path(Direction.Long);
        var decisions = ResearchRetest.Run(path, RetestReplacement.ConfirmFirst,
            RetestEntry.MarketConfirmation, executionSourceId: "venue-execution");
        var order = Assert.IsType<RetestStudyOrder>(decisions[^1].Order);
        var minute = MakeBar(Instrument, order.DecisionAt.AddMinutes(1), TimeSpan.FromMinutes(1),
            124m, 122m, 125m, 1m, 1);
        var correct = new ScreenerBar("venue-execution", minute.Bar, minute.QuoteVolume, minute.ReceiveTime,
            minute.AvailabilityTime, minute.StableSequence);
        Assert.Equal("venue-execution", order.SourceId);
        Assert.Equal(RetestFillState.UnknownCoverage, ResearchRetest.ModelFill(order, [minute], minute.CloseTime.Value).State);
        Assert.Equal(RetestFillState.UnknownCoverage,
            ResearchRetest.ModelFill(order with { SourceId = null }, [correct], correct.CloseTime.Value).State);
        Assert.Equal(RetestFillState.Filled, ResearchRetest.ModelFill(order, [correct], correct.CloseTime.Value).State);
    }

    [Fact]
    public void DelayedFourHourBarCannotBeBackdatedToItsClose()
    {
        var path = Path(Direction.Long);
        var original = path[^1];
        UtcTimestamp delayed = new(original.CloseTime.Value.AddSeconds(1));
        path[^1] = new(original.SourceId, original.Bar, original.QuoteVolume,
            delayed, delayed, original.StableSequence);
        Assert.Throws<ArgumentException>(() =>
            ResearchRetest.Run(path, RetestReplacement.ConfirmFirst, RetestEntry.Current));
    }

    [Fact]
    public void MarketGapPastStopIsNotAValidOpeningFill()
    {
        RetestStudyOrder order = new(Instrument, Direction.Long, RetestEntry.MarketConfirmation,
            Epoch, Epoch.AddMinutes(3), null, 110m)
        { SourceId = "synthetic-retest" };
        var fill = ResearchRetest.ModelFill(order, [Minute(1, 109m, 108m, 111m)], Epoch.AddMinutes(2));
        Assert.Equal(RetestFillState.InvalidOpeningGeometry, fill.State);
        Assert.Equal(109m, fill.ModeledPrice);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void FixedCutUsesActualRetestDecisionsAndSharedQuoteExecution(Direction side)
    {
        var bars = Path(side);
        var cut = bars[^1].CloseTime;
        var opportunity = new ProposalOpportunity("common-cut", Instrument, cut);
        var latency = TimeSpan.FromSeconds(1);
        var horizon = TimeSpan.FromMinutes(23);
        var arms = StrategyProposalRetestFixedCut.Bind(opportunity, bars, "synthetic-retest", latency, horizon);
        var original = Assert.Single(arms[0].Decisions);
        Assert.Null(original.Intent);
        Assert.Equal(ProposalNonEntryKind.PolicyAbstention, original.NonEntry);
        var market = Assert.IsType<ProposalEntryIntent>(Assert.Single(arms[1].Decisions).Intent);
        Assert.Equal(side, market.Direction);
        Assert.Equal(cut, market.DecisionTime);
        Assert.Equal(horizon, market.TimeToLive);
        Assert.Throws<ArgumentException>(() => StrategyProposalRetestFixedCut.Bind(opportunity, bars, "synthetic-retest", latency, TimeSpan.FromHours(2)));
        var fill = new UtcTimestamp(cut.Value.Add(latency));
        var rows = StrategyProposalEntryReplay.Compare([opportunity], arms,
            [new("first", Instrument, fill, fill, 1, 100m, 101m)],
            [new(Instrument, cut, new(cut.Value.AddHours(1)))], TestContext.Current.CancellationToken);
        Assert.Contains(rows, row => row.ArmId == "retest-original-limit" && row.Outcome == ProposalEntryOutcome.Abstained);
        Assert.Contains(rows, row => row.ArmId == "retest-confirm-first-market"
            && row.Outcome == ProposalEntryOutcome.ModeledFill && row.ModeledFillPrice == (side == Direction.Long ? 101m : 100m));
        var warmup = StrategyProposalRetestFixedCut.Bind(opportunity with { KnownAt = bars[0].CloseTime },
            [bars[0]], "synthetic-retest", latency, horizon);
        Assert.All(warmup, arm => Assert.Equal(ProposalNonEntryKind.MissingEvidence, Assert.Single(arm.Decisions).NonEntry));
        Assert.Throws<ArgumentException>(() => StrategyProposalRetestFixedCut.Bind(opportunity with { KnownAt = bars[^2].CloseTime },
            bars, "synthetic-retest", latency, horizon));
        Assert.Throws<ArgumentException>(() => StrategyProposalRetestFixedCut.Bind(opportunity, bars, "synthetic-foreign-series", latency, horizon));
        bars.Add(Setup(183, 122.5m, 122m, 123m, side));
        bars.Add(Setup(184, 124m, 123m, 124.5m, side, 12m));
        var later = StrategyProposalRetestFixedCut.Bind(opportunity with { KnownAt = bars[^1].CloseTime },
            bars, "synthetic-retest", latency, horizon);
        var controlLimit = Assert.IsType<ProposalEntryIntent>(Assert.Single(later[0].Decisions).Intent);
        Assert.Equal(ProposalEntryKind.Limit, controlLimit.Kind);
        Assert.Equal(ResearchRetest.Baseline(bars)[^1].Limit, controlLimit.OrderLevel);
        Assert.Equal(bars[^1].CloseTime, controlLimit.DecisionTime);
        Assert.Equal(horizon, controlLimit.TimeToLive);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void FixedCutControlOnlyCannotExtendOriginalOneHourLimit(Direction side)
    {
        var bars = Path(side);
        bars.Add(Setup(183, 122.5m, 122m, 123m, side));
        bars.Add(Setup(184, 124m, 123m, 124.5m, side, 12m));
        var cut = bars[^1].CloseTime;
        var opportunity = new ProposalOpportunity("control-only-ttl", Instrument, cut);
        var latency = TimeSpan.FromSeconds(1);
        var lifetime = TimeSpan.FromHours(1);

        var arms = StrategyProposalRetestFixedCut.Bind(opportunity, bars, "synthetic-retest", latency, lifetime);
        var limit = Assert.IsType<ProposalEntryIntent>(Assert.Single(arms[0].Decisions).Intent);
        Assert.Equal(lifetime, limit.TimeToLive);
        Assert.Null(Assert.Single(arms[1].Decisions).Intent);
        Assert.Throws<ArgumentException>("entryHorizon", () =>
            StrategyProposalRetestFixedCut.Bind(opportunity, bars, "synthetic-retest", latency, lifetime + TimeSpan.FromTicks(1)));

        var expiration = new UtcTimestamp(cut.Value.Add(lifetime));
        decimal level = limit.OrderLevel!.Value;
        decimal bid = side == Direction.Long ? level - 0.1m : level;
        decimal ask = side == Direction.Long ? level : level + 0.1m;
        var results = StrategyProposalEntryReplay.Compare([opportunity], arms,
            [new("at-expiry", Instrument, expiration, expiration, 1, bid, ask)],
            [new(Instrument, cut, expiration)], TestContext.Current.CancellationToken);
        Assert.Contains(results, row => row.ArmId == "retest-original-limit" && row.Outcome == ProposalEntryOutcome.Expired);
    }

    private static List<ScreenerBar> Path(Direction side)
    {
        var bars = Enumerable.Range(0, 180).Select(i =>
        {
            decimal close = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
            return Setup(i, close, close - wick, close + wick, side);
        }).ToList();
        bars.Add(Setup(180, 120m, 119m, 122m, side));
        bars.Add(Setup(181, 119.5m, 118.9m, 120m, side));
        bars.Add(Setup(182, 123m, 122.5m, 125m, side, 12m));
        return bars;
    }

    private static ScreenerBar Setup(int index, decimal close, decimal low, decimal high, Direction side,
        decimal volume = 10m)
    {
        if (side == Direction.Short)
            (close, low, high) = (300m - close, 300m - high, 300m - low);
        return MakeBar(Instrument, Epoch.AddHours(index * 4), TimeSpan.FromHours(4), close, low, high, volume, index);
    }

    private static ScreenerBar Minute(int index, decimal open, decimal low, decimal high) =>
        MakeBar(Instrument, Epoch.AddMinutes(index), TimeSpan.FromMinutes(1), open, low, high, 1m, index);

    private static ScreenerBar MakeBar(InstrumentId instrument, DateTimeOffset open, TimeSpan duration,
        decimal price, decimal low, decimal high, decimal volume, int sequence)
    {
        UtcTimestamp start = new(open), end = new(open + duration);
        Bar bar = new($"synthetic-retest-{sequence}", instrument, end, start, end,
            new(price), new(high), new(low), new(price), new(volume));
        return new("synthetic-retest", bar, price * volume, end, end, sequence);
    }
}

