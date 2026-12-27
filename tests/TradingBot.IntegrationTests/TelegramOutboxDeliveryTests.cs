using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class TelegramOutboxDeliveryTests
{
    private const string StreamId = "binance-usdm-native-kline:BTCUSDT";
    private const string TestBotToken = "12345:SECRET_SENTINEL";
    private const string TestChatId = "-1001234567890";
    private static readonly DateTimeOffset DeliveryStart = At(15);

    [Fact]
    public void SignalStatisticsUsesOnlyBoundSavedRegimesAndPlans()
    {
        using TemporaryDatabase journalDatabase = new("statistics-quality");
        using TemporaryDatabase otherDatabase = new("statistics-other-quality");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture());
        using SqliteSignalJournalStore other = CreateJournal(otherDatabase.Path, new ScenarioFixture(family: SetupType.CenterRetest));
        string directory = Path.Combine(Path.GetTempPath(), "statistics-quality-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            SignalJournalSnapshot snapshot = journal.Read(StreamId);
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(snapshot.Signals), approved: false);
            string id = decision.Evidence.Baseline.Identity.SignalId;
            Dictionary<string, SignalQualityDecision> bound = new(StringComparer.Ordinal) { [id] = decision };
            SignalStatisticsRow row = Assert.Single(SignalStatisticsCommand.Project(snapshot, [], [], At(30), quality: bound));
            Assert.Equal(decision.Evidence.LocalRegime.Confirmed, row.Regime);
            Assert.Equal(decision.ContentHash, row.QualityEvidenceHash);
            Assert.Equal(decision.Evidence.Plan, row.SavedStructuralPlan);
            Assert.Null(row.ApiAcknowledgedAt);
            SignalStatisticsRequest request = new("signal-journal-statistics-v1", journalDatabase.Path, null,
                new([StreamId]), Path.Combine(directory, "outcomes"), UtcAt(30),
                QualityDecisionPaths: new([Path.Combine(directory, decision.DecisionId + ".json")]));
            string requestPath = Path.Combine(directory, "statistics-request.json");
            File.WriteAllText(requestPath, CoreJsonSerializer.Serialize(request));
            Assert.Equal(0, SignalStatisticsCommand.Run(["signal-only", "signal-statistics", "--request", requestPath,
                "--output", Path.Combine(directory, "report")], new StringWriter(), new StringWriter()));
            SignalStatisticsRow saved = Assert.Single(CoreJsonSerializer.Deserialize<SignalStatisticsRow[]>(
                File.ReadAllText(Path.Combine(directory, "report", "signals.json"))));
            Assert.Equal(decision.ContentHash, saved.QualityEvidenceHash);
            request = request with { QualityDecisionPaths = new([request.QualityDecisionPaths![0], request.QualityDecisionPaths[0]]) };
            File.WriteAllText(requestPath, CoreJsonSerializer.Serialize(request));
            Assert.Equal(2, SignalStatisticsCommand.Run(["signal-only", "signal-statistics", "--request", requestPath,
                "--output", Path.Combine(directory, "duplicate")], new StringWriter(), new StringWriter()));
            Assert.False(Directory.Exists(Path.Combine(directory, "duplicate")));
            Directory.CreateDirectory(Path.Combine(directory, "foreign"));
            SignalQualityDecision foreign = WriteQualityFixture(Path.Combine(directory, "foreign"), Assert.Single(other.Read(StreamId).Signals), approved: false);
            bound[id] = foreign;
            Assert.Throws<InvalidDataException>(() => SignalStatisticsCommand.Project(snapshot, [], [], At(30), quality: bound));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ReadOnlyStatisticsPreservesDeliveryAndNeverCountsContinuationAsPublication()
    {
        using TemporaryDatabase journalDatabase = new("statistics-journal");
        using TemporaryDatabase deliveryDatabase = new("statistics-delivery");
        ScenarioFixture fixture = new(closedReference: true);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture, includeContinuation: true);
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using (SqliteSignalOutboxDeliveryStore writer = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            SignalOutboxLease lease = Assert.IsType<SignalOutboxLease>(writer.ClaimNext(journal, StreamId, policy, DeliveryStart));
            Assert.True(writer.BeginAttempt(lease, policy, DeliveryStart));
            writer.RecordAcknowledgement(lease, policy, DeliveryStart.AddSeconds(1), "synthetic-receipt");
            Assert.Null(writer.ClaimNext(journal, StreamId, policy, DeliveryStart.AddSeconds(2)));
        }
        byte[] before = File.ReadAllBytes(deliveryDatabase.Path);
        ImmutableValueList<SignalOutboxDeliverySnapshot> delivery = SqliteSignalOutboxDeliveryStore.ReadReadOnly(deliveryDatabase.Path, StreamId);
        SignalJournalSnapshot snapshot = journal.Read(StreamId);
        SignalStatisticsRow published = Assert.Single(SignalStatisticsCommand.Project(snapshot, delivery, [], At(30)));
        Assert.Equal(DeliveryStart.AddSeconds(1), published.ApiAcknowledgedAt);
        Assert.Equal("Unresolved", published.OutcomeState);
        Assert.Null(published.ReferenceReturn);
        Assert.Equal(2, published.Changes.Count);
        Assert.Null(Assert.Single(SignalStatisticsCommand.Project(snapshot, delivery, [], DeliveryStart)).ApiAcknowledgedAt);
        SignalJournalSignal source = Assert.Single(snapshot.Signals);
        SignalOutcomePolicy outcomePolicy = new("synthetic-published-channel-v1", At(45), null, null, 110m, 90m);
        SignalOutcomeBar[] bars = [new(At(15), At(30), At(30), 100m, 120m, 80m, 100m),
            new(At(30), At(45), At(45), 100m, 104m, 95m, 102m)];
        SignalObservedOutcome console = SignalOutcomeObserver.Observe(source.Signal, source.Evidence,
            SignalObservationClock.ChannelPublished, "console", DeliveryStart.AddSeconds(1), outcomePolicy, bars, At(60));
        SignalObservedOutcome telegram = SignalOutcomeObserver.Observe(source.Signal, source.Evidence,
            SignalObservationClock.ChannelPublished, "telegram", DeliveryStart.AddSeconds(1), outcomePolicy, bars, At(60));
        Assert.Equal("Unresolved", Assert.Single(SignalStatisticsCommand.Project(snapshot, delivery, [console], At(60))).OutcomeState);
        SignalStatisticsRow correctChannel = Assert.Single(SignalStatisticsCommand.Project(snapshot, delivery, [console, telegram], At(60)));
        Assert.Equal(telegram.CanonicalHash, correctChannel.OutcomeHash);
        Assert.Equal(0.02m, correctChannel.ReferenceReturn);
        Assert.Equal(before, File.ReadAllBytes(deliveryDatabase.Path));
        Assert.False(File.Exists(deliveryDatabase.Path + ".missing"));
        Assert.Throws<FileNotFoundException>(() => SqliteSignalOutboxDeliveryStore.ReadReadOnly(deliveryDatabase.Path + ".missing", StreamId));
        Assert.False(File.Exists(deliveryDatabase.Path + ".missing"));
    }

    [Fact]
    public void CommittedOutboxClaimRecoversLeaseBeforeSendWithoutCountingAttempt()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        SignalOutboxLease firstLease;
        using (SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            firstLease = Assert.IsType<SignalOutboxLease>(delivery.ClaimNext(journal,
                StreamId, policy, DeliveryStart));
            Assert.Equal(Assert.Single(journal.Read(StreamId).Outbox).OutboxId,
                firstLease.Item.OutboxId);
            SignalOutboxDeliverySnapshot leased = Assert.Single(delivery.Read(StreamId));
            Assert.Equal(SignalOutboxDeliveryStatus.Leased, leased.Status);
            Assert.Equal(0, leased.AttemptsStarted);
            Assert.Empty(leased.Receipts);
        }

        DateTimeOffset recoveredAt = DeliveryStart.Add(policy.LeaseDuration);
        using SqliteSignalOutboxDeliveryStore reopened =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        SignalOutboxLease recovered = Assert.IsType<SignalOutboxLease>(
            reopened.ClaimNext(journal, StreamId, policy, recoveredAt));
        Assert.Equal(firstLease.Item.OutboxId, recovered.Item.OutboxId);
        Assert.Equal(1, recovered.NextAttemptNumber);
        Assert.True(reopened.BeginAttempt(recovered, policy, recoveredAt));
        SignalOutboxDeliverySnapshot sending = Assert.Single(reopened.Read(StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.Sending, sending.Status);
        Assert.Equal(1, sending.AttemptsStarted);
        Assert.Equal(SignalDeliveryStatus.Attempted,
            Assert.Single(sending.Receipts).Status);
    }

    [Fact]
    public void ExpiredSendingLeaseRecoversAsUnknownAndCannotBeClaimedAgain()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        using (SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            SignalOutboxLease lease = Assert.IsType<SignalOutboxLease>(
                delivery.ClaimNext(journal, StreamId, policy, DeliveryStart));
            Assert.True(delivery.BeginAttempt(lease, policy, DeliveryStart));
        }

        DateTimeOffset recoveredAt = DeliveryStart.Add(policy.LeaseDuration);
        using SqliteSignalOutboxDeliveryStore reopened =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        Assert.Null(reopened.ClaimNext(journal, StreamId, policy, recoveredAt));
        SignalOutboxDeliverySnapshot recovered = Assert.Single(reopened.Read(StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.UnknownDelivery, recovered.Status);
        Assert.Equal(1, recovered.AttemptsStarted);
        Assert.Equal(new[] { SignalDeliveryStatus.Attempted, SignalDeliveryStatus.Unknown },
            recovered.Receipts.Select(static receipt => receipt.Status));
        Assert.Null(recovered.ExternalReceiptId);
    }

    [Fact]
    public async Task TimeoutAfterApiAcceptanceIsUnknownAndStableIdIsVisibleWithoutSecrets()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        ScenarioFixture fixture = new();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            fixture);
        bool apiAccepted = false;
        string? postedText = null;
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!
                .ReadAsStringAsync(token));
            postedText = body.RootElement.GetProperty("text").GetString();
            apiAccepted = true;
            throw new HttpRequestException(TestBotToken);
        }));
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, policy,
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));

        SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
            await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));

        Assert.True(apiAccepted);
        Assert.Equal(SignalOutboxDeliveryStatus.UnknownDelivery, result.Status);
        Assert.Contains(fixture.FirstOutboxId, postedText, StringComparison.Ordinal);
        Assert.Equal(1, result.AttemptsStarted);
        Assert.DoesNotContain(TestBotToken, CoreJsonSerializer.Serialize(result),
            StringComparison.Ordinal);
        Assert.DoesNotContain("api.telegram.org", CoreJsonSerializer.Serialize(result),
            StringComparison.Ordinal);
        Assert.Null(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TelegramMessageContainsPersistedIndicativeLevels()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture(includeLevels: true));
        string? postedText = null;
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            postedText = body.RootElement.GetProperty("text").GetString();
            return JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":41}}");
        }));
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(),
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));
        SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
            await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, result.Status);
        Assert.Contains("Цена закрытия для ориентира (не цена исполнения): 100", postedText, StringComparison.Ordinal);
        Assert.Contains("Ориентировочный стоп-лосс: 97", postedText, StringComparison.Ordinal);
        Assert.Contains("Цель 1: 103; цель 2: 106", postedText, StringComparison.Ordinal);
        Assert.Contains("это не ордера", postedText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SetupType.BoundaryRejection, "Отбой от границы")]
    [InlineData(SetupType.CenterRetest, "Ретест центра канала")]
    [InlineData(SetupType.FailedBreakoutReclaim, "Возврат после ложного пробоя")]
    [InlineData(SetupType.BreakoutRetestContinuation, "Продолжение после пробоя и ретеста")]
    [InlineData(SetupType.FlowStochasticRecovery, "Восстановление потока по стохастику")]
    [InlineData(SetupType.FlowRsiRecovery, "Восстановление потока по RSI")]
    [InlineData(SetupType.FlowAtrRecovery, "Восстановление потока по ATR")]
    [InlineData(SetupType.VolatilityCompressionExpansion, "Расширение после сжатия волатильности")]
    public void TelegramMessageLocalizesEveryStrategy(SetupType family, string expected)
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        ScenarioFixture fixture = new(direction: Direction.Short, family: family);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        SignalOutboxLease lease = Assert.IsType<SignalOutboxLease>(
            delivery.ClaimNext(journal, StreamId, CreatePolicy(), DeliveryStart));

        string message = TelegramSignalMessageFormatter.Format(lease.Item, lease.Signal, lease.Evidence);

        Assert.Contains($"Стратегия: {expected}", message, StringComparison.Ordinal);
        Assert.Contains("Направление: шорт", message, StringComparison.Ordinal);
        Assert.Contains("подтверждено на закрытой свече", message, StringComparison.Ordinal);
        Assert.Contains("Статистическая проверка: неизвестно", message, StringComparison.Ordinal);
        Assert.Contains("Стоп-лосс и цели: недоступны", message, StringComparison.Ordinal);
        Assert.Contains(fixture.FirstOutboxId, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedApiResponseShapeIsDurablyUnknownAndRedacted()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        using HttpClient http = new(new DelegateHandler((_, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.OK, "\"MALFORMED_SENTINEL\""))));
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, policy,
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));

        SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
            await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));

        Assert.Equal(SignalOutboxDeliveryStatus.UnknownDelivery, result.Status);
        Assert.Equal(new[] { SignalDeliveryStatus.Attempted, SignalDeliveryStatus.Unknown },
            result.Receipts.Select(static receipt => receipt.Status));
        Assert.DoesNotContain("MALFORMED_SENTINEL",
            CoreJsonSerializer.Serialize(delivery.Read(StreamId)),
            StringComparison.Ordinal);
        Assert.Null(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IndependentJournalsDeliverToOneChatWithoutSharingReceipts()
    {
        using TemporaryDatabase journalFile1 = new("kit-journal-1");
        using TemporaryDatabase journalFile2 = new("kit-journal-2");
        using TemporaryDatabase journalFile3 = new("kit-journal-3");
        using TemporaryDatabase deliveryFile1 = new("kit-delivery-1");
        using TemporaryDatabase deliveryFile2 = new("kit-delivery-2");
        using TemporaryDatabase deliveryFile3 = new("kit-delivery-3");
        ScenarioFixture[] fixtures =
        [
            new("15m", closeMinute: 60),
            new("30m", closeMinute: 60),
            new("1h", closeMinute: 60)
        ];
        using SqliteSignalJournalStore journal1 = CreateJournal(journalFile1.Path, fixtures[0]);
        using SqliteSignalJournalStore journal2 = CreateJournal(journalFile2.Path, fixtures[1]);
        using SqliteSignalJournalStore journal3 = CreateJournal(journalFile3.Path, fixtures[2]);
        using SqliteSignalOutboxDeliveryStore delivery1 = SqliteSignalOutboxDeliveryStore.Open(deliveryFile1.Path);
        using SqliteSignalOutboxDeliveryStore delivery2 = SqliteSignalOutboxDeliveryStore.Open(deliveryFile2.Path);
        using SqliteSignalOutboxDeliveryStore delivery3 = SqliteSignalOutboxDeliveryStore.Open(deliveryFile3.Path);
        int calls = 0;
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(TestChatId, body.RootElement.GetProperty("chat_id").GetString());
            calls++;
            return JsonResponse(HttpStatusCode.OK,
                $"{{\"ok\":true,\"result\":{{\"message_id\":{calls}}}}}");
        }));
        MutableTimeProvider clock = new(At(61));
        TelegramOutboxDeliveryService[] senders =
        [
            new(journal1, delivery1, http, CreatePolicy(), TestBotToken, TestChatId, clock),
            new(journal2, delivery2, http, CreatePolicy(), TestBotToken, TestChatId, clock),
            new(journal3, delivery3, http, CreatePolicy(), TestBotToken, TestChatId, clock)
        ];

        for (int index = 0; index < senders.Length; index++)
        {
            SignalOutboxDeliverySnapshot sent = Assert.IsType<SignalOutboxDeliverySnapshot>(
                await senders[index].DispatchNextAsync(fixtures[index].StreamId, TestContext.Current.CancellationToken));
            Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, sent.Status);
            Assert.Null(await senders[index].DispatchNextAsync(fixtures[index].StreamId,
                TestContext.Current.CancellationToken));
        }
        Assert.Equal(3, calls);
        Assert.Single(delivery1.Read(fixtures[0].StreamId));
        Assert.Single(delivery2.Read(fixtures[1].StreamId));
        Assert.Single(delivery3.Read(fixtures[2].StreamId));
    }

    [Fact]
    public async Task ApiAcknowledgmentAndMessageIdSurviveDeliveryJournalReopen()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        using HttpClient http = new(new DelegateHandler((_, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.OK,
                "{\"ok\":true,\"result\":{\"message_id\":41}}"))));
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        string outboxId;
        using (SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            TelegramOutboxDeliveryService sender = new(journal, delivery, http,
                policy, TestBotToken, TestChatId,
                new MutableTimeProvider(DeliveryStart));
            SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
                await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
            outboxId = result.OutboxId;
            Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, result.Status);
            Assert.Equal("41", result.ExternalReceiptId);
            SignalDeliveryReceipt receipt = Assert.Single(result.Receipts,
                static item => item.Status == SignalDeliveryStatus.Acknowledged);
            Assert.Equal("41", receipt.ExternalReceiptId);
            Assert.Equal(SignalDeliveryChannel.Telegram, receipt.Channel);
        }

        using SqliteSignalOutboxDeliveryStore reopened =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        SignalOutboxDeliverySnapshot restored = Assert.Single(reopened.Read(StreamId));
        Assert.Equal(outboxId, restored.OutboxId);
        Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, restored.Status);
        Assert.Equal("41", restored.ExternalReceiptId);
        Assert.Equal(2, restored.Receipts.Count);
    }

    [Fact]
    public async Task ConcurrentInstrumentCommitsRemainAtomicAndIdempotent()
    {
        using TemporaryDatabase journalDatabase = new("concurrent-journal");
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path, 1);
        string[] symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT", "LINKUSDT",
            "AVAXUSDT", "ADAUSDT", "SUIUSDT", "HYPEUSDT", "DOGEUSDT", "1000PEPEUSDT"];
        string[] timeframes = ["5m", "15m", "30m", "1h"];
        ScenarioFixture[] fixtures = symbols.SelectMany(symbol => timeframes.Select(
            timeframe => new ScenarioFixture(timeframe, closeMinute: 60, symbol: symbol))).ToArray();
        using ManualResetEventSlim start = new(false);
        Task<bool>[] commits = Enumerable.Range(0, fixtures.Length * 2).Select(index => Task.Run(() =>
        {
            start.Wait(TestContext.Current.CancellationToken);
            return journal.Append(fixtures[index % fixtures.Length].FirstCommit);
        }, TestContext.Current.CancellationToken)).ToArray();
        start.Set();

        bool[] results = await Task.WhenAll(commits);

        Assert.Equal(fixtures.Length, results.Count(static committed => committed));
        foreach (ScenarioFixture fixture in fixtures)
        {
            SignalJournalSnapshot snapshot = journal.Read(fixture.StreamId);
            Assert.Single(snapshot.Signals);
            Assert.Single(snapshot.Outbox);
        }
    }

    [Fact]
    public async Task IdleQueueCheckDoesNotHideConflictingDeliveryIdentity()
    {
        using TemporaryDatabase journalDatabase = new("idle-conflict-journal");
        using TemporaryDatabase deliveryDatabase = new("idle-conflict-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture());
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        using HttpClient http = new(new DelegateHandler((_, _) => Task.FromResult(
            JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":41}}"))));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(),
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));
        Assert.NotNull(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.False(delivery.HasPotentialWork(journal, StreamId));
        using (Microsoft.Data.Sqlite.SqliteConnection connection = new($"Data Source={deliveryDatabase.Path};Pooling=False"))
        {
            connection.Open();
            using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE telegram_outbox_delivery SET payload_hash = $hash;";
            command.Parameters.AddWithValue("$hash", new string('a', 64));
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.True(delivery.HasPotentialWork(journal, StreamId));
        Assert.Throws<InvalidDataException>(() =>
            delivery.ClaimNext(journal, StreamId, CreatePolicy(), DeliveryStart));
    }

    [Fact]
    public async Task IdleQueueCheckFindsNewAndPendingWorkWithoutRepeatingAcknowledgedDelivery()
    {
        using TemporaryDatabase journalDatabase = new("idle-journal");
        using TemporaryDatabase deliveryDatabase = new("idle-delivery");
        ScenarioFixture fixture = new();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        int requests = 0;
        using HttpClient http = new(new DelegateHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":41}}"));
        }));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(),
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart.AddMinutes(1)));

        Assert.True(delivery.HasPotentialWork(journal, StreamId));
        Assert.NotNull(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.False(delivery.HasPotentialWork(journal, StreamId));
        Assert.True(journal.Append(fixture.ContinuationCommit()));
        Assert.True(delivery.HasPotentialWork(journal, StreamId));
        Assert.Null(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.False(delivery.HasPotentialWork(journal, StreamId));
        Assert.Equal(1, requests);
        SignalOutboxDeliverySnapshot suppressed = Assert.Single(delivery.Read(StreamId),
            item => item.Status == SignalOutboxDeliveryStatus.Suppressed);
        Assert.Equal(0, suppressed.AttemptsStarted);
        Assert.Contains(journal.Read(StreamId).ScenarioEvents,
            item => item.Kind == SignalScenarioEventKind.Continued);
        using SqliteSignalOutboxDeliveryStore reopened = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        Assert.False(reopened.HasPotentialWork(journal, StreamId));
        Assert.Null(reopened.ClaimNext(journal, StreamId, CreatePolicy(), DeliveryStart.AddMinutes(2)));
    }

    [Fact]
    public async Task ContinuousPumpDetectsCorruptedHistoryEvenWhenQueueIsIdle()
    {
        using TemporaryDatabase journalDatabase = new("idle-audit-journal");
        using TemporaryDatabase deliveryDatabase = new("idle-audit-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture());
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        int requests = 0;
        using HttpClient http = new(new DelegateHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":41}}"));
        }));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(),
            TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));
        Assert.NotNull(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        using (Microsoft.Data.Sqlite.SqliteConnection connection = new($"Data Source={journalDatabase.Path};Pooling=False"))
        {
            connection.Open();
            using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE signal_journal_inputs SET commit_json = commit_json || ' ';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        using StringWriter output = new();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SignalOnlyTelegramPump.RunAsync(sender, [[StreamId]], output,
                TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ContinuousPumpDeliversCommittedRowsOnceAndStopsOnCancellation()
    {
        using TemporaryDatabase journalDatabase = new("pump-journal");
        using TemporaryDatabase deliveryDatabase = new("pump-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture(), includeContinuation: true);
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        int calls = 0;
        using HttpClient http = new(new DelegateHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK,
                $"{{\"ok\":true,\"result\":{{\"message_id\":{calls}}}}}"));
        }));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http,
            CreatePolicy(), TestBotToken, TestChatId,
            new MutableTimeProvider(DeliveryStart.AddMinutes(1)));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using CompletionWriter output = new(1);

        Task pump = SignalOnlyTelegramPump.RunAsync(sender, [[StreamId]], output,
            TimeSpan.FromMilliseconds(10), stop.Token);
        await output.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump);

        Assert.Equal(1, calls);
        Assert.Single(delivery.Read(StreamId), item => item.Status == SignalOutboxDeliveryStatus.Acknowledged);
        SignalOutboxDeliverySnapshot suppressed = Assert.Single(delivery.Read(StreamId),
            item => item.Status == SignalOutboxDeliveryStatus.Suppressed);
        Assert.Equal(0, suppressed.AttemptsStarted);
        Assert.Empty(suppressed.Receipts);
        Assert.Contains(journal.Read(StreamId).ScenarioEvents,
            item => item.Kind == SignalScenarioEventKind.Continued);
        foreach (string line in output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using JsonDocument measurement = JsonDocument.Parse(line);
            Assert.Equal("Acknowledged", measurement.RootElement.GetProperty("status").GetString());
            Assert.True(measurement.RootElement.GetProperty("queueMilliseconds").GetDouble() >= 0);
            Assert.True(measurement.RootElement.GetProperty("apiMilliseconds").GetDouble() >= 0);
            Assert.True(measurement.RootElement.GetProperty("pollMilliseconds").GetDouble() >= 0);
        }
        Assert.DoesNotContain(TestBotToken, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TestChatId, output.ToString(), StringComparison.Ordinal);
        Assert.Null(await sender.DispatchNextAsync(StreamId,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinuousPumpDoesNotRetryAmbiguousDelivery()
    {
        using TemporaryDatabase journalDatabase = new("pump-unknown-journal");
        using TemporaryDatabase deliveryDatabase = new("pump-unknown-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        int calls = 0;
        using HttpClient http = new(new DelegateHandler((_, _) =>
        {
            calls++;
            throw new HttpRequestException("delivery is ambiguous");
        }));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http,
            CreatePolicy(), TestBotToken, TestChatId, new MutableTimeProvider(DeliveryStart));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using CompletionWriter output = new(1);

        Task pump = SignalOnlyTelegramPump.RunAsync(sender, [[StreamId]], output,
            TimeSpan.FromMilliseconds(10), stop.Token);
        await output.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump);

        Assert.Equal(1, calls);
        Assert.Equal(SignalOutboxDeliveryStatus.UnknownDelivery,
            Assert.Single(delivery.Read(StreamId)).Status);
        Assert.Contains("UnknownDelivery", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acknowledged")]
    [InlineData("unknown")]
    [InlineData("rate-limited")]
    public async Task CoClosedTimeframesShareMessageAndKeepIndependentDurableReceipts(string mode)
    {
        using TemporaryDatabase journalDatabase = new("group-journal");
        using TemporaryDatabase deliveryDatabase = new("group-delivery");
        ScenarioFixture fast = new(closeMinute: 30);
        ScenarioFixture slow = new("30m", closeMinute: 30);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fast);
        Assert.True(journal.Append(slow.FirstCommit));
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        int calls = 0;
        string? text = null;
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            calls++;
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            text = body.RootElement.GetProperty("text").GetString();
            if (mode == "unknown")
            {
                throw new HttpRequestException("ambiguous delivery");
            }
            if (mode == "rate-limited" && calls == 1)
            {
                return JsonResponse(HttpStatusCode.TooManyRequests,
                    "{\"ok\":false,\"error_code\":429,\"parameters\":{\"retry_after\":120}}");
            }
            return JsonResponse(HttpStatusCode.OK,
                "{\"ok\":true,\"result\":{\"message_id\":41}}");
        }));
        MutableTimeProvider clock = new(At(30).AddSeconds(6));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http,
            CreatePolicy(), TestBotToken, TestChatId, clock);
        string[] streams = [StreamId, slow.StreamId];

        IReadOnlyList<SignalOutboxDeliverySnapshot> results = await sender.DispatchTimeframesAsync(
            streams, TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.Equal(1, calls);
        Assert.Equal(2, results.Count);
        Assert.Contains("Таймфрейм: 15 минут", text, StringComparison.Ordinal);
        Assert.Contains("Таймфрейм: 30 минут", text, StringComparison.Ordinal);
        Assert.Contains(fast.FirstOutboxId, text, StringComparison.Ordinal);
        Assert.Contains(slow.FirstOutboxId, text, StringComparison.Ordinal);
        SignalOutboxDeliveryStatus expected = mode switch
        {
            "unknown" => SignalOutboxDeliveryStatus.UnknownDelivery,
            "rate-limited" => SignalOutboxDeliveryStatus.Pending,
            _ => SignalOutboxDeliveryStatus.Acknowledged
        };
        Assert.All(results, item => Assert.Equal(expected, item.Status));
        if (mode == "acknowledged")
        {
            Assert.All(results, item => Assert.Equal("41", item.ExternalReceiptId));
        }
        if (mode == "rate-limited")
        {
            Assert.All(results, item => Assert.Equal(clock.Now.AddSeconds(120), item.NextAttemptAt));
            Assert.Empty(await sender.DispatchTimeframesAsync(streams, TimeSpan.Zero,
                TestContext.Current.CancellationToken));
            clock.Now = clock.Now.AddSeconds(120);
            IReadOnlyList<SignalOutboxDeliverySnapshot> retried = await sender.DispatchTimeframesAsync(
                streams, TimeSpan.Zero, TestContext.Current.CancellationToken);
            Assert.Equal(2, calls);
            Assert.All(retried, item => Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, item.Status));
        }
        else
        {
            Assert.Empty(await sender.DispatchTimeframesAsync(streams, TimeSpan.Zero,
                TestContext.Current.CancellationToken));
            Assert.Equal(1, calls);
        }
        using SqliteSignalOutboxDeliveryStore reopened =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        Assert.Equal(mode == "rate-limited" ? SignalOutboxDeliveryStatus.Acknowledged : expected,
            Assert.Single(reopened.Read(StreamId)).Status);
        Assert.Equal(mode == "rate-limited" ? SignalOutboxDeliveryStatus.Acknowledged : expected,
            Assert.Single(reopened.Read(slow.StreamId)).Status);
    }

    [Fact]
    public async Task OppositeDirectionsAtSameCloseRemainSeparateMessages()
    {
        using TemporaryDatabase journalDatabase = new("direction-journal");
        using TemporaryDatabase deliveryDatabase = new("direction-delivery");
        ScenarioFixture first = new(closeMinute: 30);
        ScenarioFixture opposite = new("30m", Direction.Short, 30);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, first);
        Assert.True(journal.Append(opposite.FirstCommit));
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        List<string> messages = [];
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            messages.Add(body.RootElement.GetProperty("text").GetString()!);
            return JsonResponse(HttpStatusCode.OK,
                $"{{\"ok\":true,\"result\":{{\"message_id\":{messages.Count}}}}}");
        }));
        TelegramOutboxDeliveryService sender = new(journal, delivery, http,
            CreatePolicy(), TestBotToken, TestChatId, new MutableTimeProvider(At(30).AddSeconds(6)));

        IReadOnlyList<SignalOutboxDeliverySnapshot> results = await sender.DispatchTimeframesAsync(
            [StreamId, opposite.StreamId], TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.Equal(2, messages.Count);
        Assert.Equal(2, results.Count);
        Assert.All(results, item => Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, item.Status));
        Assert.Contains("Направление: лонг", messages[0], StringComparison.Ordinal);
        Assert.Contains("Направление: шорт", messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetryAfterBlocksAllRowsUntilItsExactTimeThenRetriesSameStableId()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        ScenarioFixture fixture = new();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            fixture, includeContinuation: true);
        int requestCount = 0;
        string? firstText = null;
        using HttpClient http = new(new DelegateHandler(async (request, token) =>
        {
            requestCount++;
            using JsonDocument body = JsonDocument.Parse(await request.Content!
                .ReadAsStringAsync(token));
            firstText ??= body.RootElement.GetProperty("text").GetString();
            return requestCount == 1
                ? JsonResponse(HttpStatusCode.TooManyRequests,
                    "{\"ok\":false,\"error_code\":429,\"parameters\":{\"retry_after\":120},\"description\":\"redact-me\"}")
                : JsonResponse(HttpStatusCode.OK,
                    "{\"ok\":true,\"result\":{\"message_id\":42}}");
        }));
        SignalOutboxDeliveryPolicy policy = CreatePolicy(maxAge: TimeSpan.FromHours(1));
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        MutableTimeProvider clock = new(DeliveryStart);
        TelegramOutboxDeliveryService sender = new(journal, delivery, http,
            policy, TestBotToken, TestChatId, clock);

        SignalOutboxDeliverySnapshot limited = Assert.IsType<SignalOutboxDeliverySnapshot>(
            await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(SignalOutboxDeliveryStatus.Pending, limited.Status);
        Assert.Equal(DeliveryStart.AddSeconds(120), limited.NextAttemptAt);
        Assert.Equal(1, limited.AttemptsStarted);
        clock.Now = DeliveryStart.AddSeconds(119);
        Assert.Null(await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(1, requestCount);
        clock.Now = DeliveryStart.AddSeconds(120);
        SignalOutboxDeliverySnapshot acknowledged =
            Assert.IsType<SignalOutboxDeliverySnapshot>(
                await sender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(limited.OutboxId, acknowledged.OutboxId);
        Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, acknowledged.Status);
        Assert.Equal(2, acknowledged.AttemptsStarted);
        Assert.Contains(limited.OutboxId, firstText, StringComparison.Ordinal);
        Assert.DoesNotContain("redact-me", CoreJsonSerializer.Serialize(
            delivery.Read(StreamId)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PermanentFailureAndRetryExhaustionStopWithoutLoops()
    {
        using TemporaryDatabase permanentJournalPath = new("permanent-journal");
        using TemporaryDatabase permanentDeliveryPath = new("permanent-delivery");
        using SqliteSignalJournalStore permanentJournal = CreateJournal(
            permanentJournalPath.Path, new ScenarioFixture());
        int permanentCalls = 0;
        using HttpClient permanentHttp = new(new DelegateHandler((_, _) =>
        {
            permanentCalls++;
            return Task.FromResult(JsonResponse(HttpStatusCode.Forbidden,
                "{\"ok\":false,\"error_code\":403,\"description\":\"SECRET_SENTINEL\"}"));
        }));
        SignalOutboxDeliveryPolicy policy = CreatePolicy();
        using SqliteSignalOutboxDeliveryStore permanentDelivery =
            SqliteSignalOutboxDeliveryStore.Open(permanentDeliveryPath.Path);
        TelegramOutboxDeliveryService permanentSender = new(permanentJournal,
            permanentDelivery, permanentHttp, policy, TestBotToken, TestChatId,
            new MutableTimeProvider(DeliveryStart));
        SignalOutboxDeliverySnapshot permanent =
            Assert.IsType<SignalOutboxDeliverySnapshot>(
                await permanentSender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(SignalOutboxDeliveryStatus.PermanentFailure, permanent.Status);
        Assert.Null(await permanentSender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(1, permanentCalls);
        Assert.DoesNotContain(TestBotToken,
            CoreJsonSerializer.Serialize(permanentDelivery.Read(StreamId)),
            StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_SENTINEL",
            CoreJsonSerializer.Serialize(permanentDelivery.Read(StreamId)),
            StringComparison.Ordinal);

        using TemporaryDatabase retryJournalPath = new("retry-journal");
        using TemporaryDatabase retryDeliveryPath = new("retry-delivery");
        using SqliteSignalJournalStore retryJournal = CreateJournal(retryJournalPath.Path,
            new ScenarioFixture());
        int retryCalls = 0;
        using HttpClient retryHttp = new(new DelegateHandler((_, _) =>
        {
            retryCalls++;
            return Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests,
                "{\"ok\":false,\"error_code\":429,\"parameters\":{\"retry_after\":1}}"));
        }));
        SignalOutboxDeliveryPolicy twoAttemptPolicy = CreatePolicy(maxAttempts: 2,
            maxAge: TimeSpan.FromHours(1));
        using SqliteSignalOutboxDeliveryStore retryDelivery =
            SqliteSignalOutboxDeliveryStore.Open(retryDeliveryPath.Path);
        MutableTimeProvider retryClock = new(DeliveryStart);
        TelegramOutboxDeliveryService retrySender = new(retryJournal, retryDelivery,
            retryHttp, twoAttemptPolicy, TestBotToken, TestChatId, retryClock);
        _ = await retrySender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken);
        retryClock.Now = DeliveryStart.AddSeconds(1);
        SignalOutboxDeliverySnapshot exhausted =
            Assert.IsType<SignalOutboxDeliverySnapshot>(
                await retrySender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(SignalOutboxDeliveryStatus.RetryExhausted, exhausted.Status);
        Assert.Equal(2, exhausted.AttemptsStarted);
        Assert.Null(await retrySender.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(2, retryCalls);
    }

    [Fact]
    public void ExpiredOutboxRowIsDurablyExpiredWithoutAnAttempt()
    {
        using TemporaryDatabase journalDatabase = new("journal");
        using TemporaryDatabase deliveryDatabase = new("delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture());
        SignalOutboxDeliveryPolicy policy = CreatePolicy(maxAge: TimeSpan.FromMinutes(10));
        using SqliteSignalOutboxDeliveryStore delivery =
            SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);

        Assert.Null(delivery.ClaimNext(journal, StreamId, policy,
            DeliveryStart.Add(policy.MaxAge)));

        SignalOutboxDeliverySnapshot expired = Assert.Single(delivery.Read(StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.Expired, expired.Status);
        Assert.Equal(0, expired.AttemptsStarted);
        Assert.Empty(expired.Receipts);
    }

    [Theory]
    [InlineData("5m", 5)]
    [InlineData("15m", 15)]
    [InlineData("30m", 30)]
    [InlineData("1h", 60)]
    public void UnsentAlertExpiresAtNextBarClose(string timeframe, int minutes)
    {
        using TemporaryDatabase journalDatabase = new("freshness-journal");
        using TemporaryDatabase deliveryDatabase = new("freshness-delivery");
        ScenarioFixture fixture = new(timeframe, closeMinute: 60);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        DateTimeOffset deadline = At(60).AddMinutes(minutes);

        Assert.Null(delivery.ClaimNext(journal, fixture.StreamId, CreatePolicy(), deadline));

        SignalOutboxDeliverySnapshot expired = Assert.Single(delivery.Read(fixture.StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.Expired, expired.Status);
        Assert.Equal(0, expired.AttemptsStarted);
        Assert.Equal(deadline, expired.ExpiresAt);
        Assert.Empty(expired.Receipts);
    }

    [Fact]
    public void LeaseCannotBeginSendingAtFreshnessDeadline()
    {
        using TemporaryDatabase journalDatabase = new("freshness-lease-journal");
        using TemporaryDatabase deliveryDatabase = new("freshness-lease-delivery");
        ScenarioFixture fixture = new("5m", closeMinute: 60);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        DateTimeOffset deadline = At(65);
        SignalOutboxLease lease = Assert.IsType<SignalOutboxLease>(
            delivery.ClaimNext(journal, fixture.StreamId, CreatePolicy(), deadline.AddSeconds(-1)));

        Assert.False(delivery.BeginAttempt(lease, CreatePolicy(), deadline));
        SignalOutboxDeliverySnapshot expired = Assert.Single(delivery.Read(fixture.StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.Expired, expired.Status);
        Assert.Equal(0, expired.AttemptsStarted);
    }

    [Fact]
    public void ExistingPendingAlertUsesNewFreshnessDeadlineAfterReopen()
    {
        using TemporaryDatabase journalDatabase = new("freshness-existing-journal");
        using TemporaryDatabase deliveryDatabase = new("freshness-existing-delivery");
        ScenarioFixture fixture = new("5m", closeMinute: 60);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using (SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            Assert.NotNull(delivery.ClaimNext(journal, fixture.StreamId, CreatePolicy(), At(60)));
        }
        using (Microsoft.Data.Sqlite.SqliteConnection connection = new($"Data Source={deliveryDatabase.Path};Pooling=False"))
        {
            connection.Open();
            using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                UPDATE telegram_outbox_delivery
                SET status = 'Pending', expires_at_ticks = $old_expiry,
                    lease_token = NULL, lease_until_ticks = NULL;
                """;
            command.Parameters.AddWithValue("$old_expiry", At(60).AddHours(24).UtcDateTime.Ticks);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        using SqliteSignalOutboxDeliveryStore reopened = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);

        Assert.Null(reopened.ClaimNext(journal, fixture.StreamId, CreatePolicy(), At(65)));
        SignalOutboxDeliverySnapshot expired = Assert.Single(reopened.Read(fixture.StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.Expired, expired.Status);
        Assert.Equal(At(65), expired.ExpiresAt);
        Assert.Equal(0, expired.AttemptsStarted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualityDocumentUsesCoreChartAndNeverResendsAfterAcknowledgementOrLostResponse(bool loseResponse)
    {
        using TemporaryDatabase journalDatabase = new("quality-journal");
        using TemporaryDatabase deliveryDatabase = new("quality-delivery");
        ScenarioFixture fixture = new(closedReference: true);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture, includeContinuation: true);
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        string directory = deliveryDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals));
            Assert.Equal((TradePlanState.Ready, TradePlanState.Ready, string.Empty),
                (decision.Evidence.State, decision.Evidence.Plan.State, string.Join(",", decision.Evidence.Plan.Reasons)));
            SignalQualityArtifactIndex artifacts = new(directory, decision.Evidence.Variant.Version);
            int requests = 0;
            using HttpClient http = new(new DelegateHandler(async (request, cancellation) =>
            {
                requests++;
                Assert.Equal("sendDocument", request.RequestUri!.Segments[^1]);
                MultipartFormDataContent content = Assert.IsType<MultipartFormDataContent>(request.Content);
                string caption = await Assert.Single(content, part => part.Headers.ContentDisposition!.Name!.Trim('"') == "caption")
                    .ReadAsStringAsync(cancellation);
                Assert.InRange(caption.Length, 1, 1024);
                byte[] svg = await Assert.Single(content, part => part.Headers.ContentDisposition!.Name!.Trim('"') == "document")
                    .ReadAsByteArrayAsync(cancellation);
                System.Xml.Linq.XDocument chart = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(svg));
                Assert.Equal(decision.Evidence.Plan.StopLoss!.Value, decimal.Parse(
                    Assert.Single(chart.Descendants(), element => (string?)element.Attribute("data-type") == "Stop Loss").Attribute("data-price")!.Value,
                    System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(decision.Evidence.Plan.TakeProfit!.Value, decimal.Parse(
                    Assert.Single(chart.Descendants(), element => (string?)element.Attribute("data-type") == "Take Profit").Attribute("data-price")!.Value,
                    System.Globalization.CultureInfo.InvariantCulture));
                Assert.Contains(chart.Descendants(), element => element.Name.LocalName == "text"
                    && element.Value.StartsWith("Setup detection: UNKNOWN", StringComparison.Ordinal));
                System.Xml.Linq.XElement anchorMarker = Assert.Single(chart.Descendants(),
                    element => (string?)element.Attribute("data-type") == "anchor available");
                Assert.Equal(decision.Evidence.Local.Timeline.Frames[^1].Bar.ClosedValueAvailableAt.Value,
                    DateTimeOffset.Parse(anchorMarker.Attribute("data-available-at")!.Value, System.Globalization.CultureInfo.InvariantCulture));
                if (loseResponse) throw new HttpRequestException("fixture lost response");
                return JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":123}}");
            }));
            MutableTimeProvider clock = new(At(16));
            TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(), TestBotToken, TestChatId, clock);
            SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
                await sender.DispatchQualityNextAsync(StreamId, artifacts, TestContext.Current.CancellationToken));
            Assert.Equal(loseResponse ? SignalOutboxDeliveryStatus.UnknownDelivery : SignalOutboxDeliveryStatus.Acknowledged, result.Status);
            Assert.Equal(1, result.AttemptsStarted);
            Assert.Single(Directory.GetFiles(Path.Combine(directory, ".delivery-bindings"), "*.json"));
            using SqliteSignalOutboxDeliveryStore reopened = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
            TelegramOutboxDeliveryService restarted = new(journal, reopened, http, CreatePolicy(), TestBotToken, TestChatId, clock);
            Assert.Null(await restarted.DispatchQualityNextAsync(StreamId, artifacts, TestContext.Current.CancellationToken));
            Assert.Equal(1, requests);
            Assert.Contains(reopened.Read(StreamId), row => row.Status == SignalOutboxDeliveryStatus.Suppressed && row.AttemptsStarted == 0);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task UnknownQualityPolicySuppressesWithoutAnHttpAttempt()
    {
        using TemporaryDatabase journalDatabase = new("quality-unknown-journal");
        using TemporaryDatabase deliveryDatabase = new("quality-unknown-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture(closedReference: true));
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        string directory = deliveryDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals), approved: false);
            Assert.Equal(TradePlanState.Unknown, decision.Evidence.State);
            SignalQualityArtifactIndex artifacts = new(directory, decision.Evidence.Variant.Version);
            using HttpClient http = new(new DelegateHandler((_, _) => throw new InvalidOperationException("Unexpected fixture HTTP")));
            TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(), TestBotToken, TestChatId, new MutableTimeProvider(At(16)));
            SignalOutboxDeliverySnapshot result = Assert.IsType<SignalOutboxDeliverySnapshot>(
                await sender.DispatchQualityNextAsync(StreamId, artifacts, TestContext.Current.CancellationToken));
            Assert.Equal(SignalOutboxDeliveryStatus.Suppressed, result.Status);
            Assert.Equal(0, result.AttemptsStarted);
            Assert.Empty(result.Receipts);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AlteredChartCannotReachTheSendingBoundary()
    {
        using TemporaryDatabase journalDatabase = new("quality-chart-journal");
        using TemporaryDatabase deliveryDatabase = new("quality-chart-delivery");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture(closedReference: true));
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        string directory = deliveryDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals));
            SignalQualityArtifactIndex artifacts = new(directory, decision.Evidence.Variant.Version);
            File.AppendAllText(Path.Combine(directory, decision.DecisionId + ".svg"), "changed");
            using HttpClient http = new(new DelegateHandler((_, _) => throw new InvalidOperationException("Unexpected fixture HTTP")));
            TelegramOutboxDeliveryService sender = new(journal, delivery, http, CreatePolicy(), TestBotToken, TestChatId, new MutableTimeProvider(At(16)));
            await Assert.ThrowsAsync<InvalidDataException>(() => sender.DispatchQualityNextAsync(StreamId, artifacts, TestContext.Current.CancellationToken));
            SignalOutboxDeliverySnapshot result = Assert.Single(delivery.Read(StreamId));
            Assert.Equal(SignalOutboxDeliveryStatus.Leased, result.Status);
            Assert.Equal(0, result.AttemptsStarted);
            Assert.Empty(result.Receipts);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LegacyAnchorReferenceCannotBeAdmittedAsTheConfirmedEntry()
    {
        using TemporaryDatabase journalDatabase = new("quality-legacy-reference");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture());
        string directory = journalDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals));
            Assert.Equal(TradePlanState.Unknown, decision.Evidence.State);
            Assert.Equal("entry-reference-does-not-match-current-closed-bar", decision.Evidence.ConfirmationReason);
            Assert.Equal(0, new SignalQualityArtifactIndex(directory, decision.Evidence.Variant.Version).ReadyCount);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BrokenSupportCannotSupplyALongInvalidationAnchor()
    {
        using TemporaryDatabase journalDatabase = new("quality-broken-support");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, new ScenarioFixture(closedReference: true));
        string directory = journalDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals), breakSupport: true);
            Assert.Equal(TradePlanState.Unknown, decision.Evidence.State);
            Assert.Contains("local-invalidation-unavailable", decision.Evidence.Plan.Reasons);
            Assert.Equal(0, new SignalQualityArtifactIndex(directory, decision.Evidence.Variant.Version).ReadyCount);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(SetupType.FlowAtrRecovery, false, false)]
    [InlineData(SetupType.FlowAtrRecovery, false, true)]
    [InlineData(SetupType.FlowAtrRecovery, true, false)]
    [InlineData(SetupType.FlowAtrRecovery, true, true)]
    [InlineData(SetupType.FlowStochasticRecovery, false, false)]
    [InlineData(SetupType.FlowStochasticRecovery, false, true)]
    [InlineData(SetupType.FlowStochasticRecovery, true, false)]
    [InlineData(SetupType.FlowStochasticRecovery, true, true)]
    [InlineData(SetupType.FlowRsiRecovery, false, false)]
    [InlineData(SetupType.FlowRsiRecovery, false, true)]
    [InlineData(SetupType.FlowRsiRecovery, true, false)]
    [InlineData(SetupType.FlowRsiRecovery, true, true)]
    public void FlowPullbackCannotUseAStaleSwingTrendAfterHtfStructureBreaks(SetupType family, bool shortDirection, bool brokenHtf)
    {
        using TemporaryDatabase journalDatabase = new("quality-flow-htf");
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path,
            new ScenarioFixture(direction: shortDirection ? Direction.Short : Direction.Long, family: family, closedReference: true));
        string directory = journalDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(StreamId).Signals),
                flowPullback: true, brokenHtf: brokenHtf);
            Assert.Equal(shortDirection ? StructuralDirection.Down : StructuralDirection.Up, decision.Evidence.Higher.Direction);
            Assert.Equal(TradePlanState.Ready, decision.Evidence.Plan.State);
            Assert.Equal(brokenHtf ? TradePlanState.Rejected : TradePlanState.Ready, decision.Evidence.State);
            if (brokenHtf) Assert.Equal("trend-pullback-requires-intact-matching-htf-structure", decision.Evidence.ConfirmationReason);
            SignalEntryGeometry geometry = Assert.IsType<SignalEntryGeometry>(decision.Evidence.EntryGeometry);
            Assert.Equal(0.9m, geometry.DirectionalCloseLocation);
            Assert.Equal(shortDirection ? "pre-bar-resistance" : "pre-bar-support", geometry.ReferenceKind);
            Assert.True(geometry.EntryDistanceAtr > 0m);
            Assert.True(geometry.InvalidationDistanceAtr > 0m);
            Assert.True(geometry.ObstacleDistanceAtr > 0m);
            SignalEntryGeometry missingAtr = SignalEntryGeometryEvaluator.Evaluate(decision.Evidence.Baseline,
                decision.Evidence.Local with { Atr = null, CandleRangeAtr = null }, decision.Evidence.Plan);
            Assert.Null(missingAtr.EntryDistanceAtr);
            Assert.Null(missingAtr.InvalidationDistanceAtr);
            Assert.Contains("setup-atr-unavailable", missingAtr.UnknownReasons);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DonchianEntryGeometryRetainsNegativeDistanceInsideChannelAndExcludesFutureLevels(bool shortDirection)
    {
        using TemporaryDatabase journalDatabase = new("quality-donchian-geometry");
        ScenarioFixture fixture = new(setupTimeframe: "30m", closeMinute: 30,
            direction: shortDirection ? Direction.Short : Direction.Long,
            family: SetupType.DonchianFlowBreakout, closedReference: true);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        string directory = journalDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision decision = WriteQualityFixture(directory, Assert.Single(journal.Read(fixture.StreamId).Signals));
            CausalEventCursor cut = decision.Evidence.Local.Timeline.Cursor;
            DonchianChannelEvidence channel = new(55, 99m, 101m, "lower", "upper", cut.AsOf, cut.MaxStableSequence, null);
            MarketStructureEvidence local = decision.Evidence.Local with { Atr = 2m, Donchian = new([channel]) };
            SignalEntryGeometry geometry = SignalEntryGeometryEvaluator.Evaluate(decision.Evidence.Baseline, local, decision.Evidence.Plan);
            Assert.Equal(-0.5m, geometry.EntryDistanceAtr);
            Assert.Equal(shortDirection ? 99m : 101m, geometry.ReferencePrice);
            MarketStructureEvidence future = local with
            {
                Donchian = new([channel with { AvailableAt = new UtcTimestamp(cut.AsOf.Value.AddSeconds(1)) }])
            };
            SignalEntryGeometry unavailable = SignalEntryGeometryEvaluator.Evaluate(decision.Evidence.Baseline, future, decision.Evidence.Plan);
            Assert.Null(unavailable.EntryDistanceAtr);
            Assert.Contains("family-reference-level-unavailable", unavailable.UnknownReasons);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuralPublicationDeduplicationSurvivesConcurrentFamiliesRecoveryAndUnknownDelivery(bool loseResponse)
    {
        using TemporaryDatabase firstDatabase = new("publication-first");
        using TemporaryDatabase duplicateDatabase = new("publication-duplicate");
        using TemporaryDatabase nextDatabase = new("publication-next-anchor");
        using TemporaryDatabase deliveryDatabase = new("publication-shared");
        using SqliteSignalJournalStore first = CreateJournal(firstDatabase.Path, new ScenarioFixture(closedReference: true));
        using SqliteSignalJournalStore duplicate = CreateJournal(duplicateDatabase.Path,
            new ScenarioFixture(family: SetupType.FlowAtrRecovery, closedReference: true));
        using SqliteSignalJournalStore next = CreateJournal(nextDatabase.Path,
            new ScenarioFixture(family: SetupType.FlowAtrRecovery, closeMinute: 30, closedReference: true));
        string firstDirectory = firstDatabase.Path + ".quality";
        string duplicateDirectory = duplicateDatabase.Path + ".quality";
        string nextDirectory = nextDatabase.Path + ".quality";
        try
        {
            SignalQualityDecision original = WriteQualityFixture(firstDirectory, Assert.Single(first.Read(StreamId).Signals));
            SignalQualityDecision repeated = WriteQualityFixture(duplicateDirectory, Assert.Single(duplicate.Read(StreamId).Signals));
            SignalQualityDecision later = WriteQualityFixture(nextDirectory, Assert.Single(next.Read(StreamId).Signals));
            Assert.Equal(SignalPublicationOpportunity.Create(original).OpportunityId, SignalPublicationOpportunity.Create(repeated).OpportunityId);
            Assert.NotEqual(SignalPublicationOpportunity.Create(original).OpportunityId, SignalPublicationOpportunity.Create(later).OpportunityId);
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using HttpClient http = new(new DelegateHandler(async (_, cancellation) =>
            {
                requests++;
                started.TrySetResult();
                await release.Task.WaitAsync(cancellation);
                if (loseResponse && requests == 1) throw new HttpRequestException("fixture lost response");
                return JsonResponse(HttpStatusCode.OK, "{\"ok\":true,\"result\":{\"message_id\":321}}");
            }));
            using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
            MutableTimeProvider clock = new(At(16));
            TelegramOutboxDeliveryService sender = new(first, delivery, http, CreatePolicy(), TestBotToken, TestChatId, clock);
            Task<SignalOutboxDeliverySnapshot?> pending = sender.DispatchQualityNextAsync(StreamId,
                new(firstDirectory, original.Evidence.Variant.Version), TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            using SqliteSignalOutboxDeliveryStore reopened = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
            TelegramOutboxDeliveryService competing = new(duplicate, reopened, http, CreatePolicy(), TestBotToken, TestChatId, clock);
            SignalOutboxDeliverySnapshot suppressed = Assert.IsType<SignalOutboxDeliverySnapshot>(await competing.DispatchQualityNextAsync(
                StreamId, new(duplicateDirectory, repeated.Evidence.Variant.Version), TestContext.Current.CancellationToken));
            Assert.Equal(SignalOutboxDeliveryStatus.Suppressed, suppressed.Status);
            Assert.Equal(0, suppressed.AttemptsStarted);
            release.TrySetResult();
            SignalOutboxDeliverySnapshot sent = Assert.IsType<SignalOutboxDeliverySnapshot>(await pending);
            Assert.Equal(loseResponse ? SignalOutboxDeliveryStatus.UnknownDelivery : SignalOutboxDeliveryStatus.Acknowledged, sent.Status);
            Assert.Equal(1, requests);
            Assert.Single(duplicate.Read(StreamId).Signals);
            clock.Now = At(31);
            TelegramOutboxDeliveryService nextSender = new(next, reopened, http, CreatePolicy(), TestBotToken, TestChatId, clock);
            SignalOutboxDeliverySnapshot newAnchor = Assert.IsType<SignalOutboxDeliverySnapshot>(await nextSender.DispatchQualityNextAsync(
                StreamId, new(nextDirectory, later.Evidence.Variant.Version), TestContext.Current.CancellationToken));
            Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, newAnchor.Status);
            Assert.Equal(2, requests);
        }
        finally
        {
            foreach (string directory in new[] { firstDirectory, duplicateDirectory, nextDirectory })
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DeliverySchemaMigrationRetainsAttemptsAndAmbiguousRecovery()
    {
        using TemporaryDatabase journalDatabase = new("publication-migration-source");
        using TemporaryDatabase deliveryDatabase = new("publication-migration");
        ScenarioFixture fixture = new();
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        using (SqliteSignalOutboxDeliveryStore initial = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            SignalOutboxLease lease = Assert.IsType<SignalOutboxLease>(initial.ClaimNext(journal, StreamId, CreatePolicy(), DeliveryStart));
            Assert.True(initial.BeginAttempt(lease, CreatePolicy(), DeliveryStart));
        }
        using (Microsoft.Data.Sqlite.SqliteConnection old = new($"Data Source={deliveryDatabase.Path};Pooling=False"))
        {
            old.Open();
            using Microsoft.Data.Sqlite.SqliteCommand command = old.CreateCommand();
            command.CommandText = "DROP TABLE telegram_publication_opportunities; PRAGMA user_version=1;";
            command.ExecuteNonQuery();
        }
        using SqliteSignalOutboxDeliveryStore migrated = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        Assert.Null(migrated.ClaimNext(journal, StreamId, CreatePolicy(), DeliveryStart.AddMinutes(1)));
        SignalOutboxDeliverySnapshot recovered = Assert.Single(migrated.Read(StreamId));
        Assert.Equal(SignalOutboxDeliveryStatus.UnknownDelivery, recovered.Status);
        Assert.Equal(1, recovered.AttemptsStarted);
    }

    private static readonly decimal[] QualityFixtureCloses = [94m, 98m, 92m, 93m, 94m, 95m, 97m, 100m, 110m, 107m, 104m, 100m];
    private static readonly decimal[] BrokenSupportCloses = [100m, 104m, 99m, 106m, 98.2m, 99m, 101m, 105m, 110.2m, 107m, 104m, 100m];
    private static readonly decimal[] UpHtfCloses = [90m, 94m, 88m, 96m, 91m, 98m, 93m, 100m, 95m, 105m, 98m, 100m];
    private static readonly decimal[] BrokenHtfCloses = [100m, 104m, 99m, 106m, 101m, 108m, 103m, 110m, 105m, 112m, 107m, 104m];

    private static SignalQualityDecision WriteQualityFixture(string directory, SignalJournalSignal source,
        bool approved = true, bool breakSupport = false, bool flowPullback = false, bool brokenHtf = false)
    {
        decimal[] closes = breakSupport ? BrokenSupportCloses : QualityFixtureCloses;
        string setupTimeframe = source.Signal.Identity.SetupTimeframe;
        Assert.True(PublicSignalTimeframes.TryGetDurationMilliseconds(setupTimeframe, out long setupMs));
        int setupMinutes = checked((int)(setupMs / 60_000));
        int closeMinute = checked((int)(source.Signal.DecisionAt.Value - UtcAt(0).Value).TotalMinutes);
        ScreenerBar[] local = Bars(setupTimeframe, setupMinutes, closeMinute, closes);
        ScreenerBar[] higher = Bars("1h", 60, 0, flowPullback ? brokenHtf ? BrokenHtfCloses : UpHtfCloses : closes);
        PriceContextFeatureInput input = new(source.Signal.ReferencePrice.SourceId, source.Signal.Identity.InstrumentId,
            setupTimeframe, local[0].Bar.OpenTime, local, "1h", higher[0].Bar.OpenTime, higher, []);
        PriceContextFeatureConfiguration config = new(setupTimeframe, "1h", new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 1, 2, PriceContextMovingAverageKind.Ema, 1, null, null, null);
        CausalEventCursor cut = source.Evidence.Provenance.DecisionCut;
        MarketStructureEvidence setup = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, false));
        MarketStructureEvidence context = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, true));
        MarketRegimePolicy regime = new("fixture-shadow", null, null);
        SignalEconomicsPolicy economics = new("fixture-only-not-approved-for-trading", approved, 0.5m, 1m, 5m,
            0.05m, 0.05m, 0.02m, 0.01m, 0.01m, 0.01m, FundingCostApplicability.NotApplicable, null, null);
        SignalQualityDecision decision = SignalQualityEvaluator.Evaluate(new(
            flowPullback ? "fixture-flow-pullback-v1" : "fixture-structural-transport-v1",
            flowPullback ? SignalQualityHypothesis.FlowTrendPullback : SignalQualityHypothesis.StructuralPlan),
            source.Signal, source.Evidence, setup, context,
            MarketRegimeSnapshot.Initial(source.Signal.Identity.InstrumentId, setupTimeframe, regime),
            MarketRegimeSnapshot.Initial(source.Signal.Identity.InstrumentId, "1h", regime),
            new([]), economics, new("BINANCE_USDM", 0.1m), new([]), true,
            marketQuality: new("synthetic-transport-book-fixture-v1", source.Signal.Identity.InstrumentId,
                "BINANCE_USDM", "synthetic-book-not-observed-market", cut.AsOf, cut.AsOf, cut.MaxStableSequence,
                0.01m, 100m, TimeSpan.FromSeconds(1)));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, decision.DecisionId + ".json"), CoreJsonSerializer.Serialize(decision));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, decision.DecisionId + ".svg"), SignalDecisionChartRenderer.Render(decision));
        SignalQualityStudySummary summary = new("fixture-study", new string('a', 64), new string('b', 64), new string('c', 64),
            new string('d', 64), 1, 0, 1, decision.Evidence.State == TradePlanState.Ready ? 1 : 0,
            decision.Evidence.State == TradePlanState.Rejected ? 1 : 0, decision.Evidence.State == TradePlanState.Unknown ? 1 : 0, false, "UNKNOWN",
            new(["synthetic-transport-fixture-not-a-backtest"]), new([decision.ContentHash]), new([]));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, "study.json"), CoreJsonSerializer.Serialize(summary));
        return decision;

        ScreenerBar[] Bars(string timeframe, int minutes, int endMinute, decimal[] prices) =>
            prices.Select((price, index) =>
            {
                UtcTimestamp close = UtcAt(endMinute + (index + 1 - prices.Length) * minutes);
                UtcTimestamp open = new(close.Value.AddMinutes(-minutes));
                bool current = timeframe == setupTimeframe && index == prices.Length - 1;
                string id = current ? source.Signal.ReferencePrice.EventId : $"quality-{timeframe}-{open.Value.ToUnixTimeMilliseconds()}";
                decimal openPrice = flowPullback && current ? 99.5m : price;
                decimal high = price + 0.2m, low = flowPullback && current ? 98.2m : price - 0.2m;
                bool mirror = source.Signal.Identity.Direction == Direction.Short;
                Bar bar = new(id, source.Signal.Identity.InstrumentId, close, open, close,
                    new(mirror ? 200m - openPrice : openPrice), new(mirror ? 200m - low : high),
                    new(mirror ? 200m - high : low), new(mirror ? 200m - price : price), new(10m));
                return new ScreenerBar(source.Signal.ReferencePrice.SourceId, bar, 100m, close, close, 1);
            }).ToArray();
    }

    private static SignalOutboxDeliveryPolicy CreatePolicy(int maxAttempts = 5,
        TimeSpan? maxAge = null) => new(maxAttempts,
        maxAge ?? TimeSpan.FromHours(24), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(5));

    private static SqliteSignalJournalStore CreateJournal(string path,
        ScenarioFixture fixture, bool includeContinuation = false)
    {
        SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(path);
        Assert.True(journal.Append(fixture.FirstCommit));
        if (includeContinuation)
        {
            Assert.True(journal.Append(fixture.ContinuationCommit()));
        }
        return journal;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status,
        string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static DateTimeOffset At(int minute) =>
        new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero)
            .AddMinutes(minute);
    private static UtcTimestamp UtcAt(int minute) => new(At(minute));

    private sealed class ScenarioFixture
    {
        private const string InputHash = "1111111111111111111111111111111111111111111111111111111111111111";
        private readonly SignalScenarioAnchor _anchor;
        private readonly SignalScenarioInput _firstInput;
        private readonly SignalScenarioProjectionTransition _firstTransition;
        private readonly SignalScenarioProjectionEngine _engine;
        private readonly SignalRecord _signal;
        private readonly string _firstOutboxId;
        private readonly int _closeMinute;

        public ScenarioFixture(string setupTimeframe = "15m",
            Direction direction = Direction.Long, int closeMinute = 15, bool includeLevels = false,
            SetupType family = SetupType.BoundaryRejection, string symbol = "BTCUSDT", bool closedReference = false)
        {
            Assert.True(PublicSignalTimeframes.TryGetDurationMilliseconds(setupTimeframe, out long setupMs));
            string contextTimeframe = PublicSignalTimeframes.ContextForSetup(setupTimeframe)!;
            Assert.True(PublicSignalTimeframes.TryGetDurationMilliseconds(contextTimeframe, out long contextMs));
            int openMinute = closeMinute - (int)(setupMs / 60_000);
            int contextMinute = openMinute - (int)(contextMs / 60_000);
            StreamId = SignalOnlyStreamId.For(symbol, setupTimeframe);
            _closeMinute = closeMinute;
            SignalScenarioPolicySet policies = new(
                SignalScenarioPolicySet.CurrentFormatVersion,
                new SignalScenarioExpiryPolicy(
                    SignalScenarioExpiryPolicy.CurrentFormatVersion, "expiry-v1",
                    TimeSpan.FromHours(1)),
                new SignalScenarioRearmPolicy(
                    SignalScenarioRearmPolicy.CurrentFormatVersion, "rearm-v1",
                    TimeSpan.FromMinutes(2), true),
                new SignalScenarioInvalidationPolicy(
                    SignalScenarioInvalidationPolicy.CurrentFormatVersion,
                    "invalidation-v1", true, true));
            _engine = new SignalScenarioProjectionEngine(policies);
            _anchor = SignalScenarioAnchor.Create(new InstrumentId(symbol),
                "BINANCE_USDM", setupTimeframe, direction,
                family, "profile-v1",
                family == SetupType.DonchianFlowBreakout ? DonchianFlowSignalPolicy.AlgorithmVersion : "boundary-rejection-v1",
                "anchor-event", UtcAt(openMinute), 1);
            _firstInput = SignalScenarioInput.Confirm(StreamId,
                "first-confirmation", _anchor, UtcAt(closeMinute), UtcAt(closeMinute), 2);
            _firstTransition = _engine.Apply(_engine.CreateInitialSnapshot(),
                _firstInput);
            SignalInputReference setupReference = new("binance-public", "native-kline-v1",
                "anchor-event", new string('c', 64), SignalInputRole.Setup, setupTimeframe,
                UtcAt(closedReference ? closeMinute : openMinute), UtcAt(closedReference ? closeMinute : openMinute), 1);
            CausalEventCursor cut = new(UtcAt(closeMinute), 2);
            SignalProvenance provenance = family == SetupType.DonchianFlowBreakout
                ? SignalProvenance.Create("profile-v1", new string('a', 64), cut, cut, [setupReference])
                : SignalProvenance.Create("profile-v1", new string('a', 64), cut,
                    new CausalEventCursor(UtcAt(contextMinute), 0),
                    [setupReference, new SignalInputReference("binance-public", "native-kline-v1",
                        "context-event", new string('d', 64), SignalInputRole.HigherTimeframe, contextTimeframe,
                        UtcAt(contextMinute), UtcAt(contextMinute), 0)]);
            SignalEvidenceRecord evidence = SignalEvidenceRecord.Create(
                _anchor.Identity, provenance, SignalEvidenceState.Complete,
                ["fixture-reviewed"]);
            SignalPriceLevels? levels = includeLevels
                ? new SignalPriceLevels(1, "fixture-levels", SignalPriceLevelPolicy.CurrentFormulaVersion,
                    14, new SignalPriceLevelParameters(family, 1.5m, 0.1m, 1m, 2m),
                    setupTimeframe, direction, "anchor-event", 100m,
                    direction == Direction.Long ? 99m : 101m, 2m, SignalPriceLevelsState.Ready,
                    direction == Direction.Long ? 97m : 103m,
                    direction == Direction.Long ? 103m : 97m,
                    direction == Direction.Long ? 106m : 94m, null)
                : null;
            _signal = SignalRecord.Create(_anchor.Identity, evidence,
                SignalAssessmentState.ConfirmedOnClosedBar,
                new SignalBarInterval(UtcAt(openMinute), UtcAt(closeMinute)), UtcAt(closeMinute),
                new SignalReferencePrice("binance-public", "native-kline-v1",
                    "anchor-event", UtcAt(closedReference ? closeMinute : openMinute), new Price(100m)), priceLevels: levels);
            FirstCommit = new SignalJournalCommit(StreamId, 0, 1,
                _firstInput.EventId, InputHash, _firstInput.EventTime,
                _firstInput.AvailabilityTime, _firstInput.StableSequence,
                _firstInput.InputHash, _firstTransition.NextSnapshot,
                _firstTransition.EmittedEvents, _signal, evidence);
            _firstOutboxId = _firstTransition.EmittedEvents[0].EventId;
        }

        public string StreamId { get; }
        public SignalJournalCommit FirstCommit { get; }
        public string FirstOutboxId => _firstOutboxId;

        public SignalJournalCommit ContinuationCommit()
        {
            SignalScenarioInput input = SignalScenarioInput.Confirm(StreamId,
                "second-confirmation", _anchor, UtcAt(_closeMinute + 1), UtcAt(_closeMinute + 1), 3);
            SignalScenarioProjectionTransition transition = _engine.Apply(
                _firstTransition.NextSnapshot, input);
            return new SignalJournalCommit(StreamId, 1, 2, input.EventId,
                new string('2', 64), input.EventTime, input.AvailabilityTime,
                input.StableSequence, input.InputHash, transition.NextSnapshot,
                transition.EmittedEvents);
        }
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CompletionWriter(int expectedLines) : StringWriter
    {
        private int _lines;
        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            if (++_lines == expectedLines)
            {
                Completed.TrySetResult();
            }
            return Task.CompletedTask;
        }
    }

    private sealed class TemporaryDatabase(string name) : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"tradingbot-telegram-{name}-{Guid.NewGuid():N}.sqlite");

        public void Dispose()
        {
            foreach (string candidate in new[] { Path, $"{Path}-wal", $"{Path}-shm" })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
        }
    }
}
