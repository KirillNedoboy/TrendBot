using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class LiquidityHistoryAnalyticsTests
{
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset BaseTime =
        new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReusesCausalBookReconstructionForBandsConcentrationPersistenceAndOfi()
    {
        LiquidityHistoryAnalysisResult result = Calculate(DepthRows());

        Assert.Equal(LaneCFeatureState.Ready, result.SourceState);
        Assert.True(result.IsConfirmable);
        Assert.Equal(99m, result.BestBid);
        Assert.Equal(101m, result.BestAsk);
        Assert.Equal(100m, result.MidPrice);
        Assert.Equal(2m, result.Spread);
        Assert.Equal(6m, result.BidBandDepth);
        Assert.Equal(13m, result.AskBandDepth);
        Assert.Equal(1m, result.BidConcentration);
        Assert.Equal(1m, result.AskConcentration);
        Assert.Equal(-9m, result.OrderFlowImbalance);
        Assert.Equal(2, result.HistoryRows.Count);
        Assert.Equal(1m, result.Levels.Single(level => level.Price.Value == 99m).Persistence);
        Assert.Equal(0.5m, result.Levels.Single(level => level.Price.Value == 102m).Persistence);
        Assert.Equal(8m, Assert.Single(result.Books[1].Asks, level => level.Price.Value == 101m).Quantity.Value);
        Assert.Equal(5m, Assert.Single(result.Books[1].Asks, level => level.Price.Value == 102m).Quantity.Value);
        Assert.Equal(6m, Assert.Single(result.Books[1].Bids).Quantity.Value);
    }

    [Fact]
    public void StaleAndSequenceGapBooksCannotConfirmLiquidity()
    {
        LiquidityHistoryAnalysisResult stale = Calculate(DepthRows(), maximumBookAge:
            TimeSpan.FromSeconds(10));
        CaptureEnvelope[] gapRows = DepthRows(gap: true);
        LiquidityHistoryAnalysisResult gap = Calculate(gapRows);

        Assert.Equal(LaneCFeatureState.Stale, stale.SourceState);
        Assert.Equal(AnalyticsQualityStatus.Stale, stale.Quality.Status);
        Assert.False(stale.IsConfirmable);
        Assert.Equal(LaneCFeatureState.SequenceGap, gap.SourceState);
        Assert.Equal(AnalyticsQualityStatus.SequenceGap, gap.Quality.Status);
        Assert.False(gap.IsConfirmable);
    }

    [Fact]
    public void DuplicateAndFutureCaptureRowsAreCausalAndVisible()
    {
        CaptureEnvelope[] rows = DepthRows();
        LiquidityHistoryAnalysisResult before = Calculate(rows);
        LiquidityHistoryAnalysisResult after = Calculate([.. rows, FutureDepthRow()]);
        LiquidityHistoryAnalysisResult duplicate = Calculate([.. rows, rows[0]]);

        Assert.Equal(before, after);
        Assert.Equal(AnalyticsQualityStatus.Duplicate, duplicate.Quality.Status);
        Assert.False(duplicate.IsConfirmable);
    }

    private static LiquidityHistoryAnalysisResult Calculate(
        IEnumerable<CaptureEnvelope> records, TimeSpan? maximumBookAge = null)
    {
        LiquidityHistoryInput input = new(Instrument, records, Cursor(), "test");
        LaneCFeatureConfiguration laneC = new("lane-c-test", TimeSpan.FromMinutes(10),
            maximumBookAge ?? TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2), 2, 100,
            1m, 1m, 0.5m);
        LiquidityHistoryAnalyticsConfiguration configuration = new("test-liquidity-v1",
            laneC, 2m, 100);
        return LiquidityHistoryAnalytics.Calculate(input, configuration);
    }

    private static CaptureEnvelope[] DepthRows(bool gap = false)
    {
        DateTimeOffset first = BaseTime;
        DateTimeOffset second = BaseTime.AddMinutes(1);
        BookDelta snapshot = new("snapshot", Instrument, new UtcTimestamp(first),
            [Level(99m, 10m)], [Level(101m, 8m)]);
        BookDelta delta = new("delta", Instrument, new UtcTimestamp(second),
            [Level(99m, 6m)], [Level(101m, 8m), Level(102m, 5m)]);
        return
        [
            DepthEnvelope(snapshot, first, 0,
                new CaptureDepthMetadata(1, 1, null, 1, true)),
            DepthEnvelope(delta, second, 1,
                new CaptureDepthMetadata(2, 2, gap ? 9 : 1, 1, false)),
            TradeEnvelope()
        ];
    }

    private static CaptureEnvelope FutureDepthRow()
    {
        DateTimeOffset future = BaseTime.AddMinutes(20);
        BookDelta delta = new("future", Instrument, new UtcTimestamp(future),
            [Level(99m, 1m)], [Level(101m, 1m)]);
        return DepthEnvelope(delta, future, 20,
            new CaptureDepthMetadata(20, 20, 19, 1, false));
    }

    private static CaptureEnvelope DepthEnvelope(BookDelta depth, DateTimeOffset time,
        long stableSequence, CaptureDepthMetadata metadata) =>
        CaptureEnvelope.FromMarketEvent("depth-stream", stableSequence, depth,
            new UtcTimestamp(time), new UtcTimestamp(time.AddMilliseconds(1)),
            stableSequence, new CaptureProvenance("test", "depth", null, depth.EventId,
                null, new(["depth"]), metadata));

    private static CaptureEnvelope TradeEnvelope()
    {
        DateTimeOffset time = BaseTime.AddMinutes(1);
        Trade trade = new("trade", Instrument, new UtcTimestamp(time), new Price(100m),
            new Quantity(1m), TradeSide.Buy);
        return CaptureEnvelope.FromMarketEvent("trade-stream", 2, trade,
            new UtcTimestamp(time), new UtcTimestamp(time.AddMilliseconds(1)), 2,
            new CaptureProvenance("test", "trades", null, "trade", null, []));
    }

    private static BookLevel Level(decimal price, decimal quantity) =>
        new(new Price(price), new Quantity(quantity));

    private static CausalEventCursor Cursor() =>
        new(new UtcTimestamp(BaseTime.AddMinutes(3)), 10);
}
