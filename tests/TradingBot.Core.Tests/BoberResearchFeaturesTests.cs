using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class BoberResearchFeaturesTests
{
    [Theory]
    [InlineData(3, 2)]
    [InlineData(4, 2.5)]
    public void MedianOddEvenAndGapTrueRange(int period, double expected)
    {
        MedianTrueRange median = new(period);
        for (int i = 1; i <= period; i++) median.Add(100m + i, 100m, 100m);
        Assert.Equal((decimal)expected, median.Value);
        MedianTrueRange gap = new(1);
        Assert.Equal(10m, gap.Add(100m, 99m, 90m));
        Assert.Equal(median.Value, MedianTrueRange.Restore(period, median.Capture()).Value);
    }

    [Fact]
    public void ConstantPriceWarmupAndZeroRangeDoNotInventRatios()
    {
        BoberResearchAccumulator stream = new(new("TESTUSDT"), "15m");
        BoberResearchPoint point = Apply(stream, Candle(0, 100m, 0m));
        Assert.Null(point.KemadAtr);
        Assert.Null(point.TrueRange);
        for (int i = 1; i < 8; i++) point = Apply(stream, Candle(i, 100m, 0m));
        Assert.Null(point.Mtr8);
        point = Apply(stream, Candle(8, 100m, 0m));
        Assert.Equal(0m, point.Mtr8);
        for (int i = 9; i < 60; i++) point = Apply(stream, Candle(i, 100m, 0m));
        Assert.Equal(100m, point.KemadAtr!.Center);
        Assert.Equal(0m, point.Mtr8);
        Assert.Null(point.AtrMtr);
        Assert.Null(point.CurrentTrPriorMtr);
        Assert.Null(point.Mtr14Mtr50);
        Assert.Equal(ResearchChannelDirection.Neutral, point.KemadAtr.Direction);
    }

    [Fact]
    public void ShockUsesPriorMedianAndDoesNotGloballyReplaceAtr()
    {
        BoberResearchAccumulator stream = new(new("TESTUSDT"), "15m");
        for (int i = 0; i < 20; i++) Apply(stream, Candle(i, 100m, 1m));
        BoberResearchPoint shock = Apply(stream, Candle(20, 100m, 50m));
        Assert.Equal(50m, shock.CurrentTrPriorMtr);
        Assert.Equal(2m, shock.Mtr8);
        Assert.Equal(14.25m, shock.Atr8);
        BoberResearchPoint sustained = shock;
        for (int i = 21; i <= 24; i++) sustained = Apply(stream, Candle(i, 100m, 50m));
        Assert.Equal(100m, sustained.Mtr8);
        Assert.True(sustained.Atr8 < sustained.Mtr8);
    }

    [Theory]
    [InlineData("constant")]
    [InlineData("linear")]
    [InlineData("step")]
    [InlineData("shock")]
    [InlineData("sustained")]
    public void RestartBatchIncrementalAndFutureAppendAreIdentical(string shape)
    {
        ScreenerBar[] bars = Enumerable.Range(0, 160).Select(i => Candle(i,
            shape == "linear" ? 100m + i : shape == "step" && i >= 80 ? 130m : 100m,
            shape == "shock" && i == 80 || shape == "sustained" && i >= 80 ? 30m : 1m)).ToArray();
        BoberResearchAccumulator stream = new(new("TESTUSDT"), "15m");
        BoberResearchPoint[] prefix = bars.Take(80).Select(bar => Apply(stream, bar)).ToArray();
        BoberResearchCheckpoint checkpoint = CoreJsonSerializer.Deserialize<BoberResearchCheckpoint>(CoreJsonSerializer.Serialize(stream.Capture()));
        BoberResearchAccumulator resumed = BoberResearchAccumulator.Restore(checkpoint);
        BoberResearchPoint[] remainder = bars.Skip(80).Select(bar => Apply(resumed, bar)).ToArray();
        BoberResearchPoint[] uninterrupted = bars.Skip(80).Select(bar => Apply(stream, bar)).ToArray();
        Assert.Equal(uninterrupted, remainder);
        BoberResearchAccumulator batch = new(new("TESTUSDT"), "15m");
        Assert.Equal(prefix.Concat(remainder), bars.Select(bar => Apply(batch, bar)));
        Assert.Equal(prefix[^1], Apply(BoberResearchAccumulator.Restore(checkpoint), bars[79]));
    }

    [Fact]
    public void KalmanMatchesIndependentOriginalOrderSixAndPriceScaling()
    {
        decimal[] state = Enumerable.Repeat(100m, 6).ToArray(), covariance = Enumerable.Repeat(1m, 6).ToArray();
        decimal ema = 100m;
        KalmanEmaResearchState? scalar = null, scaled = null;
        for (int i = 0; i < 400; i++)
        {
            decimal price = i == 0 ? 100m : 100m + i % 31;
            for (int order = 0; order < 6; order++)
            {
                decimal predicted = covariance[order] + 0.35m, gain = predicted / (predicted + 24m);
                state[order] += gain * (price - state[order]); covariance[order] = (1m - gain) * predicted;
            }
            if (i > 0) ema += 2m / 15m * (state[0] - ema);
            scalar = KalmanEmaResearch.Apply(scalar, price, 0.35m, 24m, 14);
            scaled = KalmanEmaResearch.Apply(scaled, price * 10m, 0.35m, 24m, 14);
            Assert.All(state, value => Assert.Equal(scalar.Value.Estimate, value));
            Assert.Equal(ema, scalar.Value.Center);
            Assert.InRange(Math.Abs(scaled.Value.Center / 10m - scalar.Value.Center), 0m, 0.000000000000000000001m);
        }
        decimal gainLimit = (scalar!.Value.Covariance + 0.35m) / (scalar.Value.Covariance + 0.35m + 24m);
        Assert.InRange(gainLimit, 0.113689743m, 0.113689745m);
    }

    [Theory]
    [InlineData(0, 24)]
    [InlineData(-1, 24)]
    [InlineData(1, 0)]
    public void InvalidNoiseCannotProduceFeatures(int q, int r) => Assert.Throws<ArgumentOutOfRangeException>(() =>
        KalmanEmaResearch.Apply(null, 100m, q, r, 14));

    [Fact]
    public void GapRewarmsDuplicateDoesNotAdvanceAndForeignInputCannotLeak()
    {
        BoberResearchAccumulator first = new(new("TESTUSDT"), "15m"), other = new(new("OTHERUSDT"), "15m");
        for (int i = 0; i < 60; i++) Apply(first, Candle(i, 100m + i, 1m));
        ScreenerBar afterGap = Candle(61, 150m, 1m);
        BoberResearchPoint point = Apply(first, afterGap);
        Assert.True(point.GapReset);
        Assert.Null(point.TrueRange);
        Assert.Null(point.KemadAtr);
        Assert.Null(point.CurrentTrPriorMtr);
        Assert.Equal(point, Apply(first, afterGap));
        Assert.Throws<ArgumentException>(() => Apply(other, afterGap));
        Assert.Throws<ArgumentException>(() => first.Apply(Candle(62, 150m, 1m), new(afterGap.CloseTime, long.MaxValue)));
        Assert.Throws<ArgumentException>(() => Apply(first, Candle(61, 151m, 1m)));
        Assert.Throws<ArgumentException>(() => Apply(new BoberResearchAccumulator(new("TESTUSDT"), "30m"), afterGap));
    }

    [Fact]
    public void HysteresisRetainsDirectionInsideTheChannel()
    {
        BoberResearchAccumulator stream = new(new("TESTUSDT"), "15m");
        for (int i = 0; i < 40; i++) Apply(stream, Candle(i, 100m, 1m));
        BoberResearchPoint breakout = Apply(stream, Candle(40, 120m, 1m));
        Assert.Equal(ResearchChannelDirection.Bullish, breakout.KemadAtr!.Direction);
        BoberResearchPoint inside = Apply(stream, Candle(41, breakout.KemadAtr.Center, 1m));
        Assert.Equal(ResearchChannelDirection.Bullish, inside.KemadAtr!.Direction);
        Assert.InRange(inside.KemadAtr.Center, inside.KemadAtr.Lower, inside.KemadAtr.Upper);
    }

    [Fact]
    public void PivotsCannotAppearBeforeTheTwentyFifthRightClose()
    {
        ScreenerBar[] bars = Enumerable.Range(0, 100).Select(i => Candle(i, 200m - Math.Abs(i - 30), 1m)).ToArray();
        ImmutableValueList<BoberExitResearchPoint> full = BoberExitResearch.Calculate(bars, []);
        Assert.Null(full[54].PivotExtremeAt);
        Assert.Equal(bars[30].CloseTime, full[55].PivotExtremeAt);
        Assert.Equal(bars[55].ClosedValueAvailableAt, full[55].PivotConfirmedAt);
        Assert.Equal(full.Take(70), BoberExitResearch.Calculate(bars.Take(70).ToArray(), []));
    }

    [Fact]
    public void ObvEqualityAndDiZeroRemainExplicit()
    {
        ScreenerBar[] bars = Enumerable.Range(0, 90).Select(i => Candle(i, 100m, 0m)).ToArray();
        ImmutableValueList<BoberExitResearchPoint> values = BoberExitResearch.Calculate(bars, []);
        Assert.Equal(0m, values[^1].Obv);
        Assert.Equal(0m, values[^1].ObvHma22);
        Assert.All(values, value => { Assert.False(value.ObvCrossDown); Assert.False(value.ObvCrossUp); });
        Assert.Null(values[^1].PlusDi60);
        Assert.Null(values[^1].MinusDi60);
        Assert.Equal(ResearchChannelDirection.Neutral, values[^1].OriginalPivotDirection);
    }

    public static ScreenerBar Candle(int index, decimal close, decimal range, string symbol = "TESTUSDT")
    {
        UtcTimestamp open = new(new DateTimeOffset(2023, 8, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(15 * index));
        UtcTimestamp end = new(open.Value.AddMinutes(15));
        Bar bar = new("research-" + index, new(symbol), end, open, end, new(close), new(close + range), new(close - range), new(close), new(10m));
        return new("synthetic-research-fixture", bar, close * 10m, end, end, index + 1);
    }

    private static BoberResearchPoint Apply(BoberResearchAccumulator stream, ScreenerBar bar) =>
        stream.Apply(bar, new(bar.ClosedValueAvailableAt, bar.StableSequence));
}
