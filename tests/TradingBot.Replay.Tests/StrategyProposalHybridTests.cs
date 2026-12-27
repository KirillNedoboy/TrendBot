using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class StrategyProposalHybridTests
{
    private static readonly DateTimeOffset Zero = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchCompressionPolicy Direct = new(3, 3,
        ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOnly, LookbackBars: 2, BoxBars: 2);

    [Fact]
    public void CompressionSeedUsesFrozenLevelAndNotItsTerminalRetestPrice()
    {
        var (bars, features) = Inputs();
        var seed = Assert.Single(StrategyProposalHybrids.CompressionSeeds(bars, features, Direct));
        Assert.Equal(4, seed.BarIndex);
        Assert.Equal(Zero.AddHours(5), seed.KnownUtc);
        Assert.Equal(Direction.Long, seed.Side);
        Assert.Equal(101m, seed.Level);
        Assert.Equal(106m, seed.Extreme);
        Assert.Empty(StrategyProposalHybrids.CompressionSeeds(bars[..4], features[..4], Direct));
    }

    [Fact]
    public void HtfVetoAndMismatchedFeatureGeometryDoNotProduceASeed()
    {
        var (bars, features) = Inputs();
        features[4] = features[4] with { Htf = ResearchCompressionHtf.Bear };
        Assert.Empty(StrategyProposalHybrids.CompressionSeeds(bars, features, Direct));
        features[4] = features[4] with { High = 130m };
        Assert.Throws<ArgumentException>(() => StrategyProposalHybrids.CompressionSeeds(bars, features, Direct));
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void CompressionRunsThroughPrizrakUntilTheCausalConfirmation(Direction side)
    {
        const int breakout = 100;
        bool buy = side == Direction.Long;
        ScreenerBar Candle(int i, int hours, decimal o, decimal h, decimal l, decimal c, decimal v)
        {
            if (!buy) (o, h, l, c) = (200m - o, 200m - l, 200m - h, 200m - c);
            UtcTimestamp start = new(Zero.AddHours(i * hours)), end = new(start.Value.AddHours(hours));
            return new("synthetic", new($"hybrid-{hours}-{i}", new("BTC-USDT-SWAP"), end, start, end,
                new(o), new(h), new(l), new(c), new(v)), v * c, end, end, i + 1);
        }
        ScreenerBar[] bars = Enumerable.Range(0, breakout + 5).Select(i => i switch
        {
            breakout => Candle(i, 1, 100m, 112m, 100m, 110m, 10m),
            breakout + 1 => Candle(i, 1, 101m, 105m, 100.8m, 104m, 10m),
            breakout + 2 => Candle(i, 1, 104m, 107m, 103m, 106m, 10m),
            breakout + 3 => Candle(i, 1, 104m, 105m, 102m, 104m, 20m),
            breakout + 4 => Candle(i, 1, 104m, 108m, 103m, 107m, 20m),
            _ => Candle(i, 1, 100m, 101m, 99m, 100m, 10m)
        }).ToArray();
        ScreenerBar[] higher = Enumerable.Range(0, 26).Select(i => Candle(i, 4,
            100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, 10m)).ToArray();
        ResearchCompressionBar[] features = bars.Select((item, i) =>
        {
            var bar = item.Bar;
            return new ResearchCompressionBar(item.CloseTime.Value, bar.Open.Value, bar.High.Value, bar.Low.Value,
                bar.Close.Value, bar.Volume.Value, i == breakout - 1 ? 1m : 4m, 1m,
                buy ? ResearchCompressionHtf.Bull : ResearchCompressionHtf.Bear);
        }).ToArray();
        ResearchPrizrakPolicy post = new(Pressure: ResearchPrizrakPressure.Disabled,
            ApplyDailyEntryGate: false, ApplyAsymmetricEntryGate: false);
        var complete = StrategyProposalHybrids.CompressionPrizrak(bars, higher, features, 0.01m, Direct, post);
        var decision = Assert.Single(complete.Decisions);
        Assert.Equal((side, breakout, breakout + 1, breakout + 4),
            (decision.Retest.Side, decision.Retest.BreakoutIndex, decision.Retest.RetestIndex, decision.DecisionIndex));
        var prefix = StrategyProposalHybrids.CompressionPrizrak(bars[..^1], higher, features[..^1], 0.01m, Direct, post);
        Assert.Empty(prefix.Decisions);
        Assert.Equal(complete.Retests, prefix.Retests);
    }

    [Fact]
    public void PrizrakRefusesForeignHigherSourceWithTheSameTicker()
    {
        var (setup, _) = Inputs();
        UtcTimestamp start = new(Zero), end = new(Zero.AddHours(4));
        ScreenerBar higher = new("foreign-venue", new("other-higher", setup[0].InstrumentId, end, start, end,
            new(100m), new(101m), new(99m), new(100m), new(10m)), 1000m, end, end, 10);
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.Evaluate(setup, [higher], 0.01m, new ResearchPrizrakPolicy()));
    }

    private static (ScreenerBar[], ResearchCompressionBar[]) Inputs()
    {
        ResearchCompressionBar Make(int i, decimal high, decimal low, decimal close, decimal width) =>
            new(Zero.AddHours(i + 1), 100m, high, low, close, 10m, width, 1m, ResearchCompressionHtf.Bull);
        ResearchCompressionBar[] rows =
        [
            Make(0, 101m, 99m, 100m, 4m), Make(1, 101m, 99m, 100m, 3m), Make(2, 101m, 99m, 100m, 1m),
            Make(3, 104m, 99m, 100m, 2m), Make(4, 106m, 99m, 103m, 2m)
        ];
        return (rows.Select((x, i) =>
        {
            UtcTimestamp start = new(x.CloseUtc.AddHours(-1)), end = new(x.CloseUtc);
            return new ScreenerBar("synthetic", new($"bar-{i}", new("BTC-USDT-SWAP"), end, start, end,
                new(x.Open), new(x.High), new(x.Low), new(x.Close), new(x.Volume)), x.Volume * x.Close, end, end, i + 1);
        }).ToArray(), rows);
    }
}
