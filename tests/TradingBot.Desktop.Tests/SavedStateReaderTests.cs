using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class SavedStateReaderTests
{
    [Fact]
    public void CandleProjectionRejectsFutureUnavailableForeignAndCorrectedInputs()
    {
        DesktopSelection selection = DesktopFixtures.Selection();
        DateTimeOffset end = DesktopFixtures.Origin.AddHours(1);
        NativeBarInputLedgerReceipt accepted = Receipt(1, "kept", end, end);
        NativeBarInputLedgerReceipt[] receipts = [accepted,
            Receipt(2, "future-close", end.AddMinutes(30), end),
            Receipt(3, "future-availability", end, end.AddMinutes(1)),
            Receipt(4, "foreign-timeframe", end, end, timeframe: "1h"),
            Receipt(5, "corrected", end, end, NativeBarInputReceiptStatus.Correction),
            Receipt(6, "future-sequence", end, end)];
        var native = new NativeBarInputLedgerSnapshot(new(6, null, null), receipts);
        var result = NativeClosedIndicatorHistory.Read(native, selection.StreamId, selection.Symbol, selection.Timeframe,
            new(new(end), 5), TestContext.Current.CancellationToken);
        ScreenerBar candle = Assert.Single(result.Bars);
        Assert.Equal("kept", candle.Bar.EventId);
        Assert.Equal(101.25m, candle.Close.Value);
        Assert.Equal(end, candle.CloseTime.Value);
        Assert.Equal(end, result.LastWebSocketObservation);
    }

    [Fact]
    public void SavedIndicatorsRemainExactAndUnavailablePrefixesStayUnknown()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        UtcTimestamp available = new(frame.Candles[^1].AvailableAt);
        BoberResearchPoint saved = new("frozen-feature-version", frame.Candles[^2].EventId, available, 19, false,
            1m, 7.125m, 8.5m, null, null, .838m, .125m, null, null, null, null,
            new(100m, 90m, 110m, ResearchChannelDirection.Bullish), null, null);
        BoberResearchPoint future = saved with { SourceEventId = frame.Candles[^1].EventId, AvailableAt = new(available.Value.AddSeconds(1)) };
        BoberResearchPoint futureSequence = saved with { SourceEventId = frame.Candles[^3].EventId, StableSequence = 99 };
        SignalJournalDiagnostic[] diagnostics = new[] { saved, future, futureSequence }.Select((point, i) =>
            SignalJournalDiagnostic.Create(frame.Selection.StreamId, "diag:" + i, new string('c', 64), "experimental-market-state", boberFeatures: point)).ToArray();
        SignalJournalSnapshot snapshot = frame.Snapshot with { Diagnostics = new(diagnostics) };
        SavedOverlayPoint[] result = SavedStateReader.ReadOverlays(snapshot, frame.Candles, new(available, 20));
        Assert.Null(result[0].Features);
        Assert.Null(result[^1].Features);
        Assert.Null(result[^3].Features);
        Assert.Same(saved, result[^2].Features);
        Assert.Equal(7.125m, result[^2].Features!.Atr8);
        Assert.Equal(8.5m, result[^2].Features!.Mtr8);
    }

    [Fact]
    public async Task MissingJournalDoesNotCreateRuntimeState()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-desktop-missing-" + Guid.NewGuid().ToString("N"));
        using SavedStateReader reader = new(root);
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.ReadAsync(DesktopFixtures.Selection(), TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ReadingAnEmptyJournalDoesNotInitializeNativeStateOrModifyDatabase()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-desktop-readonly-" + Guid.NewGuid().ToString("N"));
        string directory = DesktopPaths.StateDirectory(root, DesktopScope.Experiment);
        Directory.CreateDirectory(directory);
        string database = Path.Combine(directory, "signal-journal.sqlite");
        try
        {
            using (SqliteSignalJournalStore.Open(database)) { }
            byte[] before = SHA256.HashData(await File.ReadAllBytesAsync(database, TestContext.Current.CancellationToken));
            using SavedStateReader reader = new(root);
            await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(DesktopFixtures.Selection(), TestContext.Current.CancellationToken));
            Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(database, TestContext.Current.CancellationToken)));
            Assert.False(File.Exists(Path.Combine(directory, "native-bars.sqlite")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static NativeBarInputLedgerReceipt Receipt(long sequence, string id, DateTimeOffset closed,
        DateTimeOffset available, NativeBarInputReceiptStatus status = NativeBarInputReceiptStatus.Accepted, string timeframe = "30m")
    {
        string payload = JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            symbol = "BTCUSDT",
            kline = new
            {
                openTimeMilliseconds = closed.AddMinutes(-30).ToUnixTimeMilliseconds(),
                closeTimeMilliseconds = closed.ToUnixTimeMilliseconds() - 1,
                open = 100m,
                high = 105m,
                low = 95m,
                close = 101.25m,
                volume = 250m,
                quoteAssetVolume = 25000m,
                timeframe,
                isClosed = true
            },
            sourceMetadata = new { kind = "webSocket", availabilityTime = new { value = available } }
        });
        return new(sequence, id, new string('d', 64), status, payload, null, null, null, null);
    }
}
