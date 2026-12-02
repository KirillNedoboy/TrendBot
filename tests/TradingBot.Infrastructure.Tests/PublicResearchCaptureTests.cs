using System.IO.Compression;
using System.Text;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed class PublicResearchCaptureTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KlineDirectionalProjectionPreservesFullVolumeFieldsAndExplicitCvdAnchor(bool hasHeader)
    {
        DateOnly month = new(2026, 11, 1);
        long firstOpen = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)
            .ToUnixTimeMilliseconds();
        long secondOpen = firstOpen + 900_000;
        string csv = string.Join('\n',
            Kline(firstOpen, 100m, 101m, 99m, 100.5m, 0m, 0m, 0m, 0m),
            Kline(secondOpen, 100.5m, 102m, 100m, 101m, 10m, 1005m, 6m, 603m)) + "\n";
        if (hasHeader) csv = "open_time,open,high,low,close,volume,close_time,quote_volume,count,taker_buy_volume,taker_buy_quote_volume,ignore\n" + csv;

        byte[] zip = CreateZip("BTCUSDT", "15m", month, csv);
        var rows = BinanceArchiveKlineDirectionalVolume.Parse(zip, "BTCUSDT", "15m", month,
            BinanceArchivePeriod.Monthly, initialCumulativeDelta: 5m);

        Assert.Equal(2, rows.Count);
        Assert.Null(rows[0].NormalizedBaseDelta);
        Assert.Equal(5m, rows[0].CumulativeBaseDelta);
        Assert.Equal(4m, rows[1].AggressiveSellBaseVolume);
        Assert.Equal(2m, rows[1].BaseVolumeDelta);
        Assert.Equal(0.2m, rows[1].NormalizedBaseDelta);
        Assert.Equal(7m, rows[1].CumulativeBaseDelta);
        Assert.Equal(5m, rows[1].CvdAnchorBaseDelta);
        Assert.Equal("caller-supplied-initial-cumulative-delta", rows[1].CvdAnchorPolicy);
        Assert.Equal(PublicQuantityUnit.BaseAsset, rows[1].BaseVolumeUnit);
        Assert.Equal(PublicQuantityUnit.QuoteAsset, rows[1].QuoteVolumeUnit);
        Assert.Equal(PublicTimestampPrecision.UnixMilliseconds, rows[1].TimestampPrecision);
        Assert.Equal(PublicResearchCapture.BinanceKlineDirectionalVolumeSourceVersion,
            rows[1].SourceVersion);
    }

    [Fact]
    public void BinanceAggregateTradeJsonUsesBuyerMakerSemanticsAndCausalFields()
    {
        DateTimeOffset received = new(2026, 11, 28, 12, 0, 1, TimeSpan.Zero);
        BinanceAggregateTradeObservation observation =
            PublicResearchCapture.ParseBinanceAggregateTradeJson(
                "{\"stream\":\"btcusdt@aggTrade\",\"data\":{"
                + "\"e\":\"aggTrade\",\"E\":1700000000123,\"s\":\"BTCUSDT\","
                + "\"a\":42,\"p\":\"100.25\",\"q\":\"2.5\",\"f\":40,"
                + "\"l\":41,\"T\":1700000000111,\"m\":true,\"M\":true}}",
                received, 7);

        BinanceAggregateTradeNormalizationResult normalized =
            PublicResearchCapture.NormalizeBinanceAggregateTrades([observation]);

        Assert.Equal(PublicTradeAggressorSide.Sell, normalized.Trades[0].AggressorSide);
        Assert.Equal(PublicQuantityUnit.Unspecified, normalized.Trades[0].QuantityUnit);
        Assert.Equal(1700000000123, normalized.Trades[0].EventTimeMilliseconds);
        Assert.Equal(1700000000111, normalized.Trades[0].ExchangeTimeMilliseconds);
        Assert.Equal(received, normalized.Trades[0].ReceivedAtUtc);
        Assert.Equal(7, normalized.Trades[0].StableSequence);
    }

    [Fact]
    public void BybitAllLiquidationNormalizesFullPushBatchAndPositionSide()
    {
        BybitAllLiquidationBatch batch = PublicResearchCapture.ParseBybitAllLiquidationJson(
            "{\"topic\":\"allLiquidation.BTCUSDT\",\"type\":\"snapshot\","
            + "\"ts\":1739502303204,\"data\":["
            + "{\"T\":1739502302929,\"s\":\"BTCUSDT\",\"S\":\"Buy\",\"v\":\"2\",\"p\":\"100\"},"
            + "{\"T\":1739502302930,\"s\":\"BTCUSDT\",\"S\":\"Sell\",\"v\":\"3\",\"p\":\"101\"}]}"
            , new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(PublicLiquidationCoverageKind.BybitAllLiquidationPushBatch,
            batch.CoverageKind);
        Assert.Equal(PublicResearchCapture.BybitAllLiquidationCoverage,
            batch.CoverageDescription);
        Assert.Equal(BybitLiquidatedPositionSide.LongPosition, batch.Items[0].LiquidatedPositionSide);
        Assert.Equal(BybitLiquidatedPositionSide.ShortPosition, batch.Items[1].LiquidatedPositionSide);
        Assert.Equal(2m, batch.Items[0].ExecutedSize);
        Assert.Equal(PublicQuantityUnit.Unspecified, batch.Items[0].SizeUnit);
    }

    [Fact]
    public void PublicParsersRejectMalformedOrZeroFields()
    {
        Assert.Throws<InvalidDataException>(() =>
            PublicResearchCapture.ParseBinanceAggregateTradeJson(
                "{\"e\":\"aggTrade\",\"E\":1,\"s\":\"BTCUSDT\",\"a\":1,"
                + "\"p\":\"0\",\"q\":\"1\",\"f\":1,\"l\":1,\"T\":1,\"m\":false}",
                DateTimeOffset.UtcNow, 0));

        Assert.Throws<InvalidDataException>(() =>
            PublicResearchCapture.ParseBybitAllLiquidationJson(
                "{\"topic\":\"allLiquidation.BTCUSDT\",\"type\":\"snapshot\",\"ts\":1,"
                + "\"data\":[{\"T\":1,\"s\":\"BTCUSDT\",\"S\":\"Buy\","
                + "\"v\":\"0\",\"p\":\"100\"}]}", DateTimeOffset.UtcNow));
    }

    private static string Kline(long open, decimal openPrice, decimal high, decimal low,
        decimal close, decimal volume, decimal quoteVolume, decimal takerBuyVolume,
        decimal takerBuyQuoteVolume) =>
        FormattableString.Invariant($"{open},{openPrice},{high},{low},{close},{volume},{open + 899_999},{quoteVolume},1,{takerBuyVolume},{takerBuyQuoteVolume},0");

    private static byte[] CreateZip(string symbol, string timeframe, DateOnly month, string csv)
    {
        using MemoryStream output = new();
        using (ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true))
        using (StreamWriter writer = new(archive.CreateEntry(
            $"{symbol}-{timeframe}-{month:yyyy-MM}.csv").Open(), new UTF8Encoding(false)))
        {
            writer.Write(csv);
        }

        return output.ToArray();
    }
}
