using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class DerivativeVolumeAnalyticsTests
{
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset BaseTime =
        new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CalculatesOiChangesPriceOiRelationFundingSemanticsAndLiquidations()
    {
        LaneBOpenInterestObservation[] oi =
        [
            Oi("oi-0", 0, 100m, 1),
            Oi("oi-1", 1, 120m, 2),
            Oi("oi-7", 7, 130m, 3)
        ];
        LaneBFundingObservation[] funding =
        [
            Funding("fund-realized", 2, 0.01m, "realized", 4),
            Funding("fund-forecast", 3, 0.02m, "forecast", 5)
        ];
        LaneBLiquidationObservation[] liquidations =
        [
            Liquidation("liq-buy", 4, 100m, 2m, TradeSide.Buy, 6),
            Liquidation("liq-sell", 5, 101m, 1m, TradeSide.Sell, 7)
        ];
        DerivativeVolumeAnalysisResult result = Calculate(oi, funding, liquidations,
            [TradeRow("price-0", 0, 100m, 1), TradeRow("price-1", 1, 101m, 1),
             TradeRow("price-7", 7, 102m, 1)]);

        Assert.Equal(10m, result.OpenInterestDelta);
        Assert.Equal(10m / 120m, result.NormalizedOpenInterestChange);
        Assert.Equal(10m, result.RollingOpenInterestChange);
        Assert.Equal(PriceOiRelationship.PriceUpOiUp,
            result.OpenInterest[^1].PriceRelationship);
        Assert.Equal(0.01m, result.LatestRealizedFundingRate);
        Assert.Equal(0.02m, result.LatestForecastFundingRate);
        Assert.Equal(2m, result.BuyLiquidationVolume);
        Assert.Equal(1m, result.SellLiquidationVolume);
        Assert.Equal(1m / 3m, result.LiquidationImbalance);
        Assert.Equal(2, result.LiquidationClusters.Count);
        Assert.All(result.LiquidationClusters, cluster =>
            Assert.Equal(AnalyticsHypothesisState.Observed, cluster.Assessment.State));
    }

    [Fact]
    public void ZeroOiBaselineIsExplicitAndCannotBecomeQualifiedReady()
    {
        DerivativeVolumeAnalysisResult result = Calculate(
            [Oi("oi-0", 0, 0m, 1), Oi("oi-1", 1, 10m, 2)],
            [], [], []);

        Assert.Equal(10m, result.OpenInterestDelta);
        Assert.Null(result.NormalizedOpenInterestChange);
        Assert.Equal(AnalyticsQualityStatus.Unavailable, result.Quality.Status);
        Assert.False(result.Quality.IsQualifiedReady);
    }

    [Fact]
    public void FutureRowsDoNotChangeTheCausalPrefixAndUnknownFundingKindStaysUnknown()
    {
        LaneBOpenInterestObservation[] oi = [Oi("oi", 0, 100m, 1)];
        LaneBFundingObservation[] funding = [Funding("current-unclassified", 0, 0.03m,
            "unclassified", 2)];
        DerivativeVolumeAnalysisResult before = Calculate(oi, funding, [], []);
        LaneBInput laneB = new(Instrument, [.. oi, Oi("future-oi", 20, 999m, 3)],
            [.. funding, Funding("future-funding", 20, 0.9m, "unclassified", 4)], "test");
        DerivativeVolumeInput input = new(Instrument, laneB, [], [], Cursor(), "test");
        DerivativeVolumeAnalysisResult after = DerivativeVolumeAnalytics.Calculate(input,
            Configuration());

        Assert.Equal(before, after);
        Assert.Equal(AnalyticsQualityStatus.UnknownConfiguration, after.Quality.Status);
        Assert.Equal(FundingSemanticKind.Unknown, after.Funding[0].SemanticKind);
    }

    [Fact]
    public void DuplicateConflictAndOutOfOrderLiquidationsAreVisible()
    {
        LaneBLiquidationObservation duplicate = Liquidation("same", 0, 100m, 1m,
            TradeSide.Buy, 1);
        DerivativeVolumeAnalysisResult duplicateResult = Calculate([], [],
            [duplicate, duplicate], []);
        DerivativeVolumeAnalysisResult conflictResult = Calculate([], [],
            [duplicate, Liquidation("same", 1, 101m, 1m, TradeSide.Buy, 2)], []);
        DerivativeVolumeAnalysisResult outOfOrderResult = Calculate([], [],
            [Liquidation("late", 1, 101m, 1m, TradeSide.Buy, 2),
             Liquidation("early", 0, 100m, 1m, TradeSide.Buy, 1)], []);

        Assert.Equal(AnalyticsQualityStatus.Duplicate, duplicateResult.Quality.Status);
        Assert.Equal(AnalyticsQualityStatus.Conflict, conflictResult.Quality.Status);
        Assert.Equal(AnalyticsQualityStatus.OutOfOrder, outOfOrderResult.Quality.Status);
    }

    private static DerivativeVolumeAnalysisResult Calculate(
        IEnumerable<LaneBOpenInterestObservation> oi,
        IEnumerable<LaneBFundingObservation> funding,
        IEnumerable<LaneBLiquidationObservation> liquidations,
        IEnumerable<CaptureEnvelope> prices)
    {
        LaneBInput laneB = new(Instrument, oi, funding, "test");
        DerivativeVolumeInput input = new(Instrument, laneB, liquidations, prices,
            Cursor(), "test");
        return DerivativeVolumeAnalytics.Calculate(input, Configuration());
    }

    private static DerivativeVolumeAnalyticsConfiguration Configuration() => new(
        "test-derivatives-v1",
        new LaneBInputConfiguration("lane-b-test", "contracts", "rate", null,
            true, false, false),
        TimeSpan.FromMinutes(5), 100, 1m, 1, null, "realized", "forecast");

    private static LaneBOpenInterestObservation Oi(string id, int minute, decimal value,
        long sequence)
    {
        DateTimeOffset time = BaseTime.AddMinutes(minute);
        return new LaneBOpenInterestObservation("oi-source",
            new OIUpdate(id, Instrument, new UtcTimestamp(time), value), "contracts", "test",
            new UtcTimestamp(time), new UtcTimestamp(time.AddMilliseconds(1)), sequence);
    }

    private static LaneBFundingObservation Funding(string id, int minute, decimal rate,
        string kind, long sequence)
    {
        DateTimeOffset time = BaseTime.AddMinutes(minute);
        return new LaneBFundingObservation("funding-source",
            new FundingUpdate(id, Instrument, new UtcTimestamp(time), rate), "rate", kind,
            "test", new UtcTimestamp(time), new UtcTimestamp(time.AddMilliseconds(1)), sequence);
    }

    private static LaneBLiquidationObservation Liquidation(string id, int minute,
        decimal price, decimal quantity, TradeSide side, long sequence)
    {
        DateTimeOffset time = BaseTime.AddMinutes(minute);
        return new LaneBLiquidationObservation("liquidation-source", id, Instrument,
            new UtcTimestamp(time), new UtcTimestamp(time),
            new UtcTimestamp(time.AddMilliseconds(1)), null, sequence, side,
            new Quantity(quantity), new Price(price), "test");
    }

    private static CaptureEnvelope TradeRow(string id, int minute, decimal price,
        long sequence)
    {
        DateTimeOffset time = BaseTime.AddMinutes(minute);
        Trade trade = new(id, Instrument, new UtcTimestamp(time), new Price(price),
            new Quantity(1m), TradeSide.Buy);
        return CaptureEnvelope.FromMarketEvent("price-stream", sequence, trade,
            new UtcTimestamp(time), new UtcTimestamp(time.AddMilliseconds(1)), sequence,
            new CaptureProvenance("test", "trades", null, id, null, []));
    }

    private static CausalEventCursor Cursor() =>
        new(new UtcTimestamp(BaseTime.AddMinutes(10)), 100);
}
