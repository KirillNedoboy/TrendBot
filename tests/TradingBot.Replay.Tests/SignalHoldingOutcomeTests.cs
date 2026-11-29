using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class SignalHoldingOutcomeTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static ResearchHoldingPolicy Policy(ResearchHoldingExit exit) => new("fixture-only", exit, TimeSpan.FromHours(24), 0.5m, null);

    [Theory]
    [InlineData(Direction.Long, 95, 110)]
    [InlineData(Direction.Short, 105, 90)]
    public void SameBarStopAndTargetNeverInventOrdering(Direction direction, int stop, int target)
    {
        ResearchHoldingOutcome result = SignalHoldingOutcomeObserver.Observe(direction, new(At), stop, target,
            [Bar(0, 100m, 111m, 89m, 101m)], Policy(ResearchHoldingExit.FixedTarget));
        Assert.Equal(ResearchHoldingState.Ambiguous, result.State);
        Assert.Null(result.GrossPriceReturnPercent);
        Assert.Null(result.NetPriceReturnPercent);
    }

    [Fact]
    public void NextOpenGapCannotRescueInvalidGeometryOrInventCosts()
    {
        ResearchHoldingOutcome rejected = SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At), 95m, 110m,
            [Bar(0, 94m, 100m, 93m, 99m)], Policy(ResearchHoldingExit.FixedTarget));
        Assert.Equal(ResearchHoldingState.Rejected, rejected.State);
        ResearchHoldingOutcome target = SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At), 95m, 110m,
            [Bar(0, 100m, 111m, 99m, 110m)], Policy(ResearchHoldingExit.FixedTarget));
        Assert.Equal(10m, target.GrossPriceReturnPercent);
        Assert.Null(target.NetPriceReturnPercent);
        Assert.False(target.ActualExecutionObserved);
    }

    [Fact]
    public void PartialTargetDoesNotAssumeRemainderClosedOrMoveStopToBreakeven()
    {
        ResearchHoldingOutcome result = SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At), 95m, 110m,
            [Bar(0, 100m, 111m, 99m, 109m), Bar(1, 109m, 111m, 94m, 96m)], Policy(ResearchHoldingExit.PartialTargetTrailing13));
        Assert.Equal(ResearchHoldingState.Closed, result.State);
        Assert.Equal(2.5m, result.GrossPriceReturnPercent);
        Assert.Equal(95m, result.LastStop);
    }

    [Fact]
    public void TrailingUsesOnlyPriorBarsAndNeverWidensInitialProtection()
    {
        List<ScreenerBar> bars = Enumerable.Range(0, 14).Select(i => Bar(i, 100m, 102m, 96m, 100m)).ToList();
        bars.Add(Bar(14, 100m, 103m, 97m, 101m));
        bars.Add(Bar(15, 101m, 110m, 95m, 100m));
        ResearchHoldingOutcome result = SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At.AddHours(14)), 94m, null,
            bars, Policy(ResearchHoldingExit.Trailing13));
        Assert.Equal(ResearchHoldingState.Closed, result.State);
        Assert.Equal(96m, result.LastStop);
        Assert.Equal(-4m, result.GrossPriceReturnPercent);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void Reverse55WaitsForClosedBreakAndUsesOnlyTheNextOpen(Direction direction)
    {
        bool longSide = direction == Direction.Long;
        List<ScreenerBar> bars = Enumerable.Range(0, 55).Select(index => Bar(index, 100m, 102m, 98m, 100m)).ToList();
        bars.Add(Bar(55, 100m, longSide ? 102m : 103m, longSide ? 97m : 98m, 100m));
        UtcTimestamp confirmedAt = new(At.AddHours(55));
        ResearchHoldingOutcome beforeNextOpen = SignalHoldingOutcomeObserver.Observe(direction, confirmedAt,
            longSide ? 90m : 110m, null, bars, Policy(ResearchHoldingExit.Reverse55));
        Assert.Equal(ResearchHoldingState.Censored, beforeNextOpen.State);
        Assert.Null(beforeNextOpen.GrossPriceReturnPercent);
        bars.Add(Bar(56, longSide ? 99m : 101m, 102m, 98m, 100m));
        ResearchHoldingOutcome observed = SignalHoldingOutcomeObserver.Observe(direction, confirmedAt,
            longSide ? 90m : 110m, null, bars, Policy(ResearchHoldingExit.Reverse55));
        Assert.Equal(ResearchHoldingState.Closed, observed.State);
        Assert.Equal(new UtcTimestamp(At.AddHours(56)), observed.ExitedAt);
        Assert.Equal(-1m, observed.GrossPriceReturnPercent);
        Assert.Equal("reverse-55-next-open", observed.Reason);
        Assert.False(observed.ActualExecutionObserved);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void Trailing21UsesThePriorWindowForBothDirections(Direction direction)
    {
        bool longSide = direction == Direction.Long;
        List<ScreenerBar> bars = Enumerable.Range(0, 22).Select(index => Bar(index, 100m, 102m, 98m, 100m)).ToList();
        bars.Add(Bar(22, 100m, 103m, 97m, 100m));
        ResearchHoldingOutcome observed = SignalHoldingOutcomeObserver.Observe(direction, new(At.AddHours(21)),
            longSide ? 94m : 106m, null, bars, Policy(ResearchHoldingExit.Trailing21));
        Assert.Equal(ResearchHoldingState.Closed, observed.State);
        Assert.Equal(longSide ? 98m : 102m, observed.LastStop);
        Assert.Equal(-2m, observed.GrossPriceReturnPercent);
    }

    [Fact]
    public void ExplicitCostProducesOnlyUnleveredNetPriceReferenceNotAnObservedFill()
    {
        ResearchHoldingPolicy policy = Policy(ResearchHoldingExit.FixedTarget) with { RoundTripCostPercent = 0.25m };
        ResearchHoldingOutcome observed = SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At), 95m, 110m,
            [Bar(0, 100m, 111m, 99m, 110m)], policy);
        Assert.Equal(10m, observed.GrossPriceReturnPercent);
        Assert.Equal(9.75m, observed.NetPriceReturnPercent);
        Assert.False(observed.ActualExecutionObserved);
    }

    [Fact]
    public void LateClosedBarCannotMoveTrailingBeforeItsEvidenceIsAvailable()
    {
        List<ScreenerBar> bars = Enumerable.Range(0, 14).Select(index => Bar(index, 100m, 102m, 96m, 100m)).ToList();
        ScreenerBar delayed = bars[13];
        bars[13] = new(delayed.SourceId, delayed.Bar, delayed.QuoteVolume, new(At.AddHours(16)), new(At.AddHours(16)), delayed.StableSequence);
        bars.Add(Bar(14, 100m, 102m, 95m, 100m));
        ResearchHoldingTrace trace = SignalHoldingOutcomeObserver.ObserveWithTrace(Direction.Long, new(At.AddHours(13)),
            94m, null, bars, Policy(ResearchHoldingExit.Trailing13));
        Assert.Equal(ResearchHoldingState.Censored, trace.Outcome.State);
        Assert.Equal(94m, trace.Outcome.LastStop);
        Assert.Empty(trace.StopChanges);
    }

    [Fact]
    public void RecordedTrailingChangesAreCausalMonotonicAndDoNotChangeTheLegacyOutcome()
    {
        List<ScreenerBar> bars = Enumerable.Range(0, 14).Select(index => Bar(index, 100m, 102m, 96m, 100m)).ToList();
        bars.Add(Bar(14, 100m, 103m, 97m, 101m));
        bars.Add(Bar(15, 101m, 110m, 95m, 100m));
        ResearchHoldingPolicy policy = Policy(ResearchHoldingExit.Trailing13);
        ResearchHoldingTrace trace = SignalHoldingOutcomeObserver.ObserveWithTrace(Direction.Long, new(At.AddHours(14)), 94m, null, bars, policy);
        Assert.Equal(SignalHoldingOutcomeObserver.Observe(Direction.Long, new(At.AddHours(14)), 94m, null, bars, policy), trace.Outcome);
        ResearchStopChange change = Assert.Single(trace.StopChanges);
        Assert.Equal(96m, change.NextStop);
        Assert.True(change.EvidenceAvailableAt.Value <= change.EffectiveAt.Value);
        Assert.True(change.NextStop > change.PreviousStop);
    }

    private static ScreenerBar Bar(int index, decimal open, decimal high, decimal low, decimal close)
    {
        UtcTimestamp start = new(At.AddHours(index)), end = new(start.Value.AddHours(1));
        Bar bar = new($"holding-{index}", new("TESTUSDT"), end, start, end, new(open), new(high), new(low), new(close), new(1m));
        return new("fixture", bar, 100m, end, end, index + 1);
    }
}
