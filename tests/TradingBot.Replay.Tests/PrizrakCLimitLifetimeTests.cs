using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakCLimitLifetimeTests
{
    private static readonly DateTimeOffset Submitted = new(2025, 3, 4, 7, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(Direction.Long, 98.9, 85, 84.2)]
    [InlineData(Direction.Short, 101.1, 115, 115.8)]
    public void LaterGapFillsOriginalLimitAndStopsAtWorseOpenWithLatestAtr(
        Direction side, decimal limit, decimal open, decimal stopFill)
    {
        ScreenerBar[] path = [Bar(0, 100, 101.1m, 98.9m, 101), Bar(1, open, 116, 84, 100)];
        NetHoldingTrace trace = new(null, false);
        ResearchNetHoldingOutcome result = Run(side, path, 2, trace, [Frame(7m)]);
        ResearchNetHoldingOutcome expired = Run(side, path, 1);

        Assert.Equal(ResearchNetOutcomeState.Closed, result.State);
        Assert.Equal(Submitted.AddHours(1), result.EnteredAtUtc!.Value);
        Assert.Equal(Submitted.AddHours(2), result.ExitedAtUtc!.Value);
        Assert.Equal(limit, result.EntryFillPrice);
        Assert.Equal(expired.EntryNotional, result.EntryNotional);
        Assert.Equal(expired.InitialQuantizedStop, result.LastStop);
        Assert.Equal(0m, result.MaximumFavorablePercent);
        Assert.Equal("gap-through-stop-open-reference", result.Reason);
        PrizrakExitLeg leg = Assert.Single(trace.Legs);
        Assert.Equal(result.ExitedAtUtc.Value, leg.TimeUtc);
        Assert.Equal(open, leg.Reference);
        Assert.Equal(stopFill, leg.Fill);
        Assert.Equal(result.EntryNotional * 0.0002m, trace.EntryCosts);
        Assert.Equal(trace.EntryCosts + leg.Fill * leg.Quantity * 0.0005m, result.Costs.Fees);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void LastHourStrictThroughSurvivesWaitingRegimeAndOnlyPaysFundingAfterFill(Direction side)
    {
        Direction opposite = side == Direction.Long ? Direction.Short : Direction.Long;
        ScreenerBar[] path = [Bar(0, 100, 101, 99, 101), Bar(1, 100, 101.1m, 98.9m, 99),
            Bar(2, 100, 108, 92, 102), Bar(3, 101, 112, 88, 101)];
        NetHoldingTrace trace = new(null, false);
        ResearchFundingSeries funding = new("BTCUSDT", new(["2025-03"]), new(
            Enumerable.Range(1, 3).Select(i => ResearchFundingRateObservation.Create("BTCUSDT",
                Submitted.AddHours(i).ToUnixTimeMilliseconds(), 1, 0.001m)).ToArray()));
        ResearchNetHoldingOutcome result = Run(side, path, 3, trace,
            [Frame(8m, side), Frame(7m, opposite), Frame(2m, opposite)], funding,
            target: side == Direction.Long ? 105m : 95m);
        ResearchNetHoldingOutcome expired = Run(side, path, 2);

        Assert.Equal("limit-unfilled", expired.Reason);
        Assert.Null(expired.EnteredAtUtc);
        Assert.Null(expired.EntryFillPrice);
        Assert.Equal(ResearchNetCostBreakdown.Zero, expired.Costs);
        Assert.Equal(expired.EntryNotional, result.EntryNotional);
        Assert.Equal("adaptive-regime-next-open", result.Reason);
        Assert.Equal(Submitted.AddHours(2), result.EnteredAtUtc!.Value);
        Assert.Equal(Submitted.AddHours(3), result.ExitedAtUtc!.Value);
        Assert.Equal(101m, Assert.Single(trace.Legs).Reference);
        Assert.Equal(1, result.FundingEventsApplied);
        Assert.Equal(Submitted.AddHours(3), Assert.Single(trace.Funding).Time);
        Assert.Equal((side == Direction.Long ? 1m : -1m) * 102m * result.Quantity * 0.001m, result.Costs.Funding);
        Assert.Equal(result.InitialQuantizedStop, result.LastStop);
    }

    [Fact]
    public void FourthHourFillStartsFreshTrailAndFullHoldingPeriod()
    {
        ScreenerBar[] path = [.. Enumerable.Range(0, 3).Select(i => Bar(i, 100, 112, 99, 112)),
            Bar(3, 100, 102, 98, 100), .. Enumerable.Range(4, 96).Select(i => Bar(i, 100, 101, 99, 100))];
        ResearchNetHoldingOutcome result = Run(Direction.Long, path, 4,
            completed: [Frame(0.1m), Frame(0.1m), Frame(0.1m), Frame(2m)]);

        Assert.Equal("declared-time-exit-next-open", result.Reason);
        Assert.Equal(Submitted.AddHours(3), result.EnteredAtUtc!.Value);
        Assert.Equal(Submitted.AddHours(99), result.ExitedAtUtc!.Value);
        Assert.Equal(96m, result.DurationHours);
        Assert.Equal(96m, result.LastStop);
    }

    [Fact]
    public void MissingWaitingDataCannotBeCountedAsAFillOrExpiry()
    {
        ScreenerBar wait = Bar(0, 100, 101, 99, 100);
        Assert.Equal(ResearchNetOutcomeState.Censored, Run(Direction.Long, [wait], 2).State);
        Assert.Equal(ResearchNetOutcomeState.MissingPath,
            Run(Direction.Long, [wait, Bar(2, 100, 101, 85, 95)], 2).State);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 5)]
    public void RejectsInvalidLimitParameters(decimal offset, int hours) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrizrakCExecution([], 0, true, true, offset, hours));

    private static ResearchNetHoldingOutcome Run(Direction side, ScreenerBar[] path, int hours,
        NetHoldingTrace? trace = null, PrizrakCFrame[]? completed = null, ResearchFundingSeries? funding = null,
        decimal? target = null)
    {
        const int signalIndex = 25;
        ScreenerBar[] bars = [Bar(-1, 100, 101, 99, 100), .. path];
        PrizrakCFrame[] frames = Enumerable.Repeat(Frame(2m), signalIndex + bars.Length).ToArray();
        frames[signalIndex] = Frame(2.1m, side);
        completed?.CopyTo(frames, signalIndex + 1);
        decimal?[] atr = frames.Skip(signalIndex).Select(f => f.Atr).ToArray();
        ResearchExecutionCostProfile costs = new("test", 2m, 5m, 2m, new(1m, 0.1m),
            ResearchLiquidityRole.Maker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        ResearchHoldingExit exit = target.HasValue ? ResearchHoldingExit.FixedTarget : ResearchHoldingExit.Trailing21;
        return SignalNetHoldingEvaluator.Evaluate(side, new(Submitted), side == Direction.Long ? 90m : 110m,
            target, bars, atr, new("test", exit, TimeSpan.FromHours(96), 0.5m, null), costs,
            new(0.1m, 0.001m, 0.001m, 5m), new(10_000m, 0.01m, 5_000m),
            funding ?? new("BTCUSDT", new(["2025-03"]), new([])), IntrabarCollisionPolicy.PessimisticStopFirst,
            trace, new(frames, signalIndex, true, true, 0.5m, hours));
    }

    private static PrizrakCFrame Frame(decimal atr, Direction? direction = null) =>
        new(direction, 1, 100m, atr, true, true, null, null);

    private static ScreenerBar Bar(int hour, decimal open, decimal high, decimal low, decimal close)
    {
        UtcTimestamp start = new(Submitted.AddHours(hour));
        UtcTimestamp end = new(start.Value.AddHours(1));
        Bar bar = new($"bar-{hour}", new("BTCUSDT"), end, start, end, new(open), new(high), new(low), new(close), new(10m));
        return new("fixture", bar, 1000m, end, end, hour + 100);
    }
}
