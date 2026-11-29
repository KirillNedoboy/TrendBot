using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class MarketVolumeAnalyticsTests
{
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset BaseTime =
        new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CalculatesAggressorVolumesCvdProfileValueAreaFootprintAndVwap()
    {
        CaptureEnvelope[] records =
        [
            TradeRow("buy-1", 0, 100.2m, 2m, TradeSide.Buy, 1),
            TradeRow("sell-1", 1, 101.1m, 1m, TradeSide.Sell, 2),
            TradeRow("buy-2", 2, 100.8m, 3m, TradeSide.Buy, 3)
        ];

        MarketVolumeAnalysisResult result = Calculate(records);

        Assert.Equal(3, result.ObservedTradeCount);
        Assert.Equal(5m, result.AggressiveBuyVolume);
        Assert.Equal(1m, result.AggressiveSellVolume);
        Assert.Equal(4m, result.VolumeDelta);
        Assert.Equal(2m / 3m, result.NormalizedDelta);
        Assert.Equal(4m, result.CumulativeVolumeDelta);
        Assert.Equal(4m, result.RollingCvd);
        Assert.Equal((2m * 100.2m + 101.1m + 3m * 100.8m) / 6m, result.TradeVwap);
        Assert.Equal(result.TradeVwap, result.AnchoredVwap);
        Assert.Equal(100m, result.Poc);
        Assert.Equal(100m, result.Val);
        Assert.Equal(101m, result.Vah);
        Assert.Equal(5m, Assert.Single(result.Footprint, row => row.Bin.LowerPrice == 100m).Bin.BuyVolume);
        Assert.Equal(1m, Assert.Single(result.Footprint, row => row.Bin.LowerPrice == 101m).Bin.SellVolume);
        Assert.Equal(AnalyticsQualityStatus.Ready, result.Quality.Status);
        Assert.Null(result.RawTradeCount);
    }

    [Fact]
    public void PocAndValueAreaUseLowestPriceTieAndLowerNeighborTie()
    {
        CaptureEnvelope[] records =
        [
            TradeRow("low", 0, 100m, 1m, TradeSide.Buy, 1),
            TradeRow("middle", 1, 101m, 1m, TradeSide.Buy, 2),
            TradeRow("high", 2, 102m, 1m, TradeSide.Sell, 3)
        ];
        MarketVolumeAnalysisResult result = Calculate(records, valueAreaFraction: 0.8m);

        Assert.Equal(100m, result.Poc);
        Assert.Equal(100m, result.Val);
        Assert.Equal(103m, result.Vah);
        Assert.Equal(3, result.Profile.Count);
    }

    [Fact]
    public void CvdDivergenceIsAConfiguredHypothesisAndUsesExistingTradeSide()
    {
        CaptureEnvelope[] records =
        [
            TradeRow("buy-1", 0, 101m, 1m, TradeSide.Buy, 1),
            TradeRow("buy-2", 1, 100m, 1m, TradeSide.Buy, 2)
        ];
        MarketVolumeAnalysisResult result = Calculate(records,
            divergenceMinimumPriceChange: 1m, divergenceMinimumCvdChange: 1m);

        Assert.Equal(AnalyticsHypothesisState.Observed, result.CvdDivergence.State);
        Assert.Equal("bullish", result.CvdDivergence.Classification);
    }

    [Fact]
    public void DuplicateConflictOutOfOrderAndMissingCoverageRemainNonReady()
    {

        CaptureEnvelope original = TradeRow("same", 0, 100m, 1m, TradeSide.Buy, 1);
        MarketVolumeAnalysisResult duplicate = Calculate([original, original]);
        MarketVolumeAnalysisResult conflict = Calculate([original,
            TradeRow("same", 1, 101m, 1m, TradeSide.Buy, 2)]);
        MarketVolumeAnalysisResult outOfOrder = Calculate([
            TradeRow("late", 1, 101m, 1m, TradeSide.Buy, 2),
            TradeRow("early", 0, 100m, 1m, TradeSide.Buy, 1)]);
        MarketVolumeAnalysisResult empty = Calculate([]);

        Assert.Equal(AnalyticsQualityStatus.Duplicate, duplicate.Quality.Status);
        Assert.Equal(AnalyticsQualityStatus.Conflict, conflict.Quality.Status);
        Assert.Equal(AnalyticsQualityStatus.OutOfOrder, outOfOrder.Quality.Status);
        Assert.Equal(AnalyticsQualityStatus.InsufficientCoverage, empty.Quality.Status);
        Assert.False(duplicate.Quality.IsQualifiedReady);
    }
    [Fact]
    public void DerivedHypothesesRemainNamedAndAbsorptionNeedsCausalReaction()
    {
        CaptureEnvelope[] records =
        [
            TradeRow("buy-1", 0, 100m, 1m, TradeSide.Buy, 1),
            TradeRow("buy-2", 1, 100m, 1m, TradeSide.Buy, 2)
        ];
        MarketAbsorptionEvidence evidence = new("support-1",
            new UtcTimestamp(BaseTime), new UtcTimestamp(BaseTime.AddMinutes(2)),
            new UtcTimestamp(BaseTime.AddMinutes(2).AddMilliseconds(1)), 1m);
        MarketVolumeInput input = new(Instrument, records, Cursor(), null, "test",
            evidence, null);
        MarketVolumeAnalyticsConfiguration configuration = new("test-volume-v1",
            MarketVolumeAnchorPolicy.Rolling, TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 1m, 0.6m, 100,
            MarketCvdResetPolicy.ResetAtWindowStart, absorptionMinimumVolume: 2m,
            absorptionMaximumPriceMove: 1m);
        MarketVolumeAnalysisResult result = MarketVolumeAnalytics.Calculate(input,
            configuration);

        Assert.Equal(AnalyticsHypothesisState.Observed,
            result.DerivedHypotheses.Single(item => item.Name == "absorption").State);
        Assert.Equal(4, result.DerivedHypotheses.Count);
        Assert.Equal(AnalyticsHypothesisState.Unknown,
            result.DerivedHypotheses.Single(item => item.Name == "failed-auction").State);
    }

    [Fact]
    public void FutureAvailabilityAndCallerAnchorCannotRewriteOrUpgradeThePrefix()
    {
        CaptureEnvelope[] prefix = [TradeRow("trade", 0, 100m, 2m, TradeSide.Buy, 1)];
        MarketVolumeAnalysisResult before = Calculate(prefix);
        MarketVolumeAnalysisResult after = Calculate([.. prefix,
            TradeRow("future", 20, 200m, 99m, TradeSide.Sell, 2)]);
        Assert.Equal(before, after);

        MarketVolumeAnchor anchor = new(MarketVolumeAnchorKind.Structural,
            new UtcTimestamp(BaseTime.AddMinutes(1)),
            new UtcTimestamp(BaseTime.AddMinutes(30)), "future-anchor");
        MarketVolumeInput input = new(Instrument, prefix,
            Cursor(), anchor, "test");
        MarketVolumeAnalysisResult unavailable = MarketVolumeAnalytics.Calculate(input,
            Configuration(MarketVolumeAnchorPolicy.Caller));

        Assert.Equal(AnalyticsQualityStatus.Unavailable, unavailable.Quality.Status);
        Assert.False(unavailable.Quality.IsQualifiedReady);
    }

    private static MarketVolumeAnalysisResult Calculate(IEnumerable<CaptureEnvelope> records,
        decimal valueAreaFraction = 0.6m, decimal? divergenceMinimumPriceChange = null,
        decimal? divergenceMinimumCvdChange = null)
    {
        MarketVolumeInput input = new(Instrument, records, Cursor(), null, "test",
            coverageStart: new(BaseTime), coverageEndExclusive: Cursor().AsOf);
        return MarketVolumeAnalytics.Calculate(input, Configuration(
            MarketVolumeAnchorPolicy.Rolling, valueAreaFraction,
            divergenceMinimumPriceChange, divergenceMinimumCvdChange));
    }

    private static MarketVolumeAnalyticsConfiguration Configuration(
        MarketVolumeAnchorPolicy policy, decimal valueAreaFraction = 0.6m,
        decimal? divergenceMinimumPriceChange = null,
        decimal? divergenceMinimumCvdChange = null) => new("test-volume-v1", policy,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
        1m, valueAreaFraction, 100, MarketCvdResetPolicy.ResetAtWindowStart,
        divergenceMinimumPriceChange: divergenceMinimumPriceChange,
        divergenceMinimumCvdChange: divergenceMinimumCvdChange);

    private static CaptureEnvelope TradeRow(string id, int minute, decimal price,
        decimal quantity, TradeSide side, long sequence)
    {
        DateTimeOffset eventTime = BaseTime.AddMinutes(minute);
        Trade trade = new(id, Instrument, new UtcTimestamp(eventTime), new Price(price),
            new Quantity(quantity), side);
        return CaptureEnvelope.FromMarketEvent("trade-stream", sequence, trade,
            new UtcTimestamp(eventTime), new UtcTimestamp(eventTime.AddMilliseconds(1)),
            sequence, new CaptureProvenance("test", "trades", null, id, null, []));
    }

    private static CausalEventCursor Cursor() =>
        new(new UtcTimestamp(BaseTime.AddMinutes(10)), 100);
}
