using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Fact]
    public async Task SolOfflineCanaryCopiesASeedAndRepairsOnlyClosedContiguousHoursWithoutPublishing()
    {
        // This reproduces the time shape of the reported gap, not actual SOL prices or venue replies.
        const string symbol = "SOLUSDT";
        string stream = SignalOnlyStreamId.For(symbol, "1h");
        DateTimeOffset savedThrough = HistoryStart.AddDays(10).AddHours(18);
        DateTimeOffset expectedThrough = savedThrough.AddHours(4);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using TemporaryLedger seedInput = new();
        using TemporaryLedger seedJournal = new();
        using TemporaryLedger inputCopy = new();
        using TemporaryLedger journalCopy = new();
        RecoveryClock clock = new(savedThrough.AddSeconds(2));
        using var handler = new SolOfflineCandleHandler(savedThrough);
        using HttpClient http = new(handler);
        var source = new OkxPublicRestClient(http, new Uri("https://fixture.test"), clock);
        var profile = CreateProfile(96, 96, TimeSpan.FromHours(8), htfSlowPeriodBars: 21,
            channelCenterPeriodBars: 20, setupTimeframe: "1h", contextTimeframe: "4h",
            atrMode: PriceContextAtrMode.Rma, atrPeriodBars: 14);

        SignalOnlyInstrumentConsumer NewConsumer(NativePublicKlineFeed feed, SqliteNativeBarInputLedger input,
            SqliteSignalJournalStore journal) => new(symbol, profile, CreateScenarioPolicies(), feed,
                input, journal, null, null, null, new DonchianFlowSignalPolicy(0.000001m, 13, 89),
                experimentalExitSetVersion: SignalOnlyExitScenarioProjector.Version, chartDirectory: journalCopy.Path + ".charts");
        NativeBarInputLedgerSnapshot prefix;
        using (var originalInput = SqliteNativeBarInputLedger.Open(seedInput.Path))
        using (var originalJournal = SqliteSignalJournalStore.Open(seedJournal.Path))
        {
            var warm = await NativePublicKlineFeed.WarmupAsync(source, symbol, profile, originalInput, clock, cancellation);
            using var seeded = NewConsumer(warm, originalInput, originalJournal);
            await seeded.CaptureExperimentalMarketStateAsync(cancellation);
            prefix = originalInput.Read(stream);
            Assert.Equal(savedThrough, warm.SetupHistory[^1].CloseTime.Value);
            Assert.NotNull(originalJournal.Read(stream).Checkpoint);
            // The two seed databases have no running writer. Snapshot with SQLite's backup API,
            // not a copy of the main DB that could lose committed WAL pages.
            Backup(seedInput.Path, inputCopy.Path);
            Backup(seedJournal.Path, journalCopy.Path);
        }

        using var input = SqliteNativeBarInputLedger.Open(inputCopy.Path);
        using var journal = SqliteSignalJournalStore.Open(journalCopy.Path);
        var feed = NativePublicKlineFeed.RestoreFromLedger(source, symbol, profile, input, clock);
        Assert.Equal(prefix.Receipts.ToArray(), input.Read(stream).Receipts.ToArray());
        using (var consumer = NewConsumer(feed, input, journal))
        {
            int warmupRequests = handler.Requests;
            clock.Now = savedThrough.AddHours(1).AddSeconds(10);
            await consumer.BackfillAsync(scheduledOkx: true, cancellation);
            Assert.Equal(warmupRequests, handler.Requests);

            clock.Now = expectedThrough.AddSeconds(20);
            handler.Recovery = true;
            // 18:00–19:00 is closed. 19:00–20:00 is still unconfirmed in the mocked REST
            // response, despite later closed rows. Persist only the contiguous prefix.
            await consumer.BackfillAsync(scheduledOkx: true, cancellation);
            Assert.Equal([savedThrough.AddHours(1)], NewHourlyCloses(feed));
            Assert.False(feed.HasCompleteHistoryNow());

            handler.ConfirmPending = true;
            await consumer.BackfillAsync(scheduledOkx: true, cancellation);
            Assert.True(feed.HasCompleteHistoryNow());
            Assert.Equal(savedThrough.AddHours(2), feed.ContextHistory[^1].CloseTime.Value);
            Assert.Equal(Enumerable.Range(1, 4).Select(i => savedThrough.AddHours(i)), NewHourlyCloses(feed));
            var recovered = input.Read(stream).Receipts.Skip(prefix.Receipts.Count).ToArray();
            Assert.All(recovered, receipt =>
            {
                Assert.Equal(NativeBarInputReceiptStatus.Accepted, receipt.Status);
                Assert.Null(receipt.TriggerEventTime);
                var replay = feed.ReplayHistoricalReceipt(receipt);
                Assert.Equal(BinanceKlineSourceKind.Rest, replay.SourceKind);
                Assert.Equal(clock.Now, replay.AvailabilityTime!.Value);
            });
            Assert.Empty(journal.Read(stream).Signals);
            Assert.Empty(journal.Read(stream).Outbox);
        }

        var recoveredPrefix = input.Read(stream);
        Assert.Equal(prefix.Receipts.ToArray(), recoveredPrefix.Receipts.Take(prefix.Receipts.Count).ToArray());
        var checkpoint = journal.Read(stream).Checkpoint;
        int repairedRequests = handler.Requests;
        var restored = NativePublicKlineFeed.RestoreFromLedger(source, symbol, profile, input, clock);
        using var restarted = NewConsumer(restored, input, journal);
        await restarted.BackfillAsync(scheduledOkx: true, cancellation);
        Assert.Equal(repairedRequests, handler.Requests);
        Assert.Equal(recoveredPrefix.Receipts.ToArray(), input.Read(stream).Receipts.ToArray());
        Assert.Equal(checkpoint, journal.Read(stream).Checkpoint);
        Assert.Empty(journal.Read(stream).Signals);
        Assert.Empty(journal.Read(stream).Outbox);

        DateTimeOffset[] NewHourlyCloses(NativePublicKlineFeed view) => input.Read(stream).Receipts.Skip(prefix.Receipts.Count)
            .Select(view.ReplayHistoricalReceipt)
            .Where(r => r.Kline?.Timeframe == "1h")
            .Select(r => DateTimeOffset.FromUnixTimeMilliseconds(r.Kline!.CloseTimeMilliseconds + 1))
            .ToArray();

        static void Backup(string from, string to)
        {
            using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = from, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = to, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
            reader.Open();
            writer.Open();
            reader.BackupDatabase(writer);
        }
    }

    private sealed class SolOfflineCandleHandler(DateTimeOffset savedThrough) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool Recovery { get; set; }
        public bool ConfirmPending { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Uri uri = request.RequestUri!;
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("fixture.test", uri.Host);
            Assert.True(uri.AbsolutePath is "/api/v5/market/candles" or "/api/v5/market/history-candles");
            string query = uri.Query;
            Assert.StartsWith("?instId=SOL-USDT-SWAP&bar=", query, StringComparison.Ordinal);
            int hours = query.Contains("&bar=4H&", StringComparison.Ordinal) ? 4 : 1;
            Assert.Contains($"&bar={hours}H&", query, StringComparison.Ordinal);
            long after = Parse("after");
            int limit = checked((int)Parse("limit"));
            if (Recovery) Assert.InRange(limit, 1, 50);
            int count = (int)((savedThrough - HistoryStart).TotalHours + 5) / hours;
            string[][] rows = Enumerable.Range(0, count).Select(i => HistoryStart.AddHours(i * hours))
                .Where(open => open.ToUnixTimeMilliseconds() < after && (Recovery || open.AddHours(hours) <= savedThrough))
                .OrderByDescending(open => open).Take(limit)
                .Select(open => new[] { open.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                    "100", "102", "98", "101", "10", "10", "1010",
                    (hours == 1 && (open >= savedThrough.AddHours(4) || open == savedThrough.AddHours(1) && !ConfirmPending))
                        || open.AddHours(hours) > savedThrough.AddHours(4) ? "0" : "1" }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new { code = "0", msg = "", data = rows }) });

            long Parse(string key)
            {
                string value = query.Split('&').Single(part => part.StartsWith(key + "=", StringComparison.Ordinal));
                return long.Parse(value[(key.Length + 1)..], CultureInfo.InvariantCulture);
            }
        }
    }
}
