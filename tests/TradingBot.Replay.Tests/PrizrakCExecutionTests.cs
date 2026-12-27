using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakCExecutionTests
{
    private static readonly DateTimeOffset Entry = new(2025, 3, 4, 7, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(Direction.Long, 99.4)]
    [InlineData(Direction.Short, 100.6)]
    public void TouchReservesTheSameSizeAsAPenetrationAndExpiresAfterOneHour(Direction side, decimal price)
    {
        ScreenerBar touch = Bar(0, 100, 100.6m, 99.4m, 100);
        ScreenerBar through = Bar(0, 100, 101, 99, 100);
        ScreenerBar later = Bar(1, 100, 115, 85, 100);
        ResearchNetHoldingOutcome missed = Run(side, [touch, later], passive: true);
        ResearchNetHoldingOutcome filled = Run(side, [through, later], passive: true);

        Assert.Equal(ResearchNetOutcomeState.Rejected, missed.State);
        Assert.Equal("limit-unfilled", missed.Reason);
        Assert.Null(missed.EnteredAtUtc);
        Assert.Null(missed.EntryFillPrice);
        Assert.Equal(ResearchNetCostBreakdown.Zero, missed.Costs);
        Assert.Equal(price, missed.EntryReference);
        Assert.Equal(ResearchNetOutcomeState.Closed, filled.State);
        Assert.Equal(price, filled.EntryFillPrice);
        Assert.Equal(filled.Quantity, missed.Quantity);
        Assert.Equal(filled.EntryNotional, missed.EntryNotional);
        Assert.Equal(price * filled.Quantity, filled.EntryNotional);
    }

    [Theory]
    [InlineData(Direction.Long, 99.4)]
    [InlineData(Direction.Long, 99)]
    [InlineData(Direction.Short, 100.6)]
    [InlineData(Direction.Short, 101)]
    public void PostOnlyRejectsMarketableOpenBeforeReservation(Direction side, decimal open)
    {
        ResearchNetHoldingOutcome result = Run(side, [Bar(0, open, 110, 90, 100)], passive: true);
        Assert.Equal(ResearchNetOutcomeState.Rejected, result.State);
        Assert.Equal("limit-marketable", result.Reason);
        Assert.Null(result.EntryNotional);
    }

    [Fact]
    public void GeometryIsCheckedAtLimitBeforeLookingForAFill()
    {
        ResearchNetHoldingOutcome result = Run(Direction.Long, [Bar(0, 100, 101, 100, 100)],
            passive: true, stop: 99.5m);
        Assert.Equal(ResearchNetOutcomeState.Rejected, result.State);
        Assert.Equal("quantized-next-open-invalidates-geometry", result.Reason);
        Assert.Null(result.EntryNotional);
    }

    [Theory]
    [InlineData(Direction.Long, 110, 105, 90)]
    [InlineData(Direction.Short, 90, 95, 110)]
    public void PassiveEntryHourAllowsOnlyAdverseStopEvenWhenOpeningBeyondTarget(
        Direction side, decimal open, decimal target, decimal stop)
    {
        NetHoldingTrace trace = new(null, true);
        ResearchNetHoldingOutcome result = Run(side, [Bar(0, open, 115, 85, 100)],
            passive: true, target: target, trace: trace);
        Assert.Equal(ResearchNetOutcomeState.Closed, result.State);
        Assert.Equal(Entry.AddHours(1), result.ExitedAtUtc!.Value);
        Assert.Equal(0m, result.MaximumFavorablePercent);
        Assert.False(result.IntrabarCollisionOccurred);
        PrizrakExitLeg leg = Assert.Single(trace.Legs);
        Assert.Equal(stop, leg.Reference);
        Assert.Equal("Stop", leg.Role);
        Assert.Equal(result.EntryNotional * 0.0002m, trace.EntryCosts);
        Assert.Equal(trace.EntryCosts + leg.Fill * leg.Quantity * 0.0005m, result.Costs.Fees);
        Assert.Equal(trace.EntryCosts + leg.ExecutionCosts, result.Costs.Total);
    }

    [Fact]
    public void PassiveEntryThenFlipBeforePartialChargesOnlyFollowingSettlement()
    {
        ResearchFundingSeries funding = new("BTCUSDT", new(["2025-03"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT", Entry.ToUnixTimeMilliseconds(), 1, 0.01m),
            ResearchFundingRateObservation.Create("BTCUSDT", Entry.AddHours(1).ToUnixTimeMilliseconds(), 1, 0.001m)
        ]));
        NetHoldingTrace trace = new(null, true);
        ResearchNetHoldingOutcome result = Run(Direction.Long,
            [Bar(0, 106, 109, 99, 102), Bar(1, 101, 110, 80, 90)],
            [Frame(Direction.Short)], passive: true, target: 105, trace: trace, funding: funding);
        Assert.Equal("adaptive-regime-next-open", result.Reason);
        Assert.Equal(Entry, result.EnteredAtUtc!.Value);
        Assert.Equal(Entry.AddHours(1), result.ExitedAtUtc!.Value);
        Assert.Equal(101m, Assert.Single(trace.Legs).Reference);
        Assert.Equal(1, result.FundingEventsApplied);
        Assert.Equal(102m * result.Quantity * 0.001m, result.Costs.Funding);
        Assert.Equal(result.InitialQuantizedStop, result.LastStop);
    }

    [Theory]
    [InlineData(Direction.Long, 108, 107, 106.7, 103)]
    [InlineData(Direction.Short, 92, 93, 93.3, 97)]
    public void ConfirmedPivotTightensProtectionButGapExitsAtWorseOpen(
        Direction side, decimal close, decimal pivot, decimal stop, decimal gap)
    {
        NetHoldingTrace trace = new(null, false);
        ResearchNetHoldingOutcome result = Run(side,
            [Bar(0, 100, 109, 91, close), Bar(1, gap, 110, 90, 100)],
            [Frame(null, low: pivot, high: pivot)], trace: trace);
        Assert.Equal("gap-through-stop-open-reference", result.Reason);
        Assert.Equal(stop, result.LastStop);
        Assert.Equal(gap, Assert.Single(trace.Legs).Reference);
    }

    [Fact]
    public void ClosedBarAtrTrailIgnoresFutureRegimeAndWrongSidePivotAndNeverLoosens()
    {
        ResearchNetHoldingOutcome result = Run(Direction.Long,
            [Bar(0, 100, 117, 99, 108), Bar(1, 108, 109, 105, 106), Bar(2, 106, 106, 103, 104)],
            [Frame(null, low: 110), Frame(null, atr: 4), Frame(Direction.Short, atr: 0.1m)]);
        Assert.Equal(104m, result.LastStop);
        Assert.Equal("intrabar-stop-price-reference-time-bounded-by-bar", result.Reason);
        Assert.Equal(Entry.AddHours(3), result.ExitedAtUtc!.Value);
    }

    [Fact]
    public void ShrinkingAtrCanBreachNewTrailAtCloseAndExitsAtNextOpenEvenOnRecovery()
    {
        NetHoldingTrace trace = new(null, false);
        ResearchNetHoldingOutcome result = Run(Direction.Short,
            [Bar(0, 100, 101, 90, 92), Bar(1, 92, 97, 91, 97), Bar(2, 93, 98, 90, 95)],
            [Frame(null, atr: 4), Frame(null, atr: 2)], trace: trace);
        Assert.Equal("adaptive-trail-break-next-open", result.Reason);
        Assert.Equal(96m, result.LastStop);
        Assert.Equal(93m, Assert.Single(trace.Legs).Reference);
    }

    [Fact]
    public void NativeTrailWaitsForHourAfterPartialAndUsesOnlyCompletedCloses()
    {
        NetHoldingTrace trace = new(null, true);
        ResearchNetHoldingOutcome result = Run(Direction.Long,
            [Bar(0, 100, 108, 99, 107), Bar(1, 107, 111, 101, 106), Bar(2, 106, 107, 102, 103)],
            target: 110, trace: trace);
        Assert.Equal(103m, result.LastStop);
        Assert.Collection(trace.Legs,
            leg => Assert.Equal(110m, leg.Reference),
            leg => Assert.Equal(103m, leg.Reference));
        Assert.Equal(Entry.AddHours(3), result.ExitedAtUtc!.Value);
    }

    [Fact]
    public void DisabledFactorsMatchLegacyEvaluation()
    {
        ScreenerBar[] path = [Bar(0, 100, 109, 99, 105), Bar(1, 105, 106, 92, 97)];
        Assert.Equal(Run(Direction.Long, path, legacy: true),
            Run(Direction.Long, path, [Frame(Direction.Short)], adaptive: false));
    }

    private static ResearchNetHoldingOutcome Run(Direction side, ScreenerBar[] path,
        PrizrakCFrame[]? completed = null, bool passive = false, bool adaptive = true,
        decimal? target = null, decimal? stop = null, NetHoldingTrace? trace = null,
        ResearchFundingSeries? funding = null, bool legacy = false)
    {
        const int signalIndex = 25;
        ScreenerBar[] bars = [.. Enumerable.Range(-26, 26).Select(i => Bar(i, 100, 101, 99, 100)), .. path];
        PrizrakCFrame[] frames = Enumerable.Repeat(Frame(null), bars.Length).ToArray();
        frames[signalIndex] = Frame(side, atr: 2.1m);
        completed?.CopyTo(frames, signalIndex + 1);
        decimal?[] atr = frames.Select(f => f.Atr).ToArray();
        ResearchExecutionCostProfile costs = new("test", 2m, 5m, 2m, new(1m, 0.1m),
            passive ? ResearchLiquidityRole.Maker : ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        ResearchHoldingExit exit = target.HasValue ? ResearchHoldingExit.PartialTargetTrailing13 : ResearchHoldingExit.Trailing21;
        return SignalNetHoldingEvaluator.Evaluate(side, new(Entry), stop ?? (side == Direction.Long ? 90 : 110),
            target, new ArraySegment<ScreenerBar>(bars, 5, 21 + path.Length), new ArraySegment<decimal?>(atr, 5, 21 + path.Length),
            new("test", exit, TimeSpan.FromHours(96), 0.5m, null), costs, new(0.1m, 0.001m, 0.001m, 5m),
            new(10_000m, 0.01m, 5_000m), funding ?? new("BTCUSDT", new(["2025-03"]), new([])),
            IntrabarCollisionPolicy.PessimisticStopFirst, trace, legacy ? null : new(frames, signalIndex, adaptive, passive));
    }

    private static PrizrakCFrame Frame(Direction? side, decimal atr = 2m, decimal? low = null, decimal? high = null) =>
        new(side, 1, 100m, atr, true, true, low, high);

    private static ScreenerBar Bar(int hour, decimal open, decimal high, decimal low, decimal close)
    {
        UtcTimestamp start = new(Entry.AddHours(hour));
        UtcTimestamp end = new(start.Value.AddHours(1));
        Bar bar = new($"bar-{hour}", new("BTCUSDT"), end, start, end, new(open), new(high), new(low), new(close), new(10m));
        return new("fixture", bar, 1000m, end, end, hour + 100);
    }
}
