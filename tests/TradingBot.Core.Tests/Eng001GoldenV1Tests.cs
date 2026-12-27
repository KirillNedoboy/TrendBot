using Xunit;

namespace TradingBot.Core.Tests;

// Frozen synthetic Core decisions only. Neither deployed parity nor end-to-end alerts.
public sealed class Eng001GoldenV1Tests
{
    private static readonly InstrumentId Instrument = new("TESTUSDT");

    private static ScreenerBar BarAt(int i, int hours, decimal close, decimal low, decimal high,
        decimal volume = 10m, decimal? open = null)
    {
        UtcTimestamp start = new(DateTimeOffset.UnixEpoch.AddHours(hours * i));
        UtcTimestamp end = new(start.Value.AddHours(hours));
        Bar bar = new($"v1-{i}", Instrument, end, start, end, new(open ?? close),
            new(high), new(low), new(close), new(volume));
        return new("fixture", bar, volume * close, end, end, i + 1);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void DonchianWickAndVolume(Direction side)
    {
        var bars = Enumerable.Range(0, 56).Select(i => BarAt(i, 1, 101m, 98m, 102m, 1m, 100m)).ToArray();
        DonchianFlowSignalResult Run(decimal volume)
        {
            bars[55] = side == Direction.Long
                ? BarAt(55, 1, 101m, 98m, 104m, volume, 100m)
                : BarAt(55, 1, 90m, 88m, 101m, volume, 100m);
            CausalEventCursor cursor = new(new UtcTimestamp(bars[^1].CloseTime.Value.AddSeconds(2)), 10000);
            return DonchianFlowSignalEvaluator.Evaluate(bars, cursor, new DonchianFlowSignalPolicy(0.000001m));
        }
        Assert.Null(Run(1.5m).Direction);
        var ready = Run(3m);
        Assert.Equal(side, ready.Direction);
        Assert.Equal(1.1m, ready.VolumeMean);
        Assert.Equal(102m, ready.Upper55);
        Assert.Equal(98m, ready.Lower55);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void CompressionTwoBarBoxWithoutHtfVeto(Direction side)
    {
        ScreenerBar[] bars = new decimal[] { 10, 6, 4, 3, 1, 1 }
            .Select((half, i) => BarAt(i, 1, 100m, 100m - half, 100m + half)).ToArray();
        SignalResearchStrategyPolicy policy = new(1, "fixture-policy", new(["1h"]), new(["1h"]),
            new([]), new([]), new([]), new([]), new([]), new(["1h"]), 10, 2, 1, 30m, 70m, 1m, 2,
            compression: new CompressionExpansionProfile(2, false));
        SignalResearchStrategyEvaluation Run(decimal move)
        {
            bars[5] = side == Direction.Long
                ? BarAt(5, 1, 100m + move, 99m, 106m, open: 100m)
                : BarAt(5, 1, 100m - move, 94m, 101m, open: 100m);
            UtcTimestamp epoch = new(DateTimeOffset.UnixEpoch);
            PriceContextFeatureInput input = new("fixture", Instrument, "1h", epoch, bars, "4h", epoch, [], []);
            PriceContextFeatureConfiguration config = new("1h", "4h",
                new PriceContextFeatureVersion(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
                1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
                PriceContextChannelWidthKind.Atr, 2, 1m, 1m, 1, 2,
                PriceContextMovingAverageKind.Ema, 1, null, null, null);
            CausalEventCursor cursor = new(new UtcTimestamp(bars[^1].CloseTime.Value.AddSeconds(2)), 10000);
            return SignalResearchStrategyEvaluator.Evaluate(PriceContextFeatureCalculator.Calculate(input, cursor, config), policy);
        }
        Assert.Empty(Run(2m).Candidates);
        var entry = Assert.Single(Run(3.5m).Candidates);
        Assert.Equal(side, entry.Direction);
        Assert.Equal("volatility-compression-expansion-v2", entry.AlgorithmVersion);
        Assert.Contains("box-bars:2", entry.Reasons);
    }

    [Fact]
    public void PrizrakFourHourAsymmetricEntryGatesOnly()
    {
        ScreenerBar[] setup =
        [
            BarAt(0, 4, 100m, 99m, 101m), BarAt(1, 4, 80m, 79m, 81m),
            BarAt(2, 4, 80m, 79m, 81m), BarAt(3, 4, 99m, 98m, 100m),
            BarAt(4, 4, 120m, 119m, 121m), BarAt(5, 4, 90m, 89m, 92m, open: 91m),
            BarAt(6, 4, 90m, 89m, 91.99m, open: 91m)
        ];
        var frames = PrizrakResearch.C45FourHourFrames(setup, []);
        Assert.False(frames[3].LongPass);
        Assert.True(frames[4].LongPass);
        Assert.True(frames[5].ShortPass);
        Assert.False(frames[6].ShortPass);
    }

    // Long is supported in this research evaluator, not proof of a deployed LONG.
    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void RetestFourHourExpiryAndConfirmation(Direction side)
    {
        ScreenerBar Candle(int i, decimal c, decimal half, decimal volume = 10m)
        {
            decimal close = side == Direction.Long ? c : 300m - c;
            return BarAt(i, 4, close, close - half, close + half, volume);
        }
        var bars = Enumerable.Range(0, 180).Select(i => Candle(i, 100m + i / 10m, i < 130 ? 2m : 1m)).ToList();
        bars.Add(side == Direction.Long ? BarAt(180, 4, 120m, 119m, 122m) : BarAt(180, 4, 180m, 178m, 181m));
        for (int i = 181; i <= 186; i++)
            bars.Add(Candle(i, 120m, 1m));
        var expired = ConfirmedBreakoutStrategy.Evaluate(bars, ConfirmedBreakoutMode.Retest)[^1];
        Assert.Equal("expired", expired.State);
        Assert.Null(expired.Signal);
        bars[186] = side == Direction.Long ? BarAt(186, 4, 119.5m, 118.9m, 120m) : BarAt(186, 4, 180.5m, 180m, 181.1m);
        bars.Add(Candle(187, 120m, 1m, 11m));
        bars.Add(Candle(188, 121m, 1m));
        bars.Add(Candle(189, 121m, 1m, 11m));
        var frames = ConfirmedBreakoutStrategy.Evaluate(bars, ConfirmedBreakoutMode.Retest);
        Assert.Equal("awaiting-confirmation", frames[186].State);
        Assert.Equal(180, frames[^1].SetupIndex);
        Assert.Equal(side, frames[^1].Signal);
        Assert.Single(frames, frame => frame.Signal.HasValue);
    }
}
