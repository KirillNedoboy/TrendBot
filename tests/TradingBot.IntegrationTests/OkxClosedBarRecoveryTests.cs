using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Fact]
    public async Task OkxClosedBarRecoveryRunsWithoutAnyWebSocketInput()
    {
        using CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        shutdown.CancelAfter(TimeSpan.FromSeconds(5));
        TaskCompletionSource scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task repair = OkxClosedBarRecovery.RunAsync(TimeProvider.System, TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(30), _ =>
            {
                scheduled.TrySetResult();
                return Task.CompletedTask;
            }, shutdown.Token);

        await scheduled.Task.WaitAsync(shutdown.Token);
        await shutdown.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repair);
    }

    [Fact]
    public async Task OkxClosedBarRecoveryPausesAtGapThenFillsWithoutNewSignalsOrDelivery()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using TemporaryLedger input = new();
        using TemporaryLedger output = new();
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(input.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(output.Path);
        RecoveryClock clock = new(HistoryStart.AddHours(145).AddSeconds(1));
        using var handler = new ScheduledRecoveryHandler();
        using HttpClient http = new(handler);
        OkxPublicRestClient source = new(http, new Uri("https://fixture.test"), clock);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            setupTimeframe: "1h", contextTimeframe: "4h");
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupAsync(source,
            "BTCUSDT", profile, ledger, clock, token);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile, CreateScenarioPolicies(),
            feed, ledger, journal, null, null, null, new DonchianFlowSignalPolicy(0.000001m, 13, 89),
            experimentalExitSetVersion: SignalOnlyExitScenarioProjector.Version, chartDirectory: output.Path + ".charts");
        const string symbol = "BTCUSDT";
        string id = SignalOnlyStreamId.For(symbol, "1h");
        NativeBarInputLedgerSnapshot initial = ledger.Read(id);
        int warmupRequests = handler.Requests;
        DateTimeOffset gapOpen = HistoryStart.AddHours(145);
        clock.Now = gapOpen.AddHours(1).AddSeconds(2);
        await consumer.BackfillAsync(scheduledOkx: true, token);
        Assert.Equal(warmupRequests, handler.Requests); // Short grace prevents racing normal close.
        handler.AllowLateRows = true;
        clock.Now = gapOpen.AddHours(2).AddSeconds(20);
        await consumer.BackfillAsync(scheduledOkx: true, token);
        Assert.Equal(initial.Checkpoint, ledger.ReadCheckpoint(id));
        Assert.InRange(handler.Requests - warmupRequests, 1, 2);
        Assert.False(feed.HasCompleteHistoryNow());

        handler.AllowGap = true;
        await consumer.BackfillAsync(scheduledOkx: true, token);
        Assert.True(feed.HasCompleteHistoryNow());
        NativeBarInputLedgerSnapshot after = ledger.Read(id);
        Assert.Equal(initial.Receipts, after.Receipts.Take(initial.Receipts.Count));
        var recovered = after.Receipts.Where(r => r.IntakeSequence > initial.Checkpoint.LastIntakeSequence).ToArray();
        Assert.Equal(2, recovered.Length);
        Assert.All(recovered, receipt =>
        {
            Assert.Equal(NativeBarInputReceiptStatus.Accepted, receipt.Status);
            Assert.Null(receipt.TriggerEventTime);
            using JsonDocument payload = JsonDocument.Parse(receipt.PayloadJson);
            Assert.Equal("okx-usdt-swap-rest:BTCUSDT:1h",
                payload.RootElement.GetProperty("sourceMetadata").GetProperty("sourceId").GetString());
            NativePublicKlineFeedReplay replay = feed.ReplayHistoricalReceipt(receipt);
            Assert.Equal(BinanceKlineSourceKind.Rest, replay.SourceKind);
            Assert.Equal(clock.Now, replay.AvailabilityTime!.Value);
        });
        Assert.Empty(journal.Read(id).Signals);
        Assert.Empty(journal.Read(id).Outbox);
        int completeRequests = handler.Requests;
        await consumer.BackfillAsync(scheduledOkx: true, token);
        Assert.Equal(after.Checkpoint, ledger.ReadCheckpoint(id));
        Assert.Equal(completeRequests, handler.Requests);
    }

    [Theory]
    [InlineData(403, true)]
    [InlineData(451, true)]
    [InlineData(429, false)]
    [InlineData(503, false)]
    public async Task OkxClosedBarRecoveryHonorsHttpPolicyAndNeverFallsBack(int status, bool blocked)
    {
        DateTimeOffset now = HistoryStart.AddHours(5);
        RecoveryClock clock = new(now);
        using var handler = new ScheduledStatusHandler((HttpStatusCode)status);
        using HttpClient http = new(handler);
        OkxPublicRestClient source = new(http, new Uri("https://fixture.test"), clock);
        OkxScheduledRestException failure = await Assert.ThrowsAsync<OkxScheduledRestException>(() =>
            source.GetScheduledClosedKlinesAsync("BTCUSDT", "1h", 32, HistoryStart, now,
                TestContext.Current.CancellationToken));

        Assert.Equal((HttpStatusCode)status, failure.Status);
        Assert.Equal(TimeSpan.FromSeconds(92), failure.RetryAfter);
        Assert.Equal((blocked, blocked ? DateTimeOffset.MaxValue : now.AddSeconds(92)),
            OkxClosedBarRecovery.HandleHttpFailure(failure, now));
        Assert.Equal(1, handler.Requests);
    }

    private sealed class ScheduledStatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            HttpResponseMessage response = new(status);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(92));
            return Task.FromResult(response);
        }
    }

    private sealed class ScheduledRecoveryHandler : HttpMessageHandler
    {
        public bool AllowLateRows { get; set; }
        public bool AllowGap { get; set; }
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            string query = request.RequestUri!.Query;
            int hours = query.Contains("&bar=4H&", StringComparison.Ordinal) ? 4 : 1;
            string after = query.Split('&').Single(part => part.StartsWith("after=", StringComparison.Ordinal));
            long before = long.Parse(after[6..], CultureInfo.InvariantCulture);
            int limit = int.Parse(query.Split('&').Single(part => part.StartsWith("limit=", StringComparison.Ordinal))[6..],
                CultureInfo.InvariantCulture);
            string[][] rows = Enumerable.Range(0, hours == 1 ? 147 : 36)
                .Where(i => hours == 4 || i < 145 || (i == 145 ? AllowGap : AllowLateRows))
                .Select(i => (Index: i, Open: HistoryStart.AddHours(i * hours).ToUnixTimeMilliseconds()))
                .Where(item => item.Open < before).OrderByDescending(item => item.Open).Take(limit)
                .Select(item => new[] { item.Open.ToString(CultureInfo.InvariantCulture), "100",
                    item.Index == 145 ? "108" : "102", "98", "101", "10", "10", "1010", "1" }).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { code = "0", msg = "", data = rows })
            });
        }
    }
}
