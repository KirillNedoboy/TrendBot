using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class ConfirmedBreakoutObserverTests
{
    [Theory]
    [InlineData(-1, "Live", 0, false, true)]
    [InlineData(0, "Recovery", 0, false, true)]
    [InlineData(3, "Recovery", 0, false, true)]
    [InlineData(4, "Recovery", 0, false, true)]
    [InlineData(-1, "Live", -750, true, true)]
    [InlineData(-1, "Recovery", -750, false, true)]
    [InlineData(-1, "Recovery", -750, true, false)]
    [InlineData(-1, "Recovery", -1500, true, true)]
    [InlineData(3, "Recovery", -750, true, true)]
    public async Task DesktopRequiresAtCloseWebSocketEvidenceToClassifyFreshSignals(int recoveredHour, string origin,
        int earlyMilliseconds, bool triggerProven, bool canonicalSource)
    {
        const int hours = 365 * 4;
        const string symbol = "ETHUSDT";
        DateTimeOffset close = First.AddHours(hours);
        DateTimeOffset observed = close.AddSeconds(5);
        using var db = Prepare();
        bool olderGap = recoveredHour == 4;
        int initialHours = olderGap ? hours - 5 : hours - 1;
        for (int i = 0; i < initialHours; i++)
            AddProvenanceHour(db, symbol, i, i < hours - 4 || i == hours - 4 + recoveredHour);
        await ObserveAt(new Clock(First.AddHours(initialHours).AddSeconds(5)));
        Assert.Empty(ReadSeries().Signals);

        if (olderGap)
        {
            // The latest four hourly candles are all WS, but unavailable as a contiguous
            // history at that close until an earlier REST receipt arrives after them.
            for (int i = hours - 4; i < hours; i++)
                AddProvenanceHour(db, symbol, i, false, sequenceOverride: i);
            AddProvenanceHour(db, symbol, hours - 5, true, sequenceOverride: hours,
                availableAt: close.AddSeconds(3));
        }
        else
        {
            AddProvenanceHour(db, symbol, hours - 1, recoveredHour == 3,
                earlyMilliseconds: earlyMilliseconds, triggerProven: triggerProven, canonicalSource: canonicalSource);
        }
        await ObserveAt(new TwoStepObserverClock(close.AddSeconds(-1), observed));
        var series = ReadSeries();
        Assert.True(series.State == "ready", series.Error ?? series.State);
        Assert.Equal(close, series.SourceCloseUtc);
        Assert.Equal(2, series.Signals.Count);
        Assert.Equal(2, series.Signals.Select(signal => signal.SignalId).Distinct().Count());
        foreach (var signal in series.Signals)
        {
            Assert.Equal(origin, signal.Origin);
            Assert.Equal(close, signal.DecisionUtc);
            Assert.Equal(earlyMilliseconds < 0 ? close : close.AddSeconds(olderGap ? 3 : 2), signal.AvailableUtc);
            Assert.Equal(observed, signal.ObservedUtc);
            Assert.Equal("Pending", signal.State);
        }

        // An identical WS re-delivery cannot change the canonical accepted receipt's provenance.
        if (recoveredHour == 3)
            AddProvenanceHour(db, symbol, hours - 1, false, duplicateSequence: hours + 1);
        await ObserveAt(new Clock(close.AddMinutes(2)));
        Assert.Equal(series.Signals.Select(s => s.SignalId), ReadSeries().Signals.Select(s => s.SignalId));
        Assert.All(ReadSeries().Signals, signal =>
        {
            Assert.Equal(origin, signal.Origin);
            Assert.Equal(observed, signal.ObservedUtc);
        });

        async Task ObserveAt(TimeProvider clock)
        {
            // Other instruments have no test fixture; the observer is degraded but ETH still commits.
            Assert.Equal(1, await ConfirmedBreakoutObserver.RunDesktopAsync(
                ["signal-only", "desktop-four-hour", "--observer", "once"], TextWriter.Null, TextWriter.Null,
                _root.FullName, clock, TestContext.Current.CancellationToken));
        }

        FourHourSeries ReadSeries()
        {
            var payload = File.ReadAllBytes(Path.Combine(_root.FullName, ConfirmedBreakoutObserver.DesktopDirectory, "journal.json"));
            var book = JsonSerializer.Deserialize<FourHourBook>(payload, LedgerJson)!;
            FourHourBookValidation.Validate(book);
            return Assert.Single(book.Streams, stream => stream.Symbol == symbol);
        }
    }

    private sealed class TwoStepObserverClock(DateTimeOffset start, DateTimeOffset observed) : TimeProvider
    {
        private int _reads;
        public override DateTimeOffset GetUtcNow() => ++_reads == 1 ? start : observed;
    }

    // Compact copy of the wholly synthetic two-strategy decision pattern; only receipt transport differs.
    private static void AddProvenanceHour(SqliteNativeBarInputLedger db, string symbol, int hour, bool rest,
        int? duplicateSequence = null, int? sequenceOverride = null, DateTimeOffset? availableAt = null,
        int earlyMilliseconds = 0, bool triggerProven = false, bool canonicalSource = true,
        (decimal Open, decimal High, decimal Low, decimal Close)? overridePrices = null)
    {
        DateTimeOffset begin = First.AddHours(hour), end = begin.AddHours(1);
        decimal price = Math.Min(100m, 80m + hour / 24);
        (decimal open, decimal high, decimal low, decimal close, decimal volume) = (hour / 4) switch
        {
            348 => (100m, 101m, 97m, 100m, 10m),
            360 => (100m, 105m, 99.5m, 102m, 10m),
            361 => (100m, 103m, 99.5m, 102m, 10m),
            362 or 363 => (102m, 103m, 101m, 102m, 10m),
            364 => (102m, 104.5m, 98m, 104m, 20m),
            _ => (price, price + 1m, hour == 264 ? 70m : price - 1m, price, 10m)
        };
        if (overridePrices is { } prices)
            (open, high, low, close) = prices;
        var kline = new BinanceKline(begin.ToUnixTimeMilliseconds(), open, high, low, close, volume,
            end.ToUnixTimeMilliseconds() - 1, close * volume, 1, 0m, 0m, "0", "1h", true);
        string stream = SignalOnlyStreamId.For(symbol, "1h");
        int sequence = duplicateSequence ?? sequenceOverride ?? hour + 1;
        UtcTimestamp available = new(availableAt ?? (earlyMilliseconds < 0 ? end.AddMilliseconds(earlyMilliseconds)
            : end.AddSeconds(duplicateSequence is null ? 2 : 4)));
        string sourceId = earlyMilliseconds < 0 && canonicalSource
            ? $"{BinanceSubscription.Kline(symbol, "1h").StreamName}:okx-business-{symbol}-1" : stream;
        var metadata = new BinanceKlineSourceMetadata(rest ? BinanceKlineSourceKind.Rest : BinanceKlineSourceKind.WebSocket,
            sourceId, rest ? null : kline.CloseTimeMilliseconds, available, available, sequence);
        var revision = BinanceKlineIngestionBoundary.Evaluate(symbol, kline, metadata);
        Assert.NotNull(revision.CoreBar);
        string payload = JsonSerializer.Serialize(new { formatVersion = 1, symbol, kline, sourceMetadata = metadata }, LedgerJson);
        Assert.True(db.Append(stream, new(sequence, revision.Identity.EventId, revision.RevisionHash,
            duplicateSequence is null ? NativeBarInputReceiptStatus.Accepted : NativeBarInputReceiptStatus.Duplicate,
            payload, null, null, triggerProven ? revision.Identity.EventId : null,
            triggerProven ? new UtcTimestamp(end) : null)));
    }
}
