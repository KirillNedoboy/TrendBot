using Xunit;

namespace TradingBot.Core.Tests;

public sealed class ConfirmedBreakoutTests
{
    private const int Start = 30 * 6;

    [Fact]
    public void AggregatesOnlyCompleteUtcBlocksAndRejectsMalformedEdges()
    {
        var hours = Enumerable.Range(1, 10).Select(i => Hour(i, 100m + i)).ToArray();
        Assert.Empty(ConfirmedBreakoutStrategy.AggregateFourHour(hours[..6]));
        var block = Assert.Single(ConfirmedBreakoutStrategy.AggregateFourHour(hours));
        Assert.Equal(hours[3].Bar.OpenTime, block.Bar.OpenTime);
        Assert.Equal(hours[6].CloseTime, block.ClosedValueAvailableAt);
        Assert.Equal(hours[6].StableSequence, block.StableSequence);
        Assert.Equal((104m, 108m, 103m, 107m, 40m, 4220m), (block.Bar.Open.Value,
            block.Bar.High.Value, block.Bar.Low.Value, block.Close.Value, block.Bar.Volume.Value, block.QuoteVolume));
        Assert.Equal(block, Assert.Single(ConfirmedBreakoutStrategy.AggregateFourHour(hours[3..7])));

        static void Reject(params ScreenerBar[] bars) =>
            Assert.Throws<ArgumentException>(() => ConfirmedBreakoutStrategy.AggregateFourHour(bars));
        Reject(hours[0], hours[2]);
        Reject(hours[1], hours[0]);
        Reject(hours[0], hours[0]);
        Reject(Hour(0.5));
        Reject(Hour(0), Hour(1, symbol: "OTHER"));
        Reject(Hour(0, late: true));
        Reject(Hour(0, duration: 4));
    }

    [Fact]
    public void NativeSeriesRequiresAvailableConsecutiveFourHourInputs()
    {
        static void Reject(params ScreenerBar[] bars) =>
            Assert.Throws<ArgumentException>(() => Run(bars));
        Reject(Setup(0, 100m), Setup(2, 101m));
        Reject(Hour(1, duration: 4));
        Reject(Hour(0, duration: 4, late: true));
        Reject(Hour(0));
        Reject(Setup(0, 100m), Hour(4, duration: 4, symbol: "OTHER"));
        Assert.Empty(Run([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Run([], (ConfirmedBreakoutMode)999));
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ContinuationConfirmsOnlyOnceAndRecalculatesStopAtDecision(Direction side)
    {
        var bars = History(side);
        bars.Add(Setup(Start, 120m, side, high: 122m));
        bars.Add(Setup(Start + 1, 123m, side, volume: 11m));
        bars.Add(Setup(Start + 2, 125m, side, volume: 12m));
        var frames = Run(bars);
        Assert.All(frames.Take(Start), frame => Assert.Equal("warmup", frame.State));
        Assert.Equal("awaiting-confirmation", frames[Start].State);
        var signal = Assert.Single(frames, frame => frame.Signal.HasValue);
        Assert.Equal(frames[Start + 1], signal);
        Assert.Equal("confirmed", signal.State);
        Assert.Equal(Start, signal.SetupIndex);
        Assert.Equal(side, signal.Signal);
        Assert.Equal(side, signal.Exit.Regime);
        Assert.Equal(side == Direction.Long ? 115.8m : 184.2m, signal.InitialStop);
        Assert.Equal(bars[Start + 1].Close.Value + (side == Direction.Long ? -0.25m : 0.25m) * signal.Exit.Atr,
            signal.Limit);
        Assert.Equal("watch", frames[^1].State);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ExpansionRequiresSqueezeAndStrictVolumeOnFreshBreak(Direction side)
    {
        var bars = History(side);
        bars.Add(Setup(Start, 120m, side));
        var mode = ConfirmedBreakoutMode.Expansion;
        Assert.Equal("filtered", Run(bars, mode)[^1].State);
        bars[^1] = Setup(Start, 120m, side, volume: 11m);
        Assert.Equal(side, Run(bars, mode)[^1].Signal);
        bars[^2] = Setup(Start - 1, 117.9m, side, low: 80m);
        Assert.Equal("filtered", Run(bars, mode)[^1].State);
        Assert.Equal("awaiting-confirmation", Run(bars)[^1].State);
        bars[^1] = Setup(Start, 118.9m, side, volume: 11m);
        Assert.Equal("watch", Run(bars)[^1].State);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void RetestAcceptsSixthTouchThenThirdConfirmationAndExpiresWithoutTouch(Direction side)
    {
        const ConfirmedBreakoutMode mode = ConfirmedBreakoutMode.Retest;
        var bars = History(side);
        bars.Add(Setup(Start, 120m, side, high: 122m));
        for (int i = 1; i <= 6; i++)
            bars.Add(Setup(Start + i, 120m, side));
        Assert.Equal("expired", Run(bars, mode)[^1].State);
        bars[^1] = Setup(Start + 6, 119.5m, side, low: 118.9m, high: 120m);
        bars.Add(Setup(Start + 7, 120m, side, volume: 11m));
        bars.Add(Setup(Start + 8, 121m, side));
        bars.Add(Setup(Start + 9, 121m, side, volume: 11m));
        var frames = Run(bars, mode);
        Assert.Equal("awaiting-retest", frames[Start + 5].State);
        Assert.Equal("awaiting-confirmation", frames[Start + 6].State);
        Assert.Equal("awaiting-confirmation", frames[Start + 8].State);
        Assert.Equal(side, frames[^1].Signal);
        Assert.Equal(Start, frames[^1].SetupIndex);
        Assert.Single(frames, frame => frame.Signal.HasValue);
    }

    [Fact]
    public void NoLateConfirmationOrResurrectionAfterTouchingOriginalStopOrClosingOnLevel()
    {
        var bars = History();
        bars.Add(Setup(Start, 120m, high: 122m));
        bars.Add(Setup(Start + 1, 123m, low: 115.7m, volume: 11m));
        Assert.Equal("cancelled", Run(bars)[^1].State);
        bars[^1] = Setup(Start + 1, 118.9m);
        Assert.Equal("cancelled", Run(bars, ConfirmedBreakoutMode.Retest)[^1].State);
        bars[^1] = Setup(Start + 1, 123m);
        bars.Add(Setup(Start + 2, 125m));
        bars.Add(Setup(Start + 3, 127m));
        bars.Add(Setup(Start + 4, 129m, volume: 11m));
        var frames = Run(bars);
        Assert.Equal("expired", frames[^2].State);
        Assert.Equal("watch", frames[^1].State);
        Assert.All(frames, frame => Assert.Null(frame.Signal));
    }

    [Fact]
    public void FreshCrossingReplacesAnOlderConfirmationBeforeTestingTrigger()
    {
        var bars = History();
        bars.Add(Setup(Start, 120m, high: 122m));
        bars.Add(Setup(Start + 1, 120m));
        bars.Add(Setup(Start + 2, 123m, volume: 11m));
        bars.Add(Setup(Start + 3, 125m, volume: 12m));
        var frames = Run(bars);
        Assert.Equal("awaiting-confirmation", frames[^2].State);
        Assert.Equal(Start + 2, frames[^1].SetupIndex);
        Assert.Equal(Direction.Long, frames[^1].Signal);
    }

    [Theory]
    [InlineData(ConfirmedBreakoutMode.Expansion)]
    [InlineData(ConfirmedBreakoutMode.Continuation)]
    [InlineData(ConfirmedBreakoutMode.Retest)]
    public void FutureDaysAndPartialEdgesCannotChangePastFrames(ConfirmedBreakoutMode mode)
    {
        var bars = History();
        bars.Add(Setup(Start, 120m, high: 122m, volume: 11m));
        bars.Add(Setup(Start + 1, 119.5m, low: 118.9m, high: 120m));
        bars.Add(Setup(Start + 2, 121m, volume: 12m));
        for (int i = Start + 3; i < Start + 16; i++)
            bars.Add(Setup(i, 50m));
        var full = Run(bars, mode);
        foreach (int n in new[] { 1, 79, 179, 180, 181, 182, 183, 186, 187, 193 })
            Assert.Equal(full.Take(n), Run(bars[..n], mode));
        var partial = Run(bars[1..], mode);
        Assert.Equal("warmup", partial[Start + 4].State);
        Assert.NotEqual("warmup", partial[Start + 5].State);
    }

    private static IReadOnlyList<ConfirmedBreakoutFrame> Run(IReadOnlyList<ScreenerBar> bars,
        ConfirmedBreakoutMode mode = ConfirmedBreakoutMode.Continuation) => ConfirmedBreakoutStrategy.Evaluate(bars, mode);

    private static List<ScreenerBar> History(Direction side = Direction.Long) =>
        Enumerable.Range(0, Start).Select(i =>
        {
            decimal close = 100m + i / 10m;
            decimal half = i < 130 ? 2m : 1m;
            return Setup(i, close, side, close - half, close + half);
        }).ToList();

    // Mirror the entire long fixture, including both wicks, to exercise the same decisions on shorts.
    private static ScreenerBar Setup(int index, decimal close, Direction side = Direction.Long,
        decimal? low = null, decimal? high = null, decimal volume = 10m)
    {
        low ??= close - 1m;
        high ??= close + 1m;
        return side == Direction.Long
            ? Hour(index * 4, close, 4, low: low, high: high, volume: volume)
            : Hour(index * 4, 300m - close, 4, low: 300m - high, high: 300m - low, volume: volume);
    }

    private static ScreenerBar Hour(double start, decimal close = 100m, int duration = 1, string symbol = "TEST",
        bool late = false, decimal? low = null, decimal? high = null, decimal volume = 10m)
    {
        UtcTimestamp open = new(DateTimeOffset.UnixEpoch.AddHours(start));
        UtcTimestamp end = new(open.Value.AddHours(duration));
        UtcTimestamp available = new(end.Value.AddSeconds(late ? 1 : 0));
        Bar bar = new($"fixture-{open.Value.Ticks}", new(symbol), end, open, end, new(close),
            new(high ?? close + 1m), new(low ?? close - 1m), new(close), new(volume));
        return new("fixture", bar, close * volume, available, available, (long)start);
    }
}
