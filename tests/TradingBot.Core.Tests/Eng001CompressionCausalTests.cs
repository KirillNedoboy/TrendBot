using Xunit;

namespace TradingBot.Core.Tests;

// Current Core only: no live feed freshness gate or injected trend label.
public sealed class Eng001CompressionCausalTests
{
    private static readonly InstrumentId Instrument = new("TESTUSDT");
    private static UtcTimestamp Hour(int h) => new(DateTimeOffset.UnixEpoch.AddHours(h));

    private static ScreenerBar Candle(int start, int width, decimal close, decimal low, decimal high,
        decimal? open = null, int lag = 0, bool closed = true)
    {
        var end = Hour(start + width);
        Bar bar = new($"veto-{width}-{start}", Instrument, end, Hour(start), end, new(open ?? close),
            new(high), new(low), new(close), new(10m));
        return new("fixture", bar, close * 10m, end, new(end.Value.AddSeconds(lag)),
            10 * (start + width) + width, closed);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ClosedTrendControlsBreakoutOnlyAfterAvailabilityAndSequence(Direction side)
    {
        ScreenerBar[] setup = new decimal[] { 10, 6, 4, 3, 1, 1 }
            .Select((half, i) => Candle(18 + i, 1, 100m, 100m - half, 100m + half)).ToArray();
        setup[^1] = side == Direction.Long
            ? Candle(23, 1, 103.5m, 99m, 106m, 100m)
            : Candle(23, 1, 96.5m, 94m, 101m, 100m);
        SignalResearchStrategyPolicy policy = new(1, "fixture-policy", new(["1h"]), new(["1h"]),
            new([]), new([]), new([]), new([]), new([]), new(["1h"]), 10, 2, 1, 30m, 70m, 1m, 2,
            compression: new CompressionExpansionProfile(2, true));
        PriceContextFeatureConfiguration config = new("1h", "4h",
            new PriceContextFeatureVersion(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 2, 3,
            PriceContextMovingAverageKind.Ema, 2, null, null, null);
        List<SignalResearchEntryObservation> observations = [];
        SignalResearchStrategyEvaluation Run(bool bull, int lag = 0, long sequence = 10000,
            bool future = false, bool missing = false)
        {
            observations.Clear();
            var higher = new decimal[] { 10, 8, 14, 16, 18, 20 }.Select((value, i) =>
            {
                decimal close = bull ? value : 30m - value;
                return Candle(4 * i, 4, close, close - 1, close + 1, lag: i == 5 ? lag : 0);
            }).ToList();
            if (missing) higher.Clear();
            if (future) higher.Add(Candle(24, 4, bull ? 2m : 28m, 1m, 29m));
            PriceContextFeatureInput input = new("fixture", Instrument, "1h", Hour(18), setup,
                "4h", Hour(0), higher, []);
            CausalEventCursor cut = new(new UtcTimestamp(Hour(24).Value.AddSeconds(2)), sequence);
            var features = PriceContextFeatureCalculator.Calculate(input, cut, config);
            if (!missing)
                Assert.Equal(Hour(lag > 2 || sequence < 244 ? 20 : 24), features.Quality.EligibleHtfBars[^1].CloseTime);
            return SignalResearchStrategyEvaluator.Evaluate(features, policy, observations.Add);
        }

        bool up = side == Direction.Long;
        Assert.Equal(side, Assert.Single(Run(up, lag: 2, sequence: 244).Candidates).Direction);
        Assert.Equal(side, Assert.Single(Run(up, future: true).Candidates).Direction);
        _ = Run(up, lag: 3);
        _ = Run(up, sequence: 243);
        Assert.Empty(Run(!up).Candidates);
        var veto = Assert.Single(observations, o => o.Direction == side);
        Assert.Equal("NoSetup", veto.State);
        Assert.Contains("compression-counter-htf-trend", veto.ReasonCodes);
        var absent = Run(up, missing: true);
        Assert.Empty(absent.Candidates);
        Assert.Contains("compression-htf-context-unavailable", absent.UnknownReasons);
        Assert.Throws<ArgumentException>(() => Candle(20, 4, 20m, 19m, 21m, closed: false));
    }
}
