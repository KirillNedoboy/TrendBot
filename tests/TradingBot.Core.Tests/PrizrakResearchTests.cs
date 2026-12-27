using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class PrizrakResearchTests
{
    private const decimal Tick = 0.01m;

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void FirstConfirmedRegimeAndSubsequentPullbackUseOnlyClosedBars(Direction side)
    {
        ScreenerBar[] setup = Flat(64);
        setup[59] = Candle(59, 99.5m, 101m, 99m, 100.5m, side);
        setup[60] = Candle(60, 99.5m, 105m, 99m, 102m, side);
        setup[61] = Candle(61, 100m, 106m, 99.5m, 102m, side);
        setup[62] = Candle(62, 100m, 103m, 99.5m, 102m, side);
        ScreenerBar[] higher = Higher(side);

        var signals = PrizrakResearch.Evaluate(setup, higher, Tick);
        Assert.All(signals, signal => Assert.Equal(side, signal.Direction));
        Assert.Equal([60, 61, 62], signals.Where(s => s.Variant == PrizrakVariant.Center).Select(s => s.BarIndex));
        PrizrakSignal hybrid = Assert.Single(signals, s => s.Variant == PrizrakVariant.Hybrid);
        Assert.Equal(61, hybrid.BarIndex);
        Assert.Equal(Reflect(105m, side), hybrid.Target);
        decimal atr = 2m + 4m / 14m;
        decimal nextAtr = atr + (6.5m - atr) / 14m;
        Assert.Equal(Reflect(99.5m - 0.15m * nextAtr, side), hybrid.Stop, 12);
        Assert.Equal(Reflect(99m - 0.15m * atr, side), signals[0].Stop, 12);
        decimal center = 100m + 1m / 35m;
        center += (102m - center) * 2m / 35m;
        Assert.Equal(Reflect(center + 2m * atr, side), signals[0].Target, 12);

        for (int count = 56; count <= setup.Length; count++)
        {
            Assert.Equal(signals.Where(s => s.BarIndex < count),
                PrizrakResearch.Evaluate(setup[..count], higher[..(count / 4)], Tick));
        }
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void FlowRequiresExtremeReturnAndRecentRetestAndCanCoincideWithCenter(Direction side)
    {
        ScreenerBar[] setup = Flat(62);
        setup[55] = Candle(55, 100m, 110m, 99m, 100m, side);
        setup[60] = Candle(60, 99.7m, 107m, 99.5m, 106.9m, side);
        setup[61] = Candle(61, 100m, 107m, 99.5m, 106.9m, side);
        ScreenerBar[] higher = Higher(side);
        var signals = PrizrakResearch.Evaluate(setup, higher, Tick);

        PrizrakSignal flow = Assert.Single(signals, s => s.Variant == PrizrakVariant.Flow);
        Assert.Equal(60, flow.BarIndex);
        Assert.Equal(side, flow.Direction);
        Assert.Equal(Reflect(106.91m, side), flow.Target);
        Assert.Contains(flow with { Variant = PrizrakVariant.Center }, signals);
        setup[60] = Candle(60, 104m, 107m, 103m, 106.9m, side);
        Assert.DoesNotContain(PrizrakResearch.Evaluate(setup, higher, Tick), s => s.Variant == PrizrakVariant.Flow);
    }

    [Fact]
    public void EarlyAnchorFailureBlocksTheReturnUntilNeutral()
    {
        ScreenerBar[] setup = Flat(61);
        setup[54] = Candle(54, 100m, 120m, 99.5m, 100m);
        setup[55] = Candle(55, 100m, 101m, 94.8m, 95m);
        setup[60] = Candle(60, 99m, 111m, 98m, 110m);
        var higher = Higher(Direction.Long);
        Assert.Contains(PrizrakResearch.Evaluate(setup, higher, Tick), s => s.Variant == PrizrakVariant.Flow);

        // Buyer pressure turns in oversold at 54; close 95 breaks the EARLY anchor at 55.
        setup[54] = Candle(54, 99.9m, 120m, 99.5m, 100.5m);
        Assert.DoesNotContain(PrizrakResearch.Evaluate(setup, higher, Tick), s => s.Variant == PrizrakVariant.Flow);
    }

    [Fact]
    public void HigherSnapshotsCountOnlyOnceAndRespectAvailabilityAndExpiry()
    {
        ScreenerBar[] setup = Flat(65);
        for (int i = 56; i < setup.Length; i++)
        {
            setup[i] = Candle(i, 99m, 102m, 98m, 101m);
        }

        ScreenerBar[] higher = Higher(Direction.Long)[..15];
        ScreenerBar last = higher[^1];
        UtcTimestamp available = new(last.CloseTime.Value.AddHours(2));
        higher[^1] = new(last.SourceId, last.Bar, last.QuoteVolume, available, available, last.StableSequence);
        var signals = PrizrakResearch.Evaluate(setup, higher, Tick);
        Assert.Equal([61, 62, 63], signals.Select(s => s.BarIndex));
    }

    [Theory]
    [InlineData(55, true)]
    [InlineData(56, false)]
    public void HybridExpiresAfterFiftyFiveLaterBars(int delay, bool expected)
    {
        ScreenerBar[] setup = Flat(61 + delay);
        setup[60] = Candle(60, 100m, 105m, 99m, 102m);
        setup[^1] = Candle(60 + delay, 100m, 103m, 99.5m, 102m);
        var signals = PrizrakResearch.Evaluate(setup, Higher(Direction.Long), Tick);
        Assert.Equal(expected, signals.Any(s => s.Variant == PrizrakVariant.Hybrid));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousBreakoutOrOppositeBreakPreventsHybrid(bool simultaneous)
    {
        ScreenerBar[] setup = Flat(63);
        setup[60] = Candle(60, 100m, 105m, simultaneous ? 98m : 99m, 102m);
        if (!simultaneous)
        {
            setup[61] = Candle(61, 100m, 101m, 98m, 100m);
        }
        setup[62] = Candle(62, 100m, 103m, 99.5m, 102m);
        Assert.DoesNotContain(PrizrakResearch.Evaluate(setup, Higher(Direction.Long), Tick),
            s => s.Variant == PrizrakVariant.Hybrid);
    }

    [Fact]
    public void InvalidIntervalsAndMixedInstrumentsAreRejected()
    {
        ScreenerBar[] setup = Flat(64);
        ScreenerBar[] higher = Higher(Direction.Long);
        Assert.Throws<ArgumentException>(() => PrizrakResearch.Evaluate([setup[0], setup[2]], higher, Tick));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.Evaluate(setup, [higher[0], higher[2]], Tick));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.Evaluate(setup, setup, Tick));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.Evaluate(setup,
            [Candle(0, 100m, 101m, 99m, 100m, hours: 4, symbol: "OTHER")], Tick));
        Assert.Throws<ArgumentOutOfRangeException>(() => PrizrakResearch.Evaluate(setup, higher, 0m));
        ScreenerBar last = setup[^1];
        UtcTimestamp late = new(last.CloseTime.Value.AddTicks(1));
        setup[^1] = new(last.SourceId, last.Bar, last.QuoteVolume, late, late, last.StableSequence);
        Assert.Throws<ArgumentException>(() => PrizrakResearch.Evaluate(setup, higher, Tick));
    }

    private static ScreenerBar[] Flat(int count) =>
        Enumerable.Range(0, count).Select(i => Candle(i, 100m, 101m, 99m, 100m)).ToArray();

    private static ScreenerBar[] Higher(Direction side) => Enumerable.Range(0, 32)
        .Select(i => Candle(i, 100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, side, 4)).ToArray();

    private static decimal Reflect(decimal price, Direction side) => side == Direction.Long ? price : 200m - price;

    private static ScreenerBar Candle(int index, decimal open, decimal high, decimal low, decimal close,
        Direction side = Direction.Long, int hours = 1, string symbol = "TESTUSDT")
    {
        UtcTimestamp start = new(DateTimeOffset.UnixEpoch.AddHours(index * hours));
        UtcTimestamp end = new(start.Value.AddHours(hours));
        Bar bar = new($"fixture-{hours}-{index}", new(symbol), end, start, end,
            new(Reflect(open, side)), new(Reflect(side == Direction.Long ? high : low, side)),
            new(Reflect(side == Direction.Long ? low : high, side)), new(Reflect(close, side)), new(10m));
        return new("fixture", bar, 10m * bar.Close.Value, end, end, index + 1);
    }
}
