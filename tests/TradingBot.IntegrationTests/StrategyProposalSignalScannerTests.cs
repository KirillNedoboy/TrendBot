using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalSignalScannerTests
{
    private const string Symbol = "BTCUSDT";
    private static readonly DateTimeOffset Boundary = new(2025, 1, 3, 8, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FreshOkxCloseCanProduceOnlyTheLatestDirectionalCandidate(bool isLong)
    {
        var prefix = Prefix(isLong);
        var series = Scan(prefix);
        Assert.True(series.CanEmit);
        Assert.Equal(56, series.Bars.Count);
        var hit = Assert.Single(StrategyProposalSignalScanner.Evaluate1H(series.Bars));
        Assert.Equal("Donchian", hit.Strategy);
        Assert.Equal("accepted-close-breakout", hit.Variant);
        Assert.Equal(isLong ? Direction.Long : Direction.Short, hit.Side);
        Assert.Equal(Boundary, hit.CloseUtc);
        Assert.Equal(Boundary.AddSeconds(1), hit.AvailableUtc);
        Assert.Equal(isLong ? 101m : 99m, hit.Reference);
        Assert.Null(hit.Stop);
        Assert.Empty(StrategyProposalSignalScanner.Evaluate1H(series.Bars.Take(55).ToArray()));
    }

    [Theory]
    [InlineData("bootstrap")]
    [InlineData("rest")]
    [InlineData("no-trigger")]
    [InlineData("foreign-venue")]
    [InlineData("delayed")]
    public void HistoricalRecoveryOrUnprovenInputsCannotEmit(string state)
    {
        var rows = Prefix(true);
        var rowsSource = state == "foreign-venue" ? "binance-usdm-rest:BTCUSDT:1h" : null;
        rows[^1] = Receipt(56, Boundary, 104m, websocket: state is not ("rest" or "foreign-venue"),
            trigger: state != "no-trigger", sourceOverride: rowsSource,
            availability: state == "delayed" ? Boundary.AddMinutes(6) : null);
        var result = Scan(rows, initial: state == "bootstrap" ? 56 : 55, now: Boundary.AddMinutes(6));
        Assert.False(result.CanEmit);
        Assert.Equal(state == "foreign-venue" ? 55 : 56, result.Bars.Count);
    }

    [Fact]
    public void AGapCannotJoinTwoSeparatedHistories()
    {
        var rows = Prefix(true);
        rows.RemoveAt(50);
        var series = Scan(rows);
        Assert.True(series.CanEmit);
        Assert.Equal(5, series.Bars.Count);
        Assert.Empty(StrategyProposalSignalScanner.Evaluate1H(series.Bars));
    }

    [Fact]
    public void FutureReceiptAndConflictingCloseFailClosed()
    {
        var rows = Prefix(true);
        Assert.Throws<InvalidDataException>(() => Scan(rows, now: Boundary));
        rows.Add(Receipt(57, Boundary, 105m, websocket: true, trigger: true));
        Assert.Throws<InvalidDataException>(() => Scan(rows));
    }

    private static StrategyProposalSignalScanner.Series Scan(List<NativeBarInputLedgerReceipt> rows,
        long initial = 55, DateTimeOffset? now = null)
        => StrategyProposalSignalScanner.Read(new(new(rows[^1].IntakeSequence, null, null), rows), Symbol,
            now ?? Boundary.AddSeconds(2), Boundary.AddMinutes(-20), initial);

    private static List<NativeBarInputLedgerReceipt> Prefix(bool isLong)
    {
        List<NativeBarInputLedgerReceipt> rows = [];
        for (int i = 1; i < 56; i++)
            rows.Add(Receipt(i, Boundary.AddHours(i - 56), 100m, websocket: true, trigger: true));
        rows.Add(Receipt(56, Boundary, isLong ? 104m : 96m, websocket: true, trigger: true));
        return rows;
    }

    private static NativeBarInputLedgerReceipt Receipt(long sequence, DateTimeOffset close, decimal price,
        bool websocket, bool trigger, string? sourceOverride = null, DateTimeOffset? availability = null)
    {
        long inclusiveClose = close.ToUnixTimeMilliseconds() - 1;
        DateTimeOffset received = availability ?? close.AddSeconds(1);
        var kline = new BinanceKline(close.AddHours(-1).ToUnixTimeMilliseconds(), price, price + 1m, price - 1m,
            price, 12m, inclusiveClose, price * 12m, 1, 0m, 0m, "0", "1h", true);
        string source = sourceOverride ?? (websocket ? "btcusdt@kline_1h:okx-business-BTCUSDT-1" : "okx-usdt-swap-rest:BTCUSDT:1h");
        var sourceMetadata = new BinanceKlineSourceMetadata(websocket ? BinanceKlineSourceKind.WebSocket : BinanceKlineSourceKind.Rest,
            source, websocket ? inclusiveClose : null, new(received), new(received), sequence);
        var revision = BinanceKlineIngestionBoundary.Evaluate(Symbol, kline, sourceMetadata);
        Assert.NotNull(revision.CoreBar);
        var payload = JsonSerializer.Serialize(new { formatVersion = 1, symbol = Symbol, kline, sourceMetadata }, Wire);
        return new(sequence, revision.Identity.EventId, revision.RevisionHash, NativeBarInputReceiptStatus.Accepted,
            payload, null, null, trigger ? revision.Identity.EventId : null, trigger ? new(close) : null);
    }
}
