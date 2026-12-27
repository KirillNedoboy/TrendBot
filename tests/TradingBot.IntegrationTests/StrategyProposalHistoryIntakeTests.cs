using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.App;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalHistoryIntakeTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    [Fact]
    public void DisjointBackupAndCurrentHistoryJoinWithoutCreatingLiveTrigger()
    {
        var result = Read(Snapshot(Row(1, 1), Row(2, 2)), Snapshot(Row(1, 3), Row(2, 4)));
        Assert.Equal(4, result.Bars.Count);
        Assert.False(result.CanEmit);
        Assert.Equal(0, result.Sequence);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, result.Bars.Select(b => b.StableSequence));
    }

    [Fact]
    public void DuplicateObservationAndInputOrderingAreDeterministic()
    {
        var a = Snapshot(Row(1, 1), Row(2, 2));
        var b = Snapshot(Row(2, 2), Row(3, 3));
        var forward = Read(a, b);
        var reverse = Read(b, a);
        Assert.Equal(3, forward.Bars.Count);
        Assert.Equal(forward.Bars, reverse.Bars);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DifferingPricesOrAvailabilityCannotBeSilentlyMerged(bool availability)
    {
        var changed = availability ? Row(1, 1, delayHours: 2) : Row(1, 1, price: 102m);
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(Row(1, 1)), Snapshot(changed)));
    }

    [Fact]
    public void EqualPricesDoNotEraseDifferentReceiptIdentity()
    {
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(Row(1, 1)), Snapshot(Row(2, 1))));
    }
    [Fact]
    public void LateRecoveryIsNotBackdatedAcrossTheJoinedPrefix()
    {
        var result = Read(Snapshot(Row(1, 1, delayHours: 4)), Snapshot(Row(1, 2), Row(2, 3)));
        Assert.All(result.Bars, b => Assert.Equal(Start.AddHours(5).AddSeconds(1), b.ClosedValueAvailableAt.Value));
        Assert.False(result.CanEmit);
    }

    [Fact]
    public void GapPreservesOnlyLatestContiguousSuffix()
    {
        var result = Read(Snapshot(Row(1, 1)), Snapshot(Row(1, 3), Row(2, 4)));
        Assert.Equal(2, result.Bars.Count);
        Assert.Equal(Start.AddHours(3), result.Bars[0].CloseTime.Value);
    }

    [Fact]
    public void ForeignVenueDoesNotBecomeOkxHistory()
    {
        Assert.Empty(Read(Snapshot(Row(1, 1, source: "binance-usdm-rest:BTCUSDT:1h"))).Bars);
    }

    [Fact]
    public void ReceiptDigestMismatchFailsClosed()
    {
        var corrupt = Row(1, 1) with { RevisionHash = new string('0', 64) };
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(corrupt)));
    }

    [Fact]
    public void FutureAvailabilityAndWrongInstrumentFailClosed()
    {
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(Row(1, 1, delayHours: 30))));
        Assert.Throws<InvalidDataException>(() => StrategyProposalSignalScanner.ReadHistory(
            [Snapshot(Row(1, 1))], "ETHUSDT", Start.AddDays(1)));
    }

    [Fact]
    public void BoundsAndInvalidCursorDoNotAllowPartialHistory()
    {
        Assert.Throws<ArgumentException>(() => Read(Enumerable.Repeat(Snapshot(), 9).ToArray()));
        Assert.Throws<InvalidDataException>(() => Read(new NativeBarInputLedgerSnapshot(new(0, null, null), [Row(1, 1)])));
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(Row(2, 1), Row(1, 2))));
        Assert.Throws<InvalidDataException>(() => Read(Snapshot(Row(1, 1) with { PayloadJson = new string('x', 16_385) })));
    }

    private static StrategyProposalSignalScanner.Series Read(params NativeBarInputLedgerSnapshot[] snapshots)
        => StrategyProposalSignalScanner.ReadHistory(snapshots, "BTCUSDT", Start.AddDays(1));

    private static NativeBarInputLedgerSnapshot Snapshot(params NativeBarInputLedgerReceipt[] rows)
        => new(new(rows.Length == 0 ? 0 : rows.Max(r => r.IntakeSequence), null, null), rows);

    private static NativeBarInputLedgerReceipt Row(long sequence, int hour, decimal price = 100m,
        int delayHours = 0, string source = "okx-usdt-swap-rest:BTCUSDT:1h")
    {
        var close = Start.AddHours(hour);
        var received = close.AddHours(delayHours).AddSeconds(1);
        var kline = new BinanceKline(close.AddHours(-1).ToUnixTimeMilliseconds(), price, price + 1m, price - 1m,
            price, 12m, close.ToUnixTimeMilliseconds() - 1, price * 12m, 1, 0m, 0m, "0", "1h", true);
        var sourceMetadata = new BinanceKlineSourceMetadata(BinanceKlineSourceKind.Rest, source, null,
            new(received), new(received), sequence);
        var result = BinanceKlineIngestionBoundary.Evaluate("BTCUSDT", kline, sourceMetadata);
        string json = JsonSerializer.Serialize(new { formatVersion = 1, symbol = "BTCUSDT", kline, sourceMetadata }, Wire);
        return new(sequence, result.Identity.EventId, result.RevisionHash, NativeBarInputReceiptStatus.Accepted,
            json, null, null, null, null);
    }
}



