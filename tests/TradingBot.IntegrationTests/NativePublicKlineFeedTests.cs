using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    private static readonly DateTimeOffset HistoryStart =
        new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WarmupAt = HistoryStart.AddHours(2).AddMinutes(59);
    private static readonly DateTimeOffset CoClose = HistoryStart.AddHours(3);
    private static readonly DateTimeOffset PrimaryOpen = CoClose.AddMinutes(-15);
    private static readonly DateTimeOffset ContextOpen = CoClose.AddHours(-1);
    private static readonly string[] NativeTimeframes = ["15m", "1h"];
    private static readonly string[] SetupTimeframes = ["15m", "30m", "1h", "5m"];
    private static readonly string[] TimeframeStreamIds =
    [
        "binance-usdm-native-kline:BTCUSDT",
        "binance-usdm-native-kline:BTCUSDT:30m",
        "binance-usdm-native-kline:BTCUSDT:1h",
        "binance-usdm-native-kline:BTCUSDT:5m"
    ];

    [Fact]
    public async Task WarmupLoadsNativeTimeframesFromDeclaredStartsAndSkipsOpenBars()
    {
        using FeedFixture fixture = await CreateFixtureAsync();

        Assert.Equal(new UtcTimestamp(HistoryStart), fixture.Feed.SetupHistoryStart);
        Assert.Equal(new UtcTimestamp(HistoryStart), fixture.Feed.ContextHistoryStart);
        Assert.Equal(11, fixture.Feed.SetupHistory.Count);
        Assert.Equal(2, fixture.Feed.ContextHistory.Count);
        Assert.Equal(NativeTimeframes, fixture.Handler.Requests
            .Select(request => Query(request, "interval")).ToArray());
        Assert.Equal(HistoryStart.ToUnixTimeMilliseconds(), long.Parse(
            Query(fixture.Handler.Requests[0], "startTime"), CultureInfo.InvariantCulture));
        Assert.All(fixture.Feed.SetupHistory, bar => Assert.True(bar.IsClosed));
    }

    [Fact]
    public async Task HistoryTimeoutRetriesSamePageWithoutDuplicatingBars()
    {
        FixedTimeProvider clock = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), false, timeouts: 1);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(database.Path);

        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupAsync(
            restClient, "BTCUSDT", CreateProfile(1, 1, TimeSpan.FromHours(3)), ledger,
            clock, TestContext.Current.CancellationToken);

        Assert.Equal(handler.Requests[0], handler.Requests[1]);
        Assert.Equal(11, feed.SetupHistory.Count);
        Assert.Equal(2, feed.ContextHistory.Count);
        Assert.Equal(13, ledger.Read("binance-usdm-native-kline:BTCUSDT").Receipts.Count);
    }

    [Fact]
    public async Task HistoryTimeoutStopsAfterBoundedAttempts()
    {
        FixedTimeProvider clock = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), false, timeouts: 3);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(database.Path);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativePublicKlineFeed.WarmupAsync(
            restClient, "BTCUSDT", CreateProfile(1, 1, TimeSpan.FromHours(3)), ledger,
            clock, TestContext.Current.CancellationToken));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Empty(ledger.Read("binance-usdm-native-kline:BTCUSDT").Receipts);
    }

    [Fact]
    public async Task HistoryCancellationDoesNotRetry()
    {
        FixedTimeProvider clock = new(WarmupAt);
        using CancellationTokenSource stop = new();
        KlineHandler handler = new(CreateRestBars(null), false, timeouts: 1, cancel: stop);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(database.Path);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativePublicKlineFeed.WarmupAsync(
            restClient, "BTCUSDT", CreateProfile(1, 1, TimeSpan.FromHours(3)), ledger,
            clock, stop.Token));

        Assert.Single(handler.Requests);
        Assert.Empty(ledger.Read("binance-usdm-native-kline:BTCUSDT").Receipts);
    }

    [Fact]
    public async Task BoundedHistoryTimeoutDoesNotExceedRequestBudget()
    {
        FixedTimeProvider clock = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), false, timeouts: 1);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(database.Path);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativePublicKlineFeed.WarmupBoundedAsync(
            restClient, "BTCUSDT", CreateProfile(1, 1, TimeSpan.FromHours(3)), ledger,
            new NativePublicKlineRestHistoryBudget(1, 12),
            new NativePublicKlineRestHistoryBudget(1, 3),
            clock, TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task BoundedWarmupUsesOnePageAndTimeframeSpecificRawRowLimits()
    {
        FixedTimeProvider timeProvider = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), false);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), timeProvider);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1,
            TimeSpan.FromHours(3));

        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupBoundedAsync(
            restClient, "BTCUSDT", profile, ledger,
            new NativePublicKlineRestHistoryBudget(1, 12),
            new NativePublicKlineRestHistoryBudget(1, 3),
            timeProvider, TestContext.Current.CancellationToken);

        Assert.Equal(1, feed.SetupRestPagesRequested);
        Assert.Equal(1, feed.ContextRestPagesRequested);
        Assert.Equal(12, int.Parse(Query(handler.Requests[0], "limit"),
            CultureInfo.InvariantCulture));
        Assert.Equal(3, int.Parse(Query(handler.Requests[1], "limit"),
            CultureInfo.InvariantCulture));
        Assert.Equal(11, feed.SetupHistory.Count);
        Assert.Equal(2, feed.ContextHistory.Count);
    }

    [Fact]
    public async Task RestoreFromLedgerRecoversHistoryWithoutRequestingRest()
    {
        using TemporaryLedger database = new();
        string[] expectedSetupIds;
        string[] expectedContextIds;
        long[] expectedSetupSequences;
        long[] expectedContextSequences;
        using (FeedFixture original = await CreateFixtureAsync(ledgerPath: database.Path))
        {
            expectedSetupIds = original.Feed.SetupHistory
                .Select(static bar => bar.Bar.EventId).ToArray();
            expectedContextIds = original.Feed.ContextHistory
                .Select(static bar => bar.Bar.EventId).ToArray();
            expectedSetupSequences = original.Feed.SetupHistory
                .Select(static bar => bar.StableSequence).ToArray();
            expectedContextSequences = original.Feed.ContextHistory
                .Select(static bar => bar.StableSequence).ToArray();
        }

        FixedTimeProvider timeProvider = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), true);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), timeProvider);
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);

        NativePublicKlineFeed recovered = NativePublicKlineFeed.RestoreFromLedger(
            restClient, "BTCUSDT", CreateProfile(1, 1, TimeSpan.FromHours(3)),
            ledger, timeProvider);

        Assert.Empty(handler.Requests);
        Assert.Equal(expectedSetupIds,
            recovered.SetupHistory.Select(static bar => bar.Bar.EventId));
        Assert.Equal(expectedContextIds,
            recovered.ContextHistory.Select(static bar => bar.Bar.EventId));
        Assert.Equal(expectedSetupSequences,
            recovered.SetupHistory.Select(static bar => bar.StableSequence));
        Assert.Equal(expectedContextSequences,
            recovered.ContextHistory.Select(static bar => bar.StableSequence));
    }


    [Fact]
    public async Task BoundedWarmupStopsBeforeRequestingPastItsPageBudget()
    {
        FixedTimeProvider timeProvider = new(WarmupAt);
        KlineHandler handler = new(CreateRestBars(null), false, maxRowsPerResponse: 5);
        using HttpClient httpClient = new(handler);
        BinancePublicRestClient restClient = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), timeProvider);
        using TemporaryLedger database = new();
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1,
            TimeSpan.FromHours(3));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => NativePublicKlineFeed.WarmupBoundedAsync(restClient, "BTCUSDT",
                profile, ledger, new NativePublicKlineRestHistoryBudget(1, 12),
                new NativePublicKlineRestHistoryBudget(1, 3), timeProvider,
                TestContext.Current.CancellationToken));

        Assert.Contains("page budget", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
        Assert.Equal("15m", Query(handler.Requests[0], "interval"));
        Assert.Equal("12", Query(handler.Requests[0], "limit"));
        Assert.Equal(5, ledger.Read("binance-usdm-native-kline:BTCUSDT").Receipts.Count);
    }

    [Fact]
    public async Task OpenPrimaryKlineDoesNotTriggerButItsAcceptedCloseDoes()
    {
        using FeedFixture fixture = await CreateFixtureAsync();

        NativePublicKlineFeedUpdate open = fixture.Feed.Accept(CreateEnvelope(
            CreateKline(PrimaryOpen, "15m", false), CoClose.AddMilliseconds(10)));
        NativePublicKlineFeedUpdate closed = fixture.Feed.Accept(CreateEnvelope(
            CreateKline(PrimaryOpen, "15m", true), CoClose.AddMilliseconds(20)));

        Assert.Equal(BinanceKlineIngestionStatus.Invalid, open.Status);
        Assert.Null(open.Evaluation);
        Assert.Equal(BinanceKlineIngestionStatus.Accepted, closed.Status);
        Assert.NotNull(closed.Evaluation);
        Assert.True(closed.Evaluation!.IsReady);
        Assert.Same(closed.Evaluation, fixture.Feed.LastEvaluation);
    }

    [Fact]
    public async Task CoClosingContextIsUsedOnlyWhenItArrivedBeforeThePrimaryClose()
    {
        using FeedFixture htfFirst = await CreateFixtureAsync();
        BinanceKline context = CreateKline(ContextOpen, "1h", true);
        BinanceKline primary = CreateKline(PrimaryOpen, "15m", true);
        string contextId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            context.OpenTimeMilliseconds).EventId;

        Assert.Null(htfFirst.Feed.Accept(CreateEnvelope(context, CoClose.AddMilliseconds(10)))
            .Evaluation);
        NativePublicKlineEvaluation htfFirstDecision = Assert.IsType<NativePublicKlineEvaluation>(
            htfFirst.Feed.Accept(CreateEnvelope(primary, CoClose.AddMilliseconds(20))).Evaluation);
        Assert.Equal(contextId, htfFirstDecision.HtfCutEventId);

        using FeedFixture primaryFirst = await CreateFixtureAsync();
        NativePublicKlineEvaluation primaryFirstDecision = Assert.IsType<NativePublicKlineEvaluation>(
            primaryFirst.Feed.Accept(CreateEnvelope(primary, CoClose.AddMilliseconds(10))).Evaluation);
        Assert.NotEqual(contextId, primaryFirstDecision.HtfCutEventId);
        Assert.DoesNotContain(primaryFirstDecision.Input.HtfBars,
            bar => StringComparer.Ordinal.Equals(bar.Bar.EventId, contextId));

        NativePublicKlineEvaluation committed = primaryFirst.Feed.LastEvaluation!;
        NativePublicKlineFeedUpdate lateContext = primaryFirst.Feed.Accept(
            CreateEnvelope(context, CoClose.AddMilliseconds(20)));
        Assert.Null(lateContext.Evaluation);
        Assert.Same(committed, primaryFirst.Feed.LastEvaluation);
    }

    [Fact]
    public async Task FutureClosedContextIsExcludedWhenItArrivesBeforePrimaryInput()
    {
        using FeedFixture fixture = await CreateFixtureAsync();
        BinanceKline futureContext = CreateKline(CoClose, "1h", true);
        string futureContextId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            futureContext.OpenTimeMilliseconds).EventId;

        Assert.Null(fixture.Feed.Accept(CreateEnvelope(futureContext,
            CoClose.AddMilliseconds(10))).Evaluation);
        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true),
                CoClose.AddMilliseconds(20))).Evaluation);

        Assert.DoesNotContain(evaluation.Input.HtfBars,
            bar => StringComparer.Ordinal.Equals(bar.Bar.EventId, futureContextId));
        Assert.NotEqual(futureContextId, evaluation.HtfCutEventId);
    }

    [Fact]
    public async Task DuplicateClosedPrimaryReceiptDoesNotTriggerAgain()
    {
        using FeedFixture fixture = await CreateFixtureAsync();
        BinanceStreamEnvelope envelope = CreateEnvelope(
            CreateKline(PrimaryOpen, "15m", true), CoClose.AddMilliseconds(10));
        NativePublicKlineEvaluation first = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(envelope).Evaluation);

        NativePublicKlineFeedUpdate duplicate = fixture.Feed.Accept(envelope);

        Assert.Equal(BinanceKlineIngestionStatus.Duplicate, duplicate.Status);
        Assert.Null(duplicate.Evaluation);
        Assert.Same(first, fixture.Feed.LastEvaluation);
    }

    [Fact]
    public async Task ReorderedLatePrimaryInputIsFutureOnlyAndDoesNotRewriteCommittedEvaluation()
    {
        using FeedFixture fixture = await CreateFixtureAsync(missingSetupIndex: 9);
        BinanceKline primary = CreateKline(PrimaryOpen, "15m", true);
        NativePublicKlineEvaluation first = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(primary, CoClose.AddMilliseconds(10))).Evaluation);
        BinanceKline late = CreateKline(HistoryStart.AddHours(2).AddMinutes(15), "15m", true);

        NativePublicKlineFeedUpdate lateUpdate = fixture.Feed.Accept(
            CreateEnvelope(late, CoClose.AddMinutes(1)));

        Assert.Equal("late-primary-input", lateUpdate.DiagnosticCode);
        Assert.Null(lateUpdate.Evaluation);
        Assert.Same(first, fixture.Feed.LastEvaluation);

        BinanceKline next = CreateKline(CoClose, "15m", true);
        NativePublicKlineEvaluation future = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(next, CoClose.AddMinutes(15).AddSeconds(1)))
                .Evaluation);
        Assert.Contains(future.Input.SetupBars,
            bar => bar.Bar.OpenTime.Value
                == DateTimeOffset.FromUnixTimeMilliseconds(late.OpenTimeMilliseconds));
    }

    [Fact]
    public async Task PivotRightWindowIsNotConfirmedUntilTheFollowingClosedBar()
    {
        using FeedFixture fixture = await CreateFixtureAsync();
        BinanceKline candidate = CreateKline(PrimaryOpen, "15m", true, low: 80m);
        NativePublicKlineEvaluation beforeRight = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(candidate, CoClose.AddMilliseconds(10))).Evaluation);
        BinanceKline rightWindow = CreateKline(CoClose, "15m", true, low: 90m);

        NativePublicKlineEvaluation afterRight = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(rightWindow,
                CoClose.AddMinutes(15).AddMilliseconds(10))).Evaluation);
        PriceContextPivotEvidence pivot = Assert.Single(afterRight.LaneA.PriceContext
            .ConfirmedPivots.Pivots, evidence => evidence.PivotBar.Bar.OpenTime.Value
                == DateTimeOffset.FromUnixTimeMilliseconds(candidate.OpenTimeMilliseconds));

        Assert.DoesNotContain(beforeRight.LaneA.PriceContext.ConfirmedPivots.Pivots,
            evidence => evidence.PivotBar.Bar.OpenTime.Value
                == DateTimeOffset.FromUnixTimeMilliseconds(candidate.OpenTimeMilliseconds));
        Assert.Equal(CoClose.AddMinutes(15).AddMilliseconds(10), pivot.ConfirmationTime.Value);
    }

    [Fact]
    public async Task WarmupShortfallBlocksReadinessWithoutFillingHistory()
    {
        using FeedFixture fixture = await CreateFixtureAsync(setupSeedBars: 20,
            setupWarmupBars: 20, missingSetupIndex: 9);

        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true),
                CoClose.AddMilliseconds(10))).Evaluation);

        Assert.False(evaluation.IsReady);
        Assert.Contains("seed-history-incomplete:setup", evaluation.ReadinessReasons);
        Assert.DoesNotContain(evaluation.Input.SetupBars,
            bar => bar.Bar.OpenTime.Value == HistoryStart.AddHours(2).AddMinutes(15));
    }

    [Fact]
    public async Task StaleContextAndNativeIntervalGapsBlockReadiness()
    {
        using FeedFixture stale = await CreateFixtureAsync(maximumAge: TimeSpan.FromMinutes(30));
        NativePublicKlineEvaluation staleDecision = Assert.IsType<NativePublicKlineEvaluation>(
            stale.Feed.Accept(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true),
                CoClose.AddMilliseconds(10))).Evaluation);
        Assert.False(staleDecision.IsReady);
        Assert.Contains("market-data-stale:context", staleDecision.ReadinessReasons);

        using FeedFixture gap = await CreateFixtureAsync(missingSetupIndex: 9);
        NativePublicKlineEvaluation gapDecision = Assert.IsType<NativePublicKlineEvaluation>(
            gap.Feed.Accept(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true),
                CoClose.AddMilliseconds(10))).Evaluation);
        Assert.False(gapDecision.IsReady);
        Assert.Contains("history-gap:setup", gapDecision.ReadinessReasons);
    }

    [Fact]
    public async Task AvailabilityPrefixAppendMatchesIndependentPrefixReplays()
    {
        BinanceKline[] events =
        [
            CreateKline(PrimaryOpen, "15m", true),
            CreateKline(ContextOpen, "1h", true),
            CreateKline(CoClose, "15m", true)
        ];
        DateTimeOffset[] availability =
        [CoClose.AddMilliseconds(10), CoClose.AddMilliseconds(20),
            CoClose.AddMinutes(15).AddMilliseconds(10)];
        using FeedFixture continuous = await CreateFixtureAsync();
        NativePublicKlineEvaluation?[] continuousPrefixResults =
            new NativePublicKlineEvaluation?[events.Length];
        NativePublicKlineEvaluation? continuousLatest = null;
        for (int index = 0; index < events.Length; index++)
        {
            NativePublicKlineEvaluation? evaluation = continuous.Feed.Accept(
                CreateEnvelope(events[index], availability[index])).Evaluation;
            continuousLatest = evaluation ?? continuousLatest;
            continuousPrefixResults[index] = continuousLatest;
        }

        for (int prefixEnd = 0; prefixEnd < events.Length; prefixEnd++)
        {
            using FeedFixture prefix = await CreateFixtureAsync();
            NativePublicKlineEvaluation? prefixEvaluation = null;
            for (int index = 0; index <= prefixEnd; index++)
            {
                prefixEvaluation = prefix.Feed.Accept(
                    CreateEnvelope(events[index], availability[index])).Evaluation
                    ?? prefixEvaluation;
            }

            Assert.Equal(continuousPrefixResults[prefixEnd], prefixEvaluation);
        }
    }

    [Fact]
    public async Task DurableRecoveryContinuesReplayWithoutRefetchOrRetrigger()
    {
        BinanceStreamEnvelope primaryEnvelope = CreateEnvelope(
            CreateKline(PrimaryOpen, "15m", true), CoClose.AddMilliseconds(10));
        BinanceStreamEnvelope nextEnvelope = CreateEnvelope(
            CreateKline(CoClose, "15m", true), CoClose.AddMinutes(15).AddMilliseconds(10));
        NativePublicKlineEvaluation expectedNext;
        using (TemporaryLedger database = new())
        using (FeedFixture uninterrupted = await CreateFixtureAsync(ledgerPath: database.Path))
        {
            Assert.NotNull(uninterrupted.Feed.Accept(primaryEnvelope).Evaluation);
            Assert.Equal(BinanceKlineIngestionStatus.Duplicate,
                uninterrupted.Feed.Accept(primaryEnvelope).Status);
            expectedNext = Assert.IsType<NativePublicKlineEvaluation>(
                uninterrupted.Feed.Accept(nextEnvelope).Evaluation);
        }

        using TemporaryLedger recoveredDatabase = new();
        using (FeedFixture beforeRestart = await CreateFixtureAsync(
                   ledgerPath: recoveredDatabase.Path))
        {
            Assert.NotNull(beforeRestart.Feed.Accept(primaryEnvelope).Evaluation);
        }

        using FeedFixture recovered = await CreateFixtureAsync(
            ledgerPath: recoveredDatabase.Path, rejectRestRequests: true);
        Assert.Empty(recovered.Handler.Requests);
        Assert.Null(recovered.Feed.LastEvaluation);
        NativePublicKlineFeedUpdate duplicate = recovered.Feed.Accept(primaryEnvelope);
        Assert.Equal(BinanceKlineIngestionStatus.Duplicate, duplicate.Status);
        Assert.Null(duplicate.Evaluation);

        NativePublicKlineEvaluation actualNext = Assert.IsType<NativePublicKlineEvaluation>(
            recovered.Feed.Accept(nextEnvelope).Evaluation);

        Assert.Equal(expectedNext, actualNext);
        Assert.Equal(expectedNext.IntakeSequence, actualNext.IntakeSequence);
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(recoveredDatabase.Path);
        NativeBarInputLedgerSnapshot snapshot = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        Assert.Equal(actualNext.IntakeSequence, snapshot.Checkpoint.LastIntakeSequence);
        Assert.Equal(actualNext.TriggerRevision.CoreBar.EventId,
            snapshot.Checkpoint.LastTriggerEventId);
    }

    [Fact]
    public async Task CorrectionIsDurableAndDoesNotRewriteCommittedEvaluation()
    {
        using TemporaryLedger database = new();
        using (FeedFixture fixture = await CreateFixtureAsync(ledgerPath: database.Path))
        {
            BinanceStreamEnvelope primaryEnvelope = CreateEnvelope(
                CreateKline(PrimaryOpen, "15m", true), CoClose.AddMilliseconds(10));
            NativePublicKlineEvaluation first = Assert.IsType<NativePublicKlineEvaluation>(
                fixture.Feed.Accept(primaryEnvelope).Evaluation);
            BinanceStreamEnvelope correction = CreateEnvelope(
                CreateKline(PrimaryOpen, "15m", true, low: 79m), CoClose.AddMinutes(1));

            NativePublicKlineFeedUpdate update = fixture.Feed.Accept(correction);

            Assert.Equal(BinanceKlineIngestionStatus.RevisionConflict, update.Status);
            Assert.Equal("revision-conflict", update.DiagnosticCode);
            Assert.Same(first, fixture.Feed.LastEvaluation);
        }

        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);
        NativeBarInputLedgerSnapshot snapshot = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        Assert.Contains(snapshot.Receipts, receipt =>
            receipt.Status == NativeBarInputReceiptStatus.Correction
            && receipt.DiagnosticCode == "revision-conflict");
        Assert.Equal(BinanceKlineIdentity.Create("BTCUSDT", "15m",
                PrimaryOpen.ToUnixTimeMilliseconds()).EventId,
            snapshot.Checkpoint.LastTriggerEventId);

        using FeedFixture reopened = await CreateFixtureAsync(
            ledgerPath: database.Path, rejectRestRequests: true);
        Assert.Empty(reopened.Handler.Requests);
        Assert.Contains("native-bar-correction", reopened.Feed.StreamDiagnostics);
        Assert.Null(reopened.Feed.LastEvaluation);
    }

    [Fact]
    public async Task FailedDurableAppendIsVisibleAndDoesNotAdvanceCheckpoint()
    {
        using TemporaryLedger database = new();
        using FeedFixture fixture = await CreateFixtureAsync(ledgerPath: database.Path);
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);
        NativeBarInputLedgerSnapshot before = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        using (SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = database.Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString()))
        using (SqliteCommand command = connection.CreateCommand())
        {
            connection.Open();
            command.CommandText = """
                CREATE TRIGGER fail_checkpoint_update
                BEFORE UPDATE ON native_bar_input_checkpoints
                BEGIN
                    SELECT RAISE(ABORT, 'injected checkpoint update failure');
                END;
                """;
            command.ExecuteNonQuery();
        }

        BinanceStreamEnvelope input = CreateEnvelope(
            CreateKline(PrimaryOpen, "15m", true), CoClose.AddMilliseconds(10));
        Assert.Throws<SqliteException>(() => fixture.Feed.Accept(input));
        InvalidOperationException stopped = Assert.Throws<InvalidOperationException>(
            () => fixture.Feed.Accept(input));
        Assert.IsType<SqliteException>(stopped.InnerException);

        NativeBarInputLedgerSnapshot after = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        Assert.Equal(before.Checkpoint, after.Checkpoint);
        Assert.DoesNotContain(after.Receipts, receipt =>
            receipt.EventId == BinanceKlineIdentity.Create("BTCUSDT", "15m",
                PrimaryOpen.ToUnixTimeMilliseconds()).EventId);
    }

    [Fact]
    public async Task BackfillFillsOnlyFutureHistoryAndNeverReevaluatesCommittedInput()
    {
        using TemporaryLedger database = new();
        using FeedFixture fixture = await CreateFixtureAsync(missingSetupIndex: 9,
            ledgerPath: database.Path);
        NativePublicKlineEvaluation committed = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true),
                CoClose.AddMilliseconds(10))).Evaluation);
        BinanceKline missing = CreateKline(HistoryStart.AddMinutes(15 * 9), "15m", true);
        fixture.Handler.Add(missing);

        await fixture.Feed.BackfillAsync(TestContext.Current.CancellationToken);

        Assert.Same(committed, fixture.Feed.LastEvaluation);
        Assert.Contains(fixture.Feed.SetupHistory, bar =>
            bar.Bar.OpenTime.Value == HistoryStart.AddMinutes(15 * 9));
        NativePublicKlineEvaluation future = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(CreateKline(CoClose, "15m", true),
                CoClose.AddMinutes(15).AddMilliseconds(10))).Evaluation);
        Assert.Contains(future.Input.SetupBars, bar =>
            bar.Bar.OpenTime.Value == HistoryStart.AddMinutes(15 * 9));

        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(database.Path);
        NativeBarInputLedgerSnapshot snapshot = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        Assert.Contains(snapshot.Receipts, receipt =>
            receipt.Status == NativeBarInputReceiptStatus.Accepted
            && receipt.EventId == BinanceKlineIdentity.Create("BTCUSDT", "15m",
                missing.OpenTimeMilliseconds).EventId);
    }

    [Fact]
    public async Task LiveConsumerSkipsOpenUpdatesAndRecoversHistoryBeforeFutureClose()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        using FeedFixture fixture = await CreateFixtureAsync(missingSetupIndex: 9,
            ledgerPath: inputDatabase.Path);
        fixture.Handler.Add(CreateKline(HistoryStart.AddMinutes(15 * 9), "15m", true));
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal =
            SqliteSignalJournalStore.Open(journalDatabase.Path);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT",
            CreateProfile(1, 1, TimeSpan.FromHours(3)), CreateScenarioPolicies(),
            fixture.Feed, ledger, journal);
        Queue<string[]> sessions = new([
            [
                StreamKline(PrimaryOpen, "15m", false, CoClose.AddMilliseconds(-100)),
                StreamKline(ContextOpen, "1h", true, CoClose.AddMilliseconds(10)),
                StreamKline(PrimaryOpen, "15m", true, CoClose.AddMilliseconds(20))
            ],
            [
                StreamKline(CoClose, "15m", false, CoClose.AddMilliseconds(30)),
                StreamKline(CoClose, "15m", true, CoClose.AddMinutes(15).AddMilliseconds(10))
            ]
        ]);
        using BinanceMarketWebSocketClient market = new(
            () => new ScriptedPublicTransport(sessions.Dequeue()),
            new BinanceWebSocketOptions
            {
                MaxReconnectAttempts = 1,
                InitialReconnectDelay = TimeSpan.Zero,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan,
                SessionLifetime = Timeout.InfiniteTimeSpan,
                StaleAfter = Timeout.InfiniteTimeSpan
            }, new FixedTimeProvider(CoClose.AddMinutes(15).AddSeconds(1)));
        List<NativePublicKlineFeedUpdate> closes = [];
        int firstInputNotifications = 0;

        await consumer.RunAsync(market, update =>
        {
            closes.Add(update);
            return Task.CompletedTask;
        }, () =>
        {
            firstInputNotifications++;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, closes.Count);
        Assert.Equal(1, firstInputNotifications);
        NativePublicKlineEvaluation first = Assert.IsType<NativePublicKlineEvaluation>(
            closes[1].Evaluation);
        NativePublicKlineEvaluation second = Assert.IsType<NativePublicKlineEvaluation>(
            closes[2].Evaluation);
        Assert.True(first.IsReady);
        Assert.Contains(first.Input.SetupBars, bar =>
            bar.Bar.OpenTime.Value == HistoryStart.AddMinutes(15 * 9));
        Assert.DoesNotContain(second.ReadinessReasons,
            reason => reason.StartsWith("websocket-", StringComparison.Ordinal));
        Assert.Contains(second.Input.SetupBars, bar =>
            bar.Bar.OpenTime.Value == HistoryStart.AddMinutes(15 * 9));
        NativeBarInputLedgerSnapshot snapshot = ledger.Read(
            "binance-usdm-native-kline:BTCUSDT");
        Assert.DoesNotContain(snapshot.Receipts,
            receipt => receipt.DiagnosticCode == "bar-not-closed");
        Assert.Equal(2, journal.Read("binance-usdm-native-kline:BTCUSDT")
            .Diagnostics.Count);
    }

    [Fact]
    public async Task FirstClosedInputWithWarmupGapStaysUnknownAndLaterInputRecovers()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        using FeedFixture fixture = await CreateFixtureAsync(missingSetupIndex: 9,
            ledgerPath: inputDatabase.Path);
        fixture.Handler.Add(CreateKline(HistoryStart.AddMinutes(15 * 9), "15m", true));
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT",
            CreateProfile(1, 1, TimeSpan.FromHours(3)), CreateScenarioPolicies(),
            fixture.Feed, ledger, journal);
        string[] frames =
        [
            StreamKline(PrimaryOpen, "15m", true, CoClose.AddMilliseconds(10)),
            StreamKline(CoClose, "15m", false, CoClose.AddMilliseconds(20)),
            StreamKline(CoClose, "15m", true, CoClose.AddMinutes(15).AddMilliseconds(10))
        ];
        using BinanceMarketWebSocketClient market = new(
            () => new ScriptedPublicTransport(frames), new BinanceWebSocketOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan,
                SessionLifetime = Timeout.InfiniteTimeSpan,
                StaleAfter = Timeout.InfiniteTimeSpan
            }, new FixedTimeProvider(CoClose.AddMinutes(15).AddSeconds(1)));
        List<NativePublicKlineFeedUpdate> closes = [];

        await consumer.RunAsync(market, update =>
        {
            closes.Add(update);
            return Task.CompletedTask;
        }, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, closes.Count);
        NativePublicKlineEvaluation first = Assert.IsType<NativePublicKlineEvaluation>(closes[0].Evaluation);
        NativePublicKlineEvaluation later = Assert.IsType<NativePublicKlineEvaluation>(closes[1].Evaluation);
        Assert.False(first.IsReady);
        Assert.Contains("history-gap:setup", first.ReadinessReasons);
        Assert.DoesNotContain("history-gap:setup", later.ReadinessReasons);
        Assert.Contains(later.Input.SetupBars, bar =>
            bar.Bar.OpenTime.Value == HistoryStart.AddMinutes(15 * 9));
        SignalJournalSnapshot snapshot = journal.Read("binance-usdm-native-kline:BTCUSDT");
        Assert.Contains(snapshot.Diagnostics, item => item.Code == "signal-evaluation-not-ready");
        Assert.Empty(snapshot.Signals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedStreamRoutesCoClosedCandlesWithoutFutureContext(bool contextFirst)
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        List<BinanceKline> bars = [.. CreateRestBars(null)];
        for (int index = 0; index < 36; index++)
        {
            DateTimeOffset open = HistoryStart.AddMinutes(5 * index);
            bars.Add(CreateKline(open, "5m", open.AddMinutes(5) <= WarmupAt));
        }
        KlineHandler handler = new(bars, false);
        using HttpClient http = new(handler);
        FixedTimeProvider clock = new(WarmupAt);
        BinancePublicRestClient rest = new(http,
            new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile15 = CreateProfile(1, 1, TimeSpan.FromHours(3));
        PublicSignalProfileConfiguration profile5 = CreateProfile(1, 1, TimeSpan.FromHours(3),
            setupTimeframe: "5m", contextTimeframe: "15m");
        NativePublicKlineFeed feed15 = await NativePublicKlineFeed.WarmupAsync(rest, "BTCUSDT",
            profile15, ledger, clock, TestContext.Current.CancellationToken);
        NativePublicKlineFeed feed5 = await NativePublicKlineFeed.WarmupAsync(rest, "BTCUSDT",
            profile5, ledger, clock, TestContext.Current.CancellationToken);
        using SignalOnlyInstrumentConsumer consumer15 = new("BTCUSDT", profile15,
            CreateScenarioPolicies(), feed15, ledger, journal);
        using SignalOnlyInstrumentConsumer consumer5 = new("BTCUSDT", profile5,
            CreateScenarioPolicies(), feed5, ledger, journal);
        string hour = StreamKline(ContextOpen, "1h", true, CoClose.AddMilliseconds(contextFirst ? 10 : 30));
        string quarter = StreamKline(PrimaryOpen, "15m", true, CoClose.AddMilliseconds(20));
        string five = StreamKline(CoClose.AddMinutes(-5), "5m", true,
            CoClose.AddMilliseconds(contextFirst ? 30 : 10));
        string[] frames = contextFirst ? [hour, quarter, five, five] : [five, quarter, hour, five];
        List<string> commands = [];
        using BinanceMarketWebSocketClient market = new(
            () => new ScriptedPublicTransport(frames, commands.Add),
            new BinanceWebSocketOptions
            {
                AutoReconnect = false,
                ReceiveTimeout = Timeout.InfiniteTimeSpan,
                HeartbeatInterval = Timeout.InfiniteTimeSpan,
                SessionLifetime = Timeout.InfiniteTimeSpan,
                StaleAfter = Timeout.InfiniteTimeSpan
            }, new FixedTimeProvider(CoClose.AddSeconds(1)));
        using StringWriter output = new();

        await SignalOnlyCommand.RunSharedPriceAsync("BTCUSDT",
            [(feed15, consumer15), (feed5, consumer5)], market, journal, output,
            TestContext.Current.CancellationToken);

        using JsonDocument subscription = JsonDocument.Parse(Assert.Single(commands));
        string[] requested = subscription.RootElement.GetProperty("params").EnumerateArray()
            .Select(item => item.GetString()!).ToArray();
        Assert.Equal(3, requested.Length);
        Assert.Equal(3, requested.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("btcusdt@kline_5m", requested);
        Assert.Contains("btcusdt@kline_15m", requested);
        Assert.Contains("btcusdt@kline_1h", requested);
        string quarterId = BinanceKlineIdentity.Create("BTCUSDT", "15m",
            PrimaryOpen.ToUnixTimeMilliseconds()).EventId;
        string hourId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            ContextOpen.ToUnixTimeMilliseconds()).EventId;
        Assert.Equal(contextFirst, feed5.LastEvaluation!.HtfCutEventId == quarterId);
        Assert.Equal(contextFirst, feed15.LastEvaluation!.HtfCutEventId == hourId);
        Assert.NotNull(journal.Read(feed15.StreamId).Checkpoint);
        Assert.NotNull(journal.Read(feed5.StreamId).Checkpoint);
        Assert.Single(ledger.Read(feed5.StreamId).Receipts, receipt =>
            receipt.EventId == BinanceKlineIdentity.Create("BTCUSDT", "5m",
                CoClose.AddMinutes(-5).ToUnixTimeMilliseconds()).EventId
            && receipt.Status == NativeBarInputReceiptStatus.Accepted);
    }

    [Theory]
    [InlineData("price-context-v3")]
    [InlineData("price-context-v4")]
    public async Task VersionedRecoveryProfileProducesACommittedDecision(string version)
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(3),
            priceContextVersion: version);
        using FeedFixture fixture = await CreateFixtureAsync(ledgerPath: inputDatabase.Path,
            priceContextVersion: version);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), fixture.Feed, ledger, journal);
        BinanceKline trigger = CreateKline(PrimaryOpen, "15m", true);
        NativePublicKlineFeedUpdate update = await consumer.ProcessAsync(
            CreateEnvelope(trigger, CoClose.AddMilliseconds(20)), TestContext.Current.CancellationToken);

        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(update.Evaluation);
        Assert.True(evaluation.IsReady);
        Assert.NotEqual(BoundaryRejectionSetupState.UnknownConfiguration, evaluation.LaneA.BoundaryRejection.Long.State);
        string eventId = BinanceKlineIdentity.Create("BTCUSDT", "15m",
            trigger.OpenTimeMilliseconds).EventId;
        AssertDurableOutcome(evaluation, journal.Read("binance-usdm-native-kline:BTCUSDT"), eventId);
    }

    [Fact]
    public async Task SignalOnlyConsumerPersistsClosedInputAndReopensWithoutDuplicates()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1,
            TimeSpan.FromHours(3));
        SignalScenarioPolicySet policies = CreateScenarioPolicies();
        string streamId = "binance-usdm-native-kline:BTCUSDT";
        BinanceKline trigger = CreateKline(PrimaryOpen, "15m", true);
        BinanceStreamEnvelope envelope = CreateEnvelope(trigger, CoClose.AddMilliseconds(20));
        string eventId = BinanceKlineIdentity.Create("BTCUSDT", "15m",
            trigger.OpenTimeMilliseconds).EventId;
        string committedJson;

        using (FeedFixture fixture = await CreateFixtureAsync(
            ledgerPath: inputDatabase.Path))
        using (SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(inputDatabase.Path))
        using (SqliteSignalJournalStore journal =
            SqliteSignalJournalStore.Open(journalDatabase.Path))
        {
            using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
                policies, fixture.Feed, ledger, journal);
            NativePublicKlineFeedUpdate update = await consumer.ProcessAsync(envelope,
                TestContext.Current.CancellationToken);
            NativePublicKlineEvaluation evaluation =
                Assert.IsType<NativePublicKlineEvaluation>(update.Evaluation);
            Assert.Equal(BinanceKlineIngestionStatus.Accepted, update.Status);
            Assert.True(evaluation.IsReady);
            Assert.Equal(1m, evaluation.LaneA.BoundaryRejection.Configuration.MinimumChannelWidth);

            SignalJournalSnapshot committed = journal.Read(streamId);
            Assert.False(evaluation.LaneA.SetupObservations.IsComplete);
            Assert.Empty(committed.Signals);
            Assert.Contains(committed.Diagnostics, diagnostic =>
                diagnostic.InputEventId == eventId
                && diagnostic.Code == "signal-evaluation-unknown");
            AssertDurableOutcome(evaluation, committed, eventId);
            committedJson = CoreJsonSerializer.Serialize(committed);
        }

        KlineHandler rejectingHandler = new(CreateRestBars(null), true);
        using HttpClient recoveryHttpClient = new(rejectingHandler);
        BinancePublicRestClient recoveryRestClient = new(recoveryHttpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")),
            new FixedTimeProvider(WarmupAt));
        using SqliteNativeBarInputLedger reopenedLedger =
            SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore reopenedJournal =
            SqliteSignalJournalStore.Open(journalDatabase.Path);
        NativePublicKlineFeed recoveredFeed = NativePublicKlineFeed.RestoreFromLedger(
            recoveryRestClient, "BTCUSDT", profile, reopenedLedger,
            new FixedTimeProvider(WarmupAt));
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            policies, recoveredFeed, reopenedLedger, reopenedJournal);

        NativePublicKlineFeedUpdate duplicate = await recovered.ProcessAsync(envelope,
            TestContext.Current.CancellationToken);

        Assert.Equal(BinanceKlineIngestionStatus.Duplicate, duplicate.Status);
        Assert.Equal(committedJson,
            CoreJsonSerializer.Serialize(reopenedJournal.Read(streamId)));
        Assert.Empty(rejectingHandler.Requests);
    }

    [Fact]
    public async Task SignalOnlyCommandReportsSqliteCodesWithoutExposingDatabaseContent()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        using TemporaryLedger configFile = new();
        File.WriteAllText(inputDatabase.Path, "database-content-sentinel");
        SignalOnlyConfiguration configuration = new(["BTCUSDT"], inputDatabase.Path,
            journalDatabase.Path, CreateProfile(1, 1, TimeSpan.FromHours(3)),
            CreateScenarioPolicies());
        File.WriteAllText(configFile.Path, configuration.ToJson());
        using StringWriter output = new(CultureInfo.InvariantCulture);
        using StringWriter error = new(CultureInfo.InvariantCulture);

        int result = await SignalOnlyCommand.RunAsync(
            ["signal-only", "--config", configFile.Path], output, error,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, result);
        using JsonDocument diagnostic = JsonDocument.Parse(error.ToString());
        Assert.Equal("signal-sqlite-failure", diagnostic.RootElement.GetProperty("kind").GetString());
        Assert.Equal(26, diagnostic.RootElement.GetProperty("code").GetInt32());
        Assert.Equal(26, diagnostic.RootElement.GetProperty("extendedCode").GetInt32());
        Assert.DoesNotContain("database-content-sentinel", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(inputDatabase.Path, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResearchReclaimIsPersistedWithLaneEvidenceAndSurvivesRestart()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        DateTimeOffset contextStart = HistoryStart.AddHours(-2);
        BinanceKline[] restBars = CreateRestBars(null, contextStart);
        DateTimeOffset pivotOpen = HistoryStart.AddMinutes(15 * 8);
        int pivotIndex = Array.FindIndex(restBars, bar => bar.Timeframe == "15m"
            && bar.OpenTimeMilliseconds == pivotOpen.ToUnixTimeMilliseconds());
        restBars[pivotIndex] = CreateKline(pivotOpen, "15m", true, low: 60m);
        KlineHandler handler = new(restBars, false);
        using HttpClient client = new(handler);
        FixedTimeProvider clock = new(WarmupAt);
        BinancePublicRestClient rest = new(client, new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(3),
            htfSlowPeriodBars: 2, contextHistoryStart: contextStart, channelCenterPeriodBars: 2,
            atrMode: PriceContextAtrMode.Rma);
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupAsync(
            rest, "BTCUSDT", profile, ledger, clock, TestContext.Current.CancellationToken);
        ImmutableValueList<string> frames = new(["15m"]);
        ImmutableValueList<string> none = new([]);
        SignalResearchStrategyPolicy research = new(1, "research-fixture", frames, frames,
            frames, none, none, none, none, none, 96, 2, 1, 30m, 70m, 2m, 2);
        SignalPriceLevelPolicy priceLevels = new(SignalPriceLevelPolicy.ScaledFormatVersion,
            "levels-fixture", SignalPriceLevelPolicy.ScaledFormulaVersion, 1,
            new ImmutableValueList<SignalPriceLevelParameters>(Enum.GetValues<SetupType>()
                .Where(static family => family != SetupType.DonchianFlowBreakout)
                .Select(static family => new SignalPriceLevelParameters(family, 1.5m, 0.1m, 1m, 2m, 1m))));
        ISignalMultiLaneSource lanes = new FixtureMultiLaneSource("confirmed");
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, lanes, research, priceLevels);
        await consumer.ProcessAsync(CreateEnvelope(CreateKline(ContextOpen, "1h", true),
            CoClose.AddMilliseconds(10)), TestContext.Current.CancellationToken);
        await consumer.ProcessAsync(CreateEnvelope(CreateKline(PrimaryOpen, "15m", true,
            low: 95m, openOverride: 105m, highOverride: 107m, closeOverride: 106m),
            CoClose.AddMilliseconds(20)), TestContext.Current.CancellationToken);
        await consumer.ProcessAsync(CreateEnvelope(CreateKline(CoClose, "15m", true,
            low: 58m, openOverride: 96m, highOverride: 97m, closeOverride: 59m),
            CoClose.AddMinutes(15).AddMilliseconds(10)), TestContext.Current.CancellationToken);
        BinanceStreamEnvelope reclaim = CreateEnvelope(CreateKline(CoClose.AddMinutes(15), "15m", true,
            low: 58m, openOverride: 59m, highOverride: 63m, closeOverride: 61m),
            CoClose.AddMinutes(30).AddMilliseconds(10));
        NativePublicKlineFeedUpdate reclaimUpdate = await consumer.ProcessAsync(
            reclaim, TestContext.Current.CancellationToken);

        const string stream = "binance-usdm-native-kline:BTCUSDT";
        SignalJournalSnapshot snapshot = journal.Read(stream);
        SignalJournalSignal signal = Assert.Single(snapshot.Signals,
            item => item.Signal.Identity.Family == SetupType.FailedBreakoutReclaim);
        Assert.Equal(Direction.Long, signal.Signal.Identity.Direction);
        Assert.True(SignalMultiLaneResearchEvaluator.Evaluate(signal.Evidence.MultiLaneInput!).IsAllowed);
        Assert.Contains(snapshot.Outbox, item => item.ScenarioEvent.SignalId == signal.Signal.Identity.SignalId);
        SignalPriceLevels levels = Assert.IsType<SignalPriceLevels>(signal.Signal.PriceLevels);
        Assert.Equal(SignalPriceLevelsState.Ready, levels.State);
        Assert.True(levels.StopLoss < 58m);
        Assert.True(levels.TakeProfit1 > signal.Signal.ReferencePrice.Price.Value);
        Assert.True(levels.TakeProfit2 > levels.TakeProfit1);
        using StringWriter rendered = new(CultureInfo.InvariantCulture);
        using StringWriter errors = new(CultureInfo.InvariantCulture);
        int exit = await SignalOnlyCommand.RunAsync(
            ["signal-only", "render", "--journal", journalDatabase.Path, "--symbol", "BTCUSDT",
                "--format", "json"], rendered, errors, TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        using JsonDocument document = JsonDocument.Parse(rendered.ToString());
        JsonElement card = document.RootElement.GetProperty("signals").EnumerateArray()
            .Single(item => item.GetProperty("signalId").GetString() == signal.Signal.Identity.SignalId);
        Assert.Equal(levels.StopLoss, card.GetProperty("priceLevels").GetProperty("stopLoss").GetDecimal());
        Assert.Equal(levels.TakeProfit1, card.GetProperty("priceLevels").GetProperty("takeProfit1").GetDecimal());
        Assert.Equal(levels.TakeProfit2, card.GetProperty("priceLevels").GetProperty("takeProfit2").GetDecimal());
        using StringWriter liveOutput = new(CultureInfo.InvariantCulture);
        await SignalOnlyCommand.WritePublicCloseAsync(reclaimUpdate, "BTCUSDT", stream, journal, liveOutput);
        using JsonDocument closeMetric = JsonDocument.Parse(liveOutput.ToString().Split('\n')[0]);
        Assert.Equal(CoClose.AddMinutes(30), closeMetric.RootElement.GetProperty("candleClosedAt").GetDateTimeOffset());
        Assert.Equal(reclaim.ReceiveTime.Value, closeMetric.RootElement.GetProperty("receivedAt").GetDateTimeOffset());
        Assert.Equal(reclaim.AvailabilityTime.Value, closeMetric.RootElement.GetProperty("availableAt").GetDateTimeOffset());
        Assert.NotEqual(default, closeMetric.RootElement.GetProperty("projectionObservedAt").GetDateTimeOffset());
        Assert.Contains(signal.Signal.Identity.SignalId, liveOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains($"\"stopLoss\":{levels.StopLoss!.Value.ToString(CultureInfo.InvariantCulture)}",
            liveOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains($"\"takeProfit2\":{levels.TakeProfit2!.Value.ToString(CultureInfo.InvariantCulture)}",
            liveOutput.ToString(), StringComparison.Ordinal);

        NativePublicKlineFeed restored = NativePublicKlineFeed.RestoreFromLedger(rest,
            "BTCUSDT", profile, ledger, clock);
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            CreateScenarioPolicies(), restored, ledger, journal, lanes, research, priceLevels);
        await recovered.ProcessAsync(reclaim, TestContext.Current.CancellationToken);
        SignalJournalSnapshot reopened = journal.Read(stream);
        Assert.Single(reopened.Signals,
            item => item.Signal.Identity.Family == SetupType.FailedBreakoutReclaim);
        Assert.Equal(levels, reopened.Signals.Single(item =>
            item.Signal.Identity.Family == SetupType.FailedBreakoutReclaim).Signal.PriceLevels);
        Assert.Equal(snapshot.Outbox.Count, reopened.Outbox.Count);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("confirmed")]
    [InlineData("with-context")]
    [InlineData("veto")]
    [InlineData("unknown")]
    [InlineData("recovery")]
    [InlineData("recovery-partial")]
    [InlineData("disabled")]
    public async Task SignalOnlyConsumerPersistsConfirmedSignalAndOutbox(string laneMode)
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        DateTimeOffset contextHistoryStart = HistoryStart.AddHours(-2);
        BinanceKline[] restBars = CreateRestBars(null, contextHistoryStart);
        DateTimeOffset pivotOpen = HistoryStart.AddMinutes(15 * 8);
        int pivotIndex = Array.FindIndex(restBars, bar => bar.Timeframe == "15m"
            && bar.OpenTimeMilliseconds == pivotOpen.ToUnixTimeMilliseconds());
        Assert.NotEqual(-1, pivotIndex);
        restBars[pivotIndex] = CreateKline(pivotOpen, "15m", true, low: 60m);
        DateTimeOffset contextPivotOpen = contextHistoryStart.AddHours(1);
        int contextPivotIndex = Array.FindIndex(restBars, bar => bar.Timeframe == "1h"
            && bar.OpenTimeMilliseconds == contextPivotOpen.ToUnixTimeMilliseconds());
        Assert.NotEqual(-1, contextPivotIndex);
        restBars[contextPivotIndex] = CreateKline(contextPivotOpen, "1h", true, low: 60m);

        KlineHandler handler = new(restBars.Where(bar =>
            bar.Timeframe != "15m" || bar.OpenTimeMilliseconds != pivotOpen.ToUnixTimeMilliseconds())
            .ToArray(), false);
        using HttpClient httpClient = new(handler);
        FixedTimeProvider timeProvider = new(WarmupAt);
        BinancePublicRestClient rest = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), timeProvider);
        using SqliteNativeBarInputLedger ledger =
            SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal =
            SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1,
            TimeSpan.FromHours(3), htfSlowPeriodBars: 2,
            contextHistoryStart: contextHistoryStart, channelCenterPeriodBars: 2);
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupAsync(
            rest, "BTCUSDT", profile, ledger, timeProvider,
            TestContext.Current.CancellationToken);
        ISignalMultiLaneSource? laneSource = laneMode switch
        {
            "legacy" => null,
            "with-context" => new FixtureContextMultiLaneSource(),
            _ => new FixtureMultiLaneSource(laneMode)
        };
        ImmutableValueList<string> none = new([]);
        SignalResearchStrategyPolicy? research = laneMode == "disabled"
            ? new SignalResearchStrategyPolicy(1, "disabled-fixture", none, none,
                none, none, none, none, none, none, 96, 2, 1, 30m, 70m, 2m, 2)
            : null;
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, laneSource, research);
        handler.Add(restBars[pivotIndex]);
        await consumer.BackfillAsync(TestContext.Current.CancellationToken);
        BinanceKline context = CreateKline(ContextOpen, "1h", true);
        NativePublicKlineFeedUpdate contextUpdate = await consumer.ProcessAsync(
            CreateEnvelope(context, CoClose.AddMilliseconds(10)),
            TestContext.Current.CancellationToken);
        Assert.Null(contextUpdate.Evaluation);
        BinanceKline trigger = CreateKline(PrimaryOpen, "15m", true,
            low: 100m, openOverride: 110m, highOverride: 112m,
            closeOverride: 111m);
        string triggerEventId = BinanceKlineIdentity.Create("BTCUSDT", "15m",
            trigger.OpenTimeMilliseconds).EventId;
        BinanceStreamEnvelope envelope = CreateEnvelope(trigger,
            CoClose.AddMilliseconds(20));

        if (laneMode is "recovery" or "recovery-partial")
        {
            Assert.Equal(BinanceKlineIngestionStatus.Accepted, feed.Accept(envelope).Status);
            if (laneMode == "recovery-partial")
            {
                const string stream = "binance-usdm-native-kline:BTCUSDT";
                NativeBarInputLedgerReceipt receipt = ledger.Read(stream).Receipts
                    .Single(item => item.EventId == triggerEventId
                        && item.Status == NativeBarInputReceiptStatus.Accepted);
                string earlierCandidateId = $"scenario-confirm:{triggerEventId}:BoundaryRejection:Short";
                SignalScenarioProjectionSnapshot initial =
                    new SignalScenarioProjectionEngine(CreateScenarioPolicies()).CreateInitialSnapshot();
                SignalJournalDiagnostic earlierDiagnostic = SignalJournalDiagnostic.Create(
                    stream, earlierCandidateId, receipt.RevisionHash!, "multi-lane-blocked", ["fixture"]);
                Assert.True(journal.Append(new SignalJournalCommit(stream, 0, 1,
                    earlierCandidateId, receipt.RevisionHash!, new UtcTimestamp(CoClose),
                    new UtcTimestamp(CoClose.AddMinutes(1)), 1, null, initial, [],
                    diagnostic: earlierDiagnostic)));
            }
            NativePublicKlineFeed restoredFeed = NativePublicKlineFeed.RestoreFromLedger(
                rest, "BTCUSDT", profile, ledger, timeProvider);
            using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
                CreateScenarioPolicies(), restoredFeed, ledger, journal, laneSource);
            SignalJournalSnapshot recoveredSnapshot = journal.Read("binance-usdm-native-kline:BTCUSDT");
            Assert.Empty(recoveredSnapshot.Signals);
            Assert.Empty(recoveredSnapshot.Outbox);
            Assert.Contains(recoveredSnapshot.Diagnostics,
                item => item.Code == "multi-lane-recovery-unavailable");
            var recoveredOutput = journal.ReadOutputForEvent(
                "binance-usdm-native-kline:BTCUSDT", triggerEventId);
            Assert.Contains(recoveredOutput.Diagnostics,
                item => item.Code == "multi-lane-recovery-unavailable");
            if (laneMode == "recovery-partial")
            {
                Assert.True(recoveredSnapshot.Checkpoint!.AvailabilityTime.Value >= CoClose.AddMinutes(1));
                Assert.Contains(recoveredSnapshot.Diagnostics, item => item.Code == "multi-lane-blocked");
            }
            return;
        }

        NativePublicKlineFeedUpdate triggerUpdate = await consumer.ProcessAsync(
            envelope, TestContext.Current.CancellationToken);
        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(
            triggerUpdate.Evaluation);

        Assert.True(evaluation.IsReady);
        Assert.Equal(LaneASetupObservationStatus.Confirmed,
            evaluation.LaneA.SetupObservations.CenterRetestLongStatus);
        SignalJournalSnapshot snapshot = journal.Read(
            "binance-usdm-native-kline:BTCUSDT");
        if (laneMode == "disabled")
        {
            Assert.Empty(snapshot.Signals);
            Assert.Empty(snapshot.Outbox);
            Assert.Contains(snapshot.Diagnostics, item => item.Code == "no-confirmed-setup");
            return;
        }
        if (laneMode is "veto" or "unknown")
        {
            Assert.Empty(snapshot.Signals);
            Assert.Empty(snapshot.Outbox);
            Assert.Contains(snapshot.Diagnostics, item => item.Code == "multi-lane-blocked");
            return;
        }
        SignalJournalSignal persisted = Assert.Single(snapshot.Signals);
        Assert.Equal(SetupType.CenterRetest, persisted.Signal.Identity.Family);
        Assert.Equal(Direction.Long, persisted.Signal.Identity.Direction);
        Assert.Equal(BinanceKlineIdentity.Create("BTCUSDT", "15m",
            pivotOpen.ToUnixTimeMilliseconds()).EventId,
            persisted.Signal.Identity.SetupEventId);
        Assert.Equal(triggerEventId, persisted.Signal.ReferencePrice.EventId);
        Assert.Equal(SignalEvidenceState.Complete, persisted.Evidence.State);
        if (laneMode == "legacy")
        {
            using TemporaryLedger configPath = new();
            using TemporaryLedger policyPath = new();
            SignalOnlyConfiguration config = new(["BTCUSDT"], inputDatabase.Path, journalDatabase.Path, profile, CreateScenarioPolicies());
            File.WriteAllText(configPath.Path, config.ToJson());
            SignalEconomicsPolicy economics = new("fixture-unapproved", false, null, null, null,
                null, null, null, null, null, null, FundingCostApplicability.Unknown, null, null);
            SignalQualityStudyPolicy policy = new(1, "isolated-shadow-research", "fixture-study",
                new("fixture-unknown-regime", null, null), economics,
                new Dictionary<string, ResearchVenueRules>(StringComparer.Ordinal) { ["BTCUSDT"] = new("BINANCE_USDM", 0.1m) },
                new([new("structural-fixture-v1", SignalQualityHypothesis.StructuralPlan),
                    new("donchian-not-applicable", SignalQualityHypothesis.DonchianCloseConfirmation),
                    new("flow-not-applicable", SignalQualityHypothesis.FlowTrendPullback)]), 10, 1000);
            File.WriteAllText(policyPath.Path, CoreJsonSerializer.Serialize(policy));
            string destination = configPath.Path + ".quality";
            string[] arguments = ["signal-only", "quality-study", "--config", configPath.Path,
                "--policy", policyPath.Path, "--output", destination];
            string before = CoreJsonSerializer.Serialize(snapshot);
            try
            {
                using StringWriter studyOutput = new(), studyError = new();
                Assert.Equal(0, await SignalOnlyCommand.RunAsync(arguments, studyOutput, studyError,
                    TestContext.Current.CancellationToken));
                Assert.Empty(studyError.ToString());
                SignalQualityStudySummary summary = CoreJsonSerializer.Deserialize<SignalQualityStudySummary>(studyOutput.ToString().Trim());
                Assert.Equal(1, summary.BaselineUniqueSignals);
                Assert.Equal(1, summary.Decisions);
                Assert.Equal(0, summary.Ready);
                Assert.False(summary.AutomaticExecutionAllowed);
                SignalQualityCell cell = Assert.Single(summary.Cells);
                Assert.Equal(SetupType.CenterRetest, cell.Family);
                Assert.Equal("15m", cell.SetupTimeframe);
                Assert.Equal("structural-fixture-v1", cell.Variant);
                using StringWriter previewOutput = new(), previewError = new();
                string previewState = configPath.Path + ".publication.sqlite";
                Assert.Equal(0, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "quality-telegram", "--config", configPath.Path, "--study", destination,
                     "--variant", "structural-fixture-v1", "--delivery-state", previewState, "--symbol", "BTCUSDT",
                     "--timeframe", "15m", "--family", "CenterRetest", "--dry-run"],
                    previewOutput, previewError, TestContext.Current.CancellationToken));
                using JsonDocument preview = JsonDocument.Parse(previewOutput.ToString());
                Assert.Equal(0, preview.RootElement.GetProperty("eligible").GetInt32());
                Assert.False(preview.RootElement.GetProperty("credentialsRead").GetBoolean());
                Assert.Equal(0, preview.RootElement.GetProperty("sent").GetInt32());
                Assert.False(File.Exists(previewState));
                using TemporaryLedger differentConfig = new();
                System.Text.Json.Nodes.JsonNode changed = System.Text.Json.Nodes.JsonNode.Parse(config.ToJson())!;
                System.Text.Json.Nodes.JsonNode indicators = changed["profile"]!["indicators"]!;
                indicators["channelWidthMultiplier"] = indicators["channelWidthMultiplier"]!.GetValue<decimal>() + 1m;
                File.WriteAllText(differentConfig.Path, changed.ToJsonString());
                string incompatibleOutput = destination + ".incompatible";
                using StringWriter incompatibleLog = new(), incompatibleError = new();
                Assert.Equal(1, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "quality-study", "--config", differentConfig.Path, "--policy", policyPath.Path, "--output", incompatibleOutput],
                    incompatibleLog, incompatibleError, TestContext.Current.CancellationToken));
                Assert.False(Directory.Exists(incompatibleOutput));
                string artifact = Assert.Single(Directory.GetFiles(destination, "*.json"),
                    path => !path.EndsWith("study.json", StringComparison.Ordinal));
                SignalQualityDecision decision = CoreJsonSerializer.Deserialize<SignalQualityDecision>(File.ReadAllText(artifact));
                Assert.Equal(persisted.Signal.RecordHash, decision.Evidence.Baseline.RecordHash);
                Assert.Equal(persisted.Evidence.Provenance.DecisionCut, decision.Evidence.Local.Timeline.Cursor);
                Assert.Equal(triggerEventId, decision.Evidence.Local.Timeline.Frames[^1].Bar.Bar.EventId);
                Assert.False(decision.AutomaticExecutionAllowed);
                SignalSetupDetection detection = Assert.IsType<SignalSetupDetection>(decision.Evidence.SetupDetection);
                Assert.Equal(triggerEventId, detection.SourceEventId);
                Assert.Equal(evaluation.Input.SetupBars[^1].ClosedValueAvailableAt, detection.AvailableAt);
                Assert.Equal("causal-core-replay", detection.ClockBasis);
                Assert.NotEqual(persisted.Signal.Identity.SetupEventId, detection.SourceEventId);
                Assert.Throws<ArgumentException>(() => SignalQualityDecision.Create(decision.Evidence with
                {
                    SetupDetection = detection with { AvailableAt = new UtcTimestamp(detection.AvailableAt.Value.AddHours(1)) }
                }));
                Assert.Throws<JsonException>(() => CoreJsonSerializer.Deserialize<SignalRecord>(File.ReadAllText(artifact)));
                System.Xml.Linq.XDocument svg = System.Xml.Linq.XDocument.Load(Path.ChangeExtension(artifact, ".svg"));
                Assert.Equal("111", Assert.Single(svg.Descendants(), element =>
                    (string?)element.Attribute("data-type") == "Entry").Attribute("data-price")!.Value);
                Assert.Equal(detection.AvailableAt.Value,
                    DateTimeOffset.Parse(Assert.Single(svg.Descendants(), element =>
                        (string?)element.Attribute("data-type") == "setup detected (Core replay)").Attribute("data-available-at")!.Value,
                        System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(before, CoreJsonSerializer.Serialize(journal.Read("binance-usdm-native-kline:BTCUSDT")));
                studyOutput.GetStringBuilder().Clear();
                Assert.Equal(0, await SignalOnlyCommand.RunAsync(arguments, studyOutput, studyError,
                    TestContext.Current.CancellationToken));
                Assert.Equal(summary.DecisionHashes, CoreJsonSerializer.Deserialize<SignalQualityStudySummary>(studyOutput.ToString().Trim()).DecisionHashes);
                using SqliteNativeBarInputLedger readOnly = SqliteNativeBarInputLedger.OpenReadOnly(inputDatabase.Path);
                NativeBarInputLedgerSnapshot boundedInput = readOnly.ReadBounded(feed.StreamId, 1000);
                Assert.Throws<InvalidDataException>(() => readOnly.ReadBounded(feed.StreamId, boundedInput.Receipts.Count - 1));
                NativeBarInputLedgerReceipt original = boundedInput.Receipts[0];
                Assert.Throws<InvalidOperationException>(() => readOnly.Append(feed.StreamId, original));
                File.AppendAllText(artifact, "tampered");
                using StringWriter tamperedOutput = new(), tamperedError = new();
                Assert.Equal(1, await SignalOnlyCommand.RunAsync(arguments, tamperedOutput, tamperedError,
                    TestContext.Current.CancellationToken));
            }
            finally
            {
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            }
        }
        if (laneMode == "confirmed")
        {
            Assert.Equal(SignalEvidenceRecord.MultiLaneFormatVersion, persisted.Evidence.FormatVersion);
            Assert.NotNull(persisted.Evidence.MultiLaneInput);
            Assert.True(SignalMultiLaneResearchEvaluator.Evaluate(
                persisted.Evidence.MultiLaneInput).IsAllowed);
            using SqliteSignalJournalStore reopened = SqliteSignalJournalStore.Open(journalDatabase.Path);
            Assert.Equal(persisted, Assert.Single(reopened.Read(
                "binance-usdm-native-kline:BTCUSDT").Signals));
            string rendered = SignalOnlyJournalRenderer.RenderConsole(
                "binance-usdm-native-kline:BTCUSDT", snapshot);
            Assert.Contains("Lane B: Confirm; Lane C: Confirm", rendered, StringComparison.Ordinal);
        }
        if (laneMode == "with-context")
        {
            Assert.Equal(SignalEvidenceRecord.MarketContextFormatVersion, persisted.Evidence.FormatVersion);
            SignalMarketContext marketContext = Assert.IsType<SignalMarketContext>(persisted.Evidence.MarketContext);
            Assert.Equal(100m, marketContext.Vwap.Value);
            Assert.Equal(100m, marketContext.Poc.Price);
            Assert.Equal(TradeSide.Sell, marketContext.LatestLiquidation?.Side);
            using SqliteSignalJournalStore reopened = SqliteSignalJournalStore.Open(journalDatabase.Path);
            Assert.Equal(persisted, Assert.Single(reopened.Read(
                "binance-usdm-native-kline:BTCUSDT").Signals));
            string rendered = SignalOnlyJournalRenderer.RenderConsole(
                "binance-usdm-native-kline:BTCUSDT", snapshot);
            Assert.Contains("UTC-session VWAP: 100", rendered, StringComparison.Ordinal);
            Assert.Contains("Observed-trade POC bin: 100", rendered, StringComparison.Ordinal);
            Assert.Contains("Sampled liquidation: Sell", rendered, StringComparison.Ordinal);
            using TemporaryLedger deliveryDatabase = new();
            using SqliteSignalOutboxDeliveryStore delivery =
                SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
            using CapturingTelegramHandler telegram = new();
            using HttpClient telegramHttp = new(telegram);
            TelegramOutboxDeliveryService sender = new(journal, delivery, telegramHttp,
                SignalOutboxDeliveryPolicy.Default, "12345:TEST_SENTINEL", "-10012345",
                new FixedTimeProvider(CoClose.AddSeconds(2)));
            SignalOutboxDeliverySnapshot sent = Assert.IsType<SignalOutboxDeliverySnapshot>(
                await sender.DispatchNextAsync("binance-usdm-native-kline:BTCUSDT",
                    TestContext.Current.CancellationToken));
            Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, sent.Status);
            Assert.Contains("VWAP сессии UTC: 100", telegram.Message, StringComparison.Ordinal);
            Assert.Contains("POC наблюдаемых сделок: 100", telegram.Message, StringComparison.Ordinal);
            Assert.Contains("Выборочная ликвидация: продажа", telegram.Message, StringComparison.Ordinal);
        }
        string contextEventId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            context.OpenTimeMilliseconds).EventId;
        NativeBarInputLedgerReceipt contextReceipt = Assert.Single(
            ledger.Read("binance-usdm-native-kline:BTCUSDT").Receipts,
            receipt => receipt.EventId == contextEventId
                && receipt.Status == NativeBarInputReceiptStatus.Accepted);
        SignalInputReference contextReference = Assert.Single(
            persisted.Evidence.Provenance.InputReferences,
            reference => reference.Role == SignalInputRole.HigherTimeframe
                && reference.EventId == contextEventId);
        Assert.Equal(contextReceipt.RevisionHash, contextReference.PayloadHash);
        Assert.Contains(snapshot.ScenarioEvents, scenarioEvent =>
            scenarioEvent.Kind == SignalScenarioEventKind.AlertCreated
            && scenarioEvent.SignalId == persisted.Signal.Identity.SignalId);
        Assert.Single(snapshot.Outbox);
        using StringWriter liveOutput = new();
        await SignalOnlyCommand.WritePublicCloseAsync(triggerUpdate, "BTCUSDT",
            "binance-usdm-native-kline:BTCUSDT", journal, liveOutput);
        Assert.Contains(persisted.Signal.Identity.SignalId, liveOutput.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("\"direction\":\"Long\"", liveOutput.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("\"statisticalValidation\":\"UNKNOWN\"", liveOutput.ToString(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1h", 60)]
    [InlineData("30m", 30)]
    public async Task DonchianFlowUsesOnlySetupBarsAndCancelsOnOppositeBreakoutAfterRestart(
        string timeframe, int minutes)
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        BinanceKline SetupBar(int index, decimal high, decimal low, decimal volume, bool closed = true)
        {
            long open = HistoryStart.AddMinutes(index * minutes).ToUnixTimeMilliseconds();
            return new BinanceKline(open, 100m, high, low, 101m, volume,
                open + (minutes * 60_000L) - 1, volume * 101m, 10, 1m, 100m, "0", timeframe, closed);
        }
        BinanceKline[] history = Enumerable.Range(0, 55)
            .Select(index => SetupBar(index, 102m, 98m, 10m)).ToArray();
        KlineHandler handler = new(history, false);
        using HttpClient http = new(handler);
        FixedTimeProvider clock = new(HistoryStart.AddMinutes((55 * minutes) + minutes - 1));
        BinancePublicRestClient rest = new(http, new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            setupTimeframe: timeframe, contextTimeframe: timeframe == "30m" ? "1h" : "4h");
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupSetupOnlyAsync(rest,
            "BTCUSDT", profile, ledger, clock, TestContext.Current.CancellationToken);
        Assert.All(handler.Requests, uri => Assert.Equal(timeframe, Query(uri, "interval")));
        DonchianFlowSignalPolicy policy = new(0.000001m);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, null, donchianFlowPolicy: policy);
        string stream = SignalOnlyStreamId.For("BTCUSDT", timeframe);
        await consumer.ProcessAsync(CreateEnvelope(SetupBar(55, 104m, 98m, 30m, false),
            HistoryStart.AddMinutes(55 * minutes).AddSeconds(2)), TestContext.Current.CancellationToken);
        Assert.Empty(journal.Read(stream).Signals);
        BinanceStreamEnvelope breakout = CreateEnvelope(SetupBar(55, 104m, 98m, 30m),
            HistoryStart.AddMinutes(56 * minutes).AddSeconds(2));
        NativePublicKlineFeedUpdate breakoutUpdate = await consumer.ProcessAsync(
            breakout, TestContext.Current.CancellationToken);
        NativePublicKlineEvaluation breakoutEvaluation = Assert.IsType<NativePublicKlineEvaluation>(
            breakoutUpdate.Evaluation);
        Assert.True(breakoutEvaluation.IsReady, string.Join(", ", breakoutEvaluation.ReadinessReasons));
        SignalJournalSnapshot snapshot = journal.Read(stream);
        SignalJournalSignal signal = Assert.Single(snapshot.Signals);
        Assert.Equal(SetupType.DonchianFlowBreakout, signal.Signal.Identity.Family);
        Assert.Equal(Direction.Long, signal.Signal.Identity.Direction);
        Assert.Equal(timeframe, signal.Signal.Identity.SetupTimeframe);
        Assert.Null(signal.Evidence.MultiLaneInput);
        Assert.All(signal.Evidence.Provenance.InputReferences,
            reference => Assert.Equal(SignalInputRole.Setup, reference.Role));
        Assert.Single(snapshot.Outbox);
        using StringWriter liveOutput = new(CultureInfo.InvariantCulture);
        await SignalOnlyCommand.WritePublicCloseAsync(breakoutUpdate, "BTCUSDT",
            stream, journal, liveOutput, timeframe);
        using JsonDocument closeLog = JsonDocument.Parse(liveOutput.ToString().Split('\n')[0]);
        Assert.Equal("ready", closeLog.RootElement.GetProperty("readiness").GetString());
        using JsonDocument rendered = JsonDocument.Parse(SignalOnlyJournalRenderer.RenderJson(stream, snapshot));
        Assert.Equal(JsonValueKind.Null,
            rendered.RootElement.GetProperty("signals")[0].GetProperty("higherTimeframeCut").ValueKind);
        Assert.Contains("channel-upper-55:102", signal.Evidence.QualityReasons);
        using StringWriter cliOutput = new(CultureInfo.InvariantCulture);
        int renderExit = await SignalOnlyCommand.RunAsync(
            ["signal-only", "render", "--journal", journalDatabase.Path, "--symbol", "BTCUSDT",
                "--format", "json", "--timeframe", timeframe], cliOutput, TextWriter.Null,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, renderExit);
        Assert.Contains(signal.Signal.Identity.SignalId, cliOutput.ToString(), StringComparison.Ordinal);
        string message = TelegramSignalMessageFormatter.Format(Assert.Single(snapshot.Outbox),
            signal.Signal, signal.Evidence);
        Assert.True(message.Contains($"Timeframe: {timeframe}", StringComparison.Ordinal)
            || message.Contains(timeframe == "30m" ? "Таймфрейм: 30 минут" : "Таймфрейм: 1 час",
                StringComparison.Ordinal));
        Assert.Contains("Канал 55", message, StringComparison.Ordinal);
        Assert.Contains("Поток WMA 9 / 34", message, StringComparison.Ordinal);
        string host = Path.GetFullPath(Path.Combine(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        System.Diagnostics.ProcessStartInfo start = new(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string argument in new[]
        {
            typeof(SignalOnlyCommand).Assembly.Location, "signal-only", "render",
            "--journal", journalDatabase.Path, "--symbol", "BTCUSDT", "--format", "json",
            "--timeframe", timeframe
        })
        {
            start.ArgumentList.Add(argument);
        }
        using System.Diagnostics.Process process = System.Diagnostics.Process.Start(start)!;
        string processOutput = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        string processError = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, processError);
        Assert.Contains(signal.Signal.Identity.SignalId, processOutput, StringComparison.Ordinal);

        NativePublicKlineFeed restored = NativePublicKlineFeed.RestoreSetupOnlyFromLedger(rest,
            "BTCUSDT", profile, ledger, clock);
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            CreateScenarioPolicies(), restored, ledger, journal, null, donchianFlowPolicy: policy);
        await recovered.ProcessAsync(breakout, TestContext.Current.CancellationToken);
        BinanceStreamEnvelope opposite = CreateEnvelope(SetupBar(56, 102m, 97m, 10m),
            HistoryStart.AddMinutes(57 * minutes).AddSeconds(2));
        await recovered.ProcessAsync(opposite, TestContext.Current.CancellationToken);
        SignalJournalSnapshot after = journal.Read(stream);
        Assert.Single(after.Signals);
        Assert.Contains(after.ScenarioEvents, item => item.Kind == SignalScenarioEventKind.Canceled
            && item.ReasonCode == "opposite-channel-55-breakout");
        Assert.Equal(2, after.Outbox.Count);
        NativePublicKlineFeed restoredAgain = NativePublicKlineFeed.RestoreSetupOnlyFromLedger(rest,
            "BTCUSDT", profile, ledger, clock);
        using SignalOnlyInstrumentConsumer recoveredAgain = new("BTCUSDT", profile,
            CreateScenarioPolicies(), restoredAgain, ledger, journal, null, donchianFlowPolicy: policy);
        await recoveredAgain.ProcessAsync(opposite, TestContext.Current.CancellationToken);
        Assert.Equal(2, journal.Read(stream).Outbox.Count);
    }

    [Fact]
    public async Task DonchianFlowSetupGapStillBlocksReadiness()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        BinanceKline[] history = Enumerable.Range(0, 55)
            .Where(index => index != 20)
            .Select(index => CreateKline(HistoryStart.AddHours(index), "1h", true))
            .ToArray();
        KlineHandler handler = new(history, false);
        using HttpClient http = new(handler);
        FixedTimeProvider clock = new(HistoryStart.AddHours(55).AddMinutes(59));
        BinancePublicRestClient rest = new(http, new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            setupTimeframe: "1h", contextTimeframe: "4h");
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupSetupOnlyAsync(rest,
            "BTCUSDT", profile, ledger, clock, TestContext.Current.CancellationToken);
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        SignalResearchStrategyPolicy researchStrategies = SignalOnlyConfiguration.Load(
            Path.Combine(root, "signal-only.multitimeframe.example.json")).ResearchStrategies!;
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, null,
            researchStrategies: researchStrategies,
            donchianFlowPolicy: new DonchianFlowSignalPolicy(0.000001m));
        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(
            (await consumer.ProcessAsync(CreateEnvelope(
                CreateKline(HistoryStart.AddHours(55), "1h", true),
                HistoryStart.AddHours(56).AddSeconds(2)),
                TestContext.Current.CancellationToken)).Evaluation);

        Assert.False(evaluation.IsReady);
        Assert.Contains("history-gap:setup", evaluation.ReadinessReasons);
        Assert.DoesNotContain(evaluation.ReadinessReasons,
            reason => reason.Contains("context", StringComparison.Ordinal));
        SignalJournalSnapshot snapshot = journal.Read(SignalOnlyStreamId.For("BTCUSDT", "1h"));
        Assert.Single(snapshot.Diagnostics);
        Assert.Equal("signal-evaluation-not-ready", snapshot.Diagnostics[0].Code);
    }

    [Theory]
    [InlineData(false, 13, 89, 98, 101, "channel-stop-touched", "1h", 60)]
    [InlineData(false, 13, 89, 99, 102, "channel-target-touched", "1h", 60)]
    [InlineData(false, 13, 89, 98, 102, "channel-exit-ambiguous", "1h", 60)]
    [InlineData(false, 21, 144, 98, 101, "channel-stop-touched", "1h", 60)]
    [InlineData(false, 21, 144, 99, 102, "channel-target-touched", "1h", 60)]
    [InlineData(true, 13, 89, 85, 102, "channel-stop-touched", "1h", 60)]
    [InlineData(true, 21, 144, 80, 100, "channel-target-touched", "1h", 60)]
    [InlineData(true, 13, 89, 80, 102, "channel-exit-ambiguous", "1h", 60)]
    [InlineData(false, 13, 89, 98, 101, "channel-stop-touched", "30m", 30)]
    [InlineData(false, 13, 89, 99, 102, "channel-target-touched", "30m", 30)]
    [InlineData(false, 13, 89, 98, 102, "channel-exit-ambiguous", "30m", 30)]
    [InlineData(true, 13, 89, 85, 102, "channel-stop-touched", "30m", 30)]
    [InlineData(true, 13, 89, 80, 100, "channel-target-touched", "30m", 30)]
    public async Task DonchianFlowResearchExitsUseFrozenLevelsAndPreserveAmbiguity(
        bool isShort, int stopPeriod, int targetPeriod, int low, int high, string expectedReason,
        string timeframe, int minutes)
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        BinanceKline SetupBar(int index, decimal barHigh, decimal barLow, decimal volume)
        {
            long open = HistoryStart.AddMinutes(index * minutes).ToUnixTimeMilliseconds();
            decimal close = isShort && index >= 145 ? 90m : 101m;
            return new BinanceKline(open, 100m, barHigh, barLow, close, volume,
                open + (minutes * 60_000L) - 1, volume * close, 10, 1m, 100m, "0", timeframe, true);
        }
        BinanceKline[] history = Enumerable.Range(0, 145)
            .Select(index => SetupBar(index, 102m, isShort ? 80m : 98m, 10m)).ToArray();
        using HttpClient http = new(new KlineHandler(history, false));
        FixedTimeProvider clock = new(HistoryStart.AddMinutes((145 * minutes) + minutes - 1));
        BinancePublicRestClient rest = new(http, new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            setupTimeframe: timeframe, contextTimeframe: timeframe == "30m" ? "1h" : "4h");
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupSetupOnlyAsync(rest,
            "BTCUSDT", profile, ledger, clock, TestContext.Current.CancellationToken);
        DonchianFlowSignalPolicy policy = new(0.000001m, stopPeriod, targetPeriod);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, null, donchianFlowPolicy: policy);
        await consumer.ProcessAsync(CreateEnvelope(
            SetupBar(145, isShort ? 101m : 104m, isShort ? 79m : 98m, 30m),
            HistoryStart.AddMinutes(146 * minutes).AddSeconds(2)), TestContext.Current.CancellationToken);
        string stream = SignalOnlyStreamId.For("BTCUSDT", timeframe);
        SignalJournalSignal signal = Assert.Single(journal.Read(stream).Signals);
        Assert.Contains(isShort ? "model-stop:102" : "model-stop:98", signal.Evidence.QualityReasons);
        Assert.Contains(isShort ? "model-target:80" : "model-target:102", signal.Evidence.QualityReasons);
        SignalJournalOutboxItem entry = Assert.Single(journal.Read(stream).Outbox);
        string entryMessage = TelegramSignalMessageFormatter.Format(entry, signal.Signal, signal.Evidence);
        Assert.Contains($"Модельный стоп по каналу {stopPeriod}: {(isShort ? "102" : "98")}",
            entryMessage, StringComparison.Ordinal);
        Assert.Contains($"Модельная цель по каналу {targetPeriod}: {(isShort ? "80" : "102")}",
            entryMessage, StringComparison.Ordinal);
        NativePublicKlineFeed restored = NativePublicKlineFeed.RestoreSetupOnlyFromLedger(
            rest, "BTCUSDT", profile, ledger, clock);
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            CreateScenarioPolicies(), restored, ledger, journal, null, donchianFlowPolicy: policy);
        await recovered.ProcessAsync(CreateEnvelope(SetupBar(146, high, low, 10m),
            HistoryStart.AddMinutes(147 * minutes).AddSeconds(2)), TestContext.Current.CancellationToken);
        SignalJournalSnapshot after = journal.Read(stream);
        Assert.Contains(after.ScenarioEvents, item => item.Kind == SignalScenarioEventKind.Canceled
            && item.ReasonCode == expectedReason);
        Assert.Single(after.Signals);
        SignalJournalOutboxItem exit = Assert.Single(after.Outbox,
            item => item.ScenarioEvent.Kind == SignalScenarioEventKind.Canceled);
        string message = TelegramSignalMessageFormatter.Format(exit, signal.Signal, signal.Evidence);
        Assert.Contains("Причина завершения сценария", message, StringComparison.Ordinal);
        if (expectedReason == "channel-exit-ambiguous")
        {
            Assert.Contains("порядок неизвестен", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DonchianFlowConfigurationIsIsolatedAndRoundTrips()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            setupTimeframe: "1h", contextTimeframe: "4h");
        SignalOnlyConfiguration baseline = new(["BTCUSDT"], inputDatabase.Path,
            journalDatabase.Path, profile, CreateScenarioPolicies());
        JsonObject json = JsonNode.Parse(baseline.ToJson())!.AsObject();
        json["formatVersion"] = SignalOnlyConfiguration.DonchianFlowFormatVersion;
        json["donchianFlowPolicy"] = new JsonObject { ["bodyFloor"] = 0.000001m };
        SignalOnlyConfiguration parsed = SignalOnlyConfiguration.Parse(json.ToJsonString());
        Assert.Equal(0.000001m, parsed.DonchianFlowPolicy!.BodyFloor);
        Assert.Null(parsed.MultiLanePolicy);
        Assert.Equal(parsed.DonchianFlowPolicy,
            SignalOnlyConfiguration.Parse(parsed.ToJson()).DonchianFlowPolicy);
        json["donchianFlowPolicy"]!["stopChannelBars"] = 21;
        json["donchianFlowPolicy"]!["targetChannelBars"] = 144;
        SignalOnlyConfiguration exits = SignalOnlyConfiguration.Parse(json.ToJsonString());
        Assert.Equal(21, exits.DonchianFlowPolicy!.StopChannelBars);
        Assert.Equal(144, exits.DonchianFlowPolicy.TargetChannelBars);
        json["donchianFlowPolicy"]!["stopChannelBars"] = 34;
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(json.ToJsonString()));
        json["donchianFlowPolicy"]!["stopChannelBars"] = 21;
        json["donchianFlowPolicy"]!["bodyFloor"] = 0m;
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(json.ToJsonString()));
    }

    [Fact]
    public void DonchianFlowExampleConfigurationLoadsWithoutMultiLane()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        SignalOnlyConfiguration configuration = SignalOnlyConfiguration.Load(
            Path.Combine(root, "signal-only.donchian-flow.example.json"));
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(
            Path.Combine(root, "signal-only.multitimeframe.example.json"));
        Assert.Equal(baseline.Symbols.ToArray(),
            configuration.Symbols.Take(baseline.Symbols.Count).ToArray());
        Assert.Equal(25, configuration.Symbols.Count);
        Assert.Equal(25, configuration.StreamIds().Distinct(StringComparer.Ordinal).Count());
        Assert.All(configuration.Symbols, symbol =>
            Assert.Equal("1h", configuration.ProfileForSymbol(symbol).Setup!.Timeframe));
        Assert.NotEqual(baseline.InputLedgerPath, configuration.InputLedgerPath);
        Assert.NotEqual(baseline.SignalJournalPath, configuration.SignalJournalPath);
        Assert.NotEqual(Path.GetFullPath(Path.Combine("artifacts", "donchian-flow", "native-bars.sqlite")),
            configuration.InputLedgerPath);
        Assert.NotEqual(Path.GetFullPath(Path.Combine("artifacts", "donchian-flow-12", "native-bars.sqlite")),
            configuration.InputLedgerPath);
        Assert.NotEqual(Path.GetFullPath(Path.Combine("artifacts", "donchian-flow-12", "signal-journal.sqlite")),
            configuration.SignalJournalPath);
        Assert.NotEqual(Path.GetFullPath(Path.Combine("artifacts", "donchian-flow-25", "native-bars.sqlite")),
            configuration.InputLedgerPath);
        Assert.NotEqual(Path.GetFullPath(Path.Combine("artifacts", "donchian-flow-25", "signal-journal.sqlite")),
            configuration.SignalJournalPath);
        Assert.Equal(SignalOnlyConfiguration.DonchianFlowFormatVersion, configuration.FormatVersion);
        Assert.Equal("1h", configuration.Profile.Setup!.Timeframe);
        Assert.Null(configuration.MultiLanePolicy);
        Assert.Equal(0.000001m, configuration.DonchianFlowPolicy!.BodyFloor);
        Assert.Equal(13, configuration.DonchianFlowPolicy.StopChannelBars);
        Assert.Equal(89, configuration.DonchianFlowPolicy.TargetChannelBars);
    }

    [Fact]
    public void ThirtyMinuteDonchianProfileIsIsolatedFromHourlyProfile()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        SignalOnlyConfiguration hourly = SignalOnlyConfiguration.Load(
            Path.Combine(root, "signal-only.donchian-flow.example.json"));
        SignalOnlyConfiguration halfHourly = SignalOnlyConfiguration.Load(
            Path.Combine(root, "signal-only.donchian-flow-30m.example.json"));
        Assert.Equal(hourly.Symbols.ToArray(), halfHourly.Symbols.ToArray());
        Assert.Equal(hourly.DonchianFlowPolicy, halfHourly.DonchianFlowPolicy);
        Assert.Equal("30m", halfHourly.Profile.Setup!.Timeframe);
        Assert.Null(halfHourly.MultiLanePolicy);
        Assert.NotEqual(hourly.Profile.ProfileVersion, halfHourly.Profile.ProfileVersion);
        Assert.NotEqual(hourly.InputLedgerPath, halfHourly.InputLedgerPath);
        Assert.NotEqual(hourly.SignalJournalPath, halfHourly.SignalJournalPath);
        Assert.Empty(hourly.StreamIds().Intersect(halfHourly.StreamIds(), StringComparer.Ordinal));
        Assert.Equal(25, halfHourly.StreamIds().Distinct(StringComparer.Ordinal).Count());
        JsonObject invalid = JsonNode.Parse(halfHourly.ToJson())!.AsObject();
        invalid["profile"]!["setup"]!["timeframe"] = "15m";
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(invalid.ToJsonString()));
    }


    [Theory]
    [InlineData("5m", "15m", "confirmed")]
    [InlineData("30m", "1h", "confirmed")]
    [InlineData("1h", "4h", "confirmed")]
    [InlineData("30m", "1h", "veto")]
    [InlineData("5m", "15m", "unknown")]
    public async Task AdditionalTimeframesCommitCausalLaneEvidenceAndRecover(
        string setupTimeframe, string contextTimeframe, string laneMode)
    {
        Assert.True(PublicSignalTimeframes.TryGetDurationMilliseconds(setupTimeframe, out long setupMs));
        Assert.True(PublicSignalTimeframes.TryGetDurationMilliseconds(contextTimeframe, out long contextMs));
        DateTimeOffset close = HistoryStart.AddDays(1);
        DateTimeOffset warmup = close.AddMinutes(-1);
        DateTimeOffset triggerOpen = close.AddMilliseconds(-setupMs);
        DateTimeOffset pivotOpen = triggerOpen.AddMilliseconds(-3 * setupMs);
        DateTimeOffset contextOpen = close.AddMilliseconds(-contextMs);
        DateTimeOffset contextPivot = HistoryStart.AddMilliseconds(contextMs);
        List<BinanceKline> bars = [];
        for (DateTimeOffset open = HistoryStart; open < triggerOpen; open = open.AddMilliseconds(setupMs))
        {
            bars.Add(CreateKline(open, setupTimeframe, true, low: open == pivotOpen ? 60m : null));
        }
        for (DateTimeOffset open = HistoryStart; open < contextOpen; open = open.AddMilliseconds(contextMs))
        {
            bars.Add(CreateKline(open, contextTimeframe, true, low: open == contextPivot ? 60m : null));
        }

        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        KlineHandler handler = new(bars, false);
        using HttpClient http = new(handler);
        FixedTimeProvider clock = new(warmup);
        BinancePublicRestClient rest = new(http, new BinanceRestOptions(new Uri("https://fixture.test")), clock);
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.Open(journalDatabase.Path);
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
            htfSlowPeriodBars: 2, channelCenterPeriodBars: 2,
            setupTimeframe: setupTimeframe, contextTimeframe: contextTimeframe);
        NativePublicKlineFeed feed = await NativePublicKlineFeed.WarmupAsync(
            rest, "BTCUSDT", profile, ledger, clock, TestContext.Current.CancellationToken);
        ISignalMultiLaneSource source = new FixtureMultiLaneSource(laneMode);
        using SignalOnlyInstrumentConsumer consumer = new("BTCUSDT", profile,
            CreateScenarioPolicies(), feed, ledger, journal, source);

        await consumer.ProcessAsync(CreateEnvelope(CreateKline(contextOpen, contextTimeframe, true),
            close.AddMilliseconds(10)), TestContext.Current.CancellationToken);
        decimal reference = 100m + (decimal)(triggerOpen - HistoryStart).TotalMinutes / 100m;
        BinanceKline trigger = CreateKline(triggerOpen, setupTimeframe, true,
            low: reference + 1m, openOverride: reference + 2m,
            highOverride: reference + 4m, closeOverride: reference + 2.5m);
        BinanceStreamEnvelope envelope = CreateEnvelope(trigger, close.AddMilliseconds(20));
        NativePublicKlineFeedUpdate update = await consumer.ProcessAsync(envelope,
            TestContext.Current.CancellationToken);
        NativePublicKlineEvaluation evaluation = Assert.IsType<NativePublicKlineEvaluation>(update.Evaluation);
        Assert.True(evaluation.IsReady, string.Join(", ", evaluation.ReadinessReasons));
        Assert.Equal(LaneASetupObservationStatus.Confirmed,
            evaluation.LaneA.SetupObservations.CenterRetestLongStatus);
        string stream = SignalOnlyStreamId.For("BTCUSDT", setupTimeframe);
        SignalJournalSnapshot snapshot = journal.Read(stream);
        if (laneMode != "confirmed")
        {
            Assert.Empty(snapshot.Signals);
            Assert.Empty(snapshot.Outbox);
            Assert.Contains(snapshot.Diagnostics, item => item.Code == "multi-lane-blocked");
            return;
        }

        SignalJournalSignal signal = Assert.Single(snapshot.Signals);
        Assert.Equal(setupTimeframe, signal.Signal.Identity.SetupTimeframe);
        Assert.True(SignalMultiLaneResearchEvaluator.Evaluate(signal.Evidence.MultiLaneInput!).IsAllowed);
        Assert.Contains(signal.Evidence.Provenance.InputReferences,
            item => item.Role == SignalInputRole.HigherTimeframe && item.Timeframe == contextTimeframe);
        Assert.Single(snapshot.Outbox);
        Assert.Equal(BinanceKlineIngestionStatus.Duplicate,
            (await consumer.ProcessAsync(envelope, TestContext.Current.CancellationToken)).Status);
        NativePublicKlineFeed recoveredFeed = NativePublicKlineFeed.RestoreFromLedger(
            rest, "BTCUSDT", profile, ledger, clock);
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            CreateScenarioPolicies(), recoveredFeed, ledger, journal, source);
        Assert.Equal(signal, Assert.Single(journal.Read(stream).Signals));
        Assert.Single(journal.Read(stream).Outbox);
    }

    [Fact]
    public async Task SignalOnlyConsumerReplaysInputCommittedBeforeProcessCrash()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration profile = CreateProfile(1, 1,
            TimeSpan.FromHours(3));
        SignalScenarioPolicySet policies = CreateScenarioPolicies();
        string streamId = "binance-usdm-native-kline:BTCUSDT";
        BinanceKline trigger = CreateKline(PrimaryOpen, "15m", true);
        BinanceStreamEnvelope envelope = CreateEnvelope(trigger, CoClose.AddMilliseconds(20));
        string eventId = BinanceKlineIdentity.Create("BTCUSDT", "15m",
            trigger.OpenTimeMilliseconds).EventId;

        using (FeedFixture fixture = await CreateFixtureAsync(
            ledgerPath: inputDatabase.Path))
        using (SqliteSignalJournalStore journal =
            SqliteSignalJournalStore.Open(journalDatabase.Path))
        {
            NativePublicKlineFeedUpdate accepted = fixture.Feed.Accept(envelope);
            Assert.Equal(BinanceKlineIngestionStatus.Accepted, accepted.Status);
            Assert.Null(journal.Read(streamId).Checkpoint);
        }

        KlineHandler rejectingHandler = new(CreateRestBars(null), true);
        using HttpClient recoveryHttpClient = new(rejectingHandler);
        BinancePublicRestClient recoveryRestClient = new(recoveryHttpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")),
            new FixedTimeProvider(WarmupAt));
        using SqliteNativeBarInputLedger reopenedLedger =
            SqliteNativeBarInputLedger.Open(inputDatabase.Path);
        using SqliteSignalJournalStore reopenedJournal =
            SqliteSignalJournalStore.Open(journalDatabase.Path);
        NativePublicKlineFeed recoveredFeed = NativePublicKlineFeed.RestoreFromLedger(
            recoveryRestClient, "BTCUSDT", profile, reopenedLedger,
            new FixedTimeProvider(WarmupAt));
        using SignalOnlyInstrumentConsumer recovered = new("BTCUSDT", profile,
            policies, recoveredFeed, reopenedLedger, reopenedJournal);

        SignalJournalSnapshot recoveredSnapshot = reopenedJournal.Read(streamId);
        NativeBarInputLedgerReceipt triggerReceipt = Assert.Single(
            reopenedLedger.Read(streamId).Receipts, receipt =>
                receipt.EventId == eventId
                && receipt.Status == NativeBarInputReceiptStatus.Accepted
                && receipt.TriggerEventId == eventId);
        NativePublicKlineEvaluation replayed = Assert.IsType<NativePublicKlineEvaluation>(
            recoveredFeed.ReplayDurableReceipt(triggerReceipt).Update.Evaluation);
        AssertDurableOutcome(replayed, recoveredSnapshot, eventId);
        Assert.NotNull(recoveredSnapshot.Checkpoint);
        Assert.Empty(rejectingHandler.Requests);
    }

    [Fact]
    public async Task SignalOnlyConfigurationRejectsPrivateTransportBeforeOpeningStores()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        SignalOnlyConfiguration configuration = new(["btcusdt"],
            inputDatabase.Path, journalDatabase.Path,
            CreateProfile(1, 1, TimeSpan.FromHours(3)), CreateScenarioPolicies());
        JsonObject root = JsonNode.Parse(configuration.ToJson())!.AsObject();
        root["privateTransport"] = "enabled";
        string configPath = Path.Combine(Path.GetTempPath(),
            $"tradingbot-signal-only-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configPath, root.ToJsonString(),
            TestContext.Current.CancellationToken);

        try
        {
            using StringWriter output = new();
            using StringWriter error = new();
            int result = await SignalOnlyCommand.RunAsync(
                ["signal-only", "--config", configPath], output, error,
                TestContext.Current.CancellationToken);

            Assert.Equal(2, result);
            Assert.Contains("invalid public configuration", error.ToString(),
                StringComparison.Ordinal);
            Assert.False(File.Exists(inputDatabase.Path));
            Assert.False(File.Exists(journalDatabase.Path));
            Assert.Throws<JsonException>(() =>
                SignalOnlyConfiguration.Parse(root.ToJsonString()));
        }
        finally
        {
            File.Delete(configPath);
        }
    }

    [Fact]
    public void MultiSymbolConfigurationKeepsExplicitWidthsIsolatedAndRoundTrips()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration source = CreateProfile(1, 1, TimeSpan.FromHours(3));
        PublicSignalProfileConfiguration profile = new(source.FormatVersion,
            "multi-symbol-test-v1", source.Setup, source.Context, source.Indicators,
            new PublicSignalUniverseConfiguration("multi-symbol-test-v1", 1, 2));
        Dictionary<string, decimal> widths = new(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = 0.1m,
            ["1000PEPEUSDT"] = 0.0000001m
        };
        SignalOnlyConfiguration original = new(["BTCUSDT", "1000PEPEUSDT"],
            inputDatabase.Path, journalDatabase.Path, profile, CreateScenarioPolicies(), widths);
        widths["BTCUSDT"] = 9m;

        SignalOnlyConfiguration restored = SignalOnlyConfiguration.Parse(original.ToJson());

        Assert.Equal(SignalOnlyConfiguration.PerSymbolWidthFormatVersion, restored.FormatVersion);
        Assert.Equal(0.1m, restored.ProfileForSymbol("BTCUSDT").Indicators!.BoundaryMinimumChannelWidth);
        Assert.Equal(0.0000001m,
            restored.ProfileForSymbol("1000PEPEUSDT").Indicators!.BoundaryMinimumChannelWidth);
        Assert.Equal(profile.Indicators!.ChannelWidthMultiplier,
            restored.ProfileForSymbol("1000PEPEUSDT").Indicators!.ChannelWidthMultiplier);
        Assert.Throws<ArgumentException>(() => restored.ProfileForSymbol("ETHUSDT"));
    }

    [Fact]
    public void MultiLaneConfigurationRequiresCompletePolicyAndPreservesLegacyFormats()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        SignalMultiLanePolicy policy = new FixtureMultiLaneSource("confirmed").Policy;
        SignalOnlyConfiguration configuration = new(["BTCUSDT"], inputDatabase.Path,
            journalDatabase.Path, CreateProfile(1, 1, TimeSpan.FromHours(3)),
            CreateScenarioPolicies(), new Dictionary<string, decimal> { ["BTCUSDT"] = 0.1m },
            policy);
        SignalOnlyConfiguration restored = SignalOnlyConfiguration.Parse(configuration.ToJson());
        Assert.Equal(SignalOnlyConfiguration.MultiLaneFormatVersion, restored.FormatVersion);
        Assert.Equal(policy, restored.MultiLanePolicy);

        JsonObject missing = JsonNode.Parse(configuration.ToJson())!.AsObject();
        missing.Remove("multiLanePolicy");
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(missing.ToJsonString()));
        JsonObject wrongVersion = JsonNode.Parse(configuration.ToJson())!.AsObject();
        wrongVersion["formatVersion"] = SignalOnlyConfiguration.PerSymbolWidthFormatVersion;
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(wrongVersion.ToJsonString()));
    }

    [Fact]
    public void MultiTimeframeConfigurationKeepsUniqueProfileStreamsAndRejectsDuplicates()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        SignalOnlyConfiguration baseline = new(["BTCUSDT"], inputDatabase.Path,
            journalDatabase.Path, CreateProfile(1, 1, TimeSpan.FromHours(8)),
            CreateScenarioPolicies(), new Dictionary<string, decimal> { ["BTCUSDT"] = 0.1m },
            new FixtureMultiLaneSource("confirmed").Policy);
        JsonObject root = JsonNode.Parse(baseline.ToJson())!.AsObject();
        root["formatVersion"] = SignalOnlyConfiguration.MultiTimeframeFormatVersion;
        JsonArray profiles = [];
        foreach ((string setup, string context) in new[] { ("30m", "1h"), ("1h", "4h"), ("5m", "15m") })
        {
            profiles.Add(new JsonObject
            {
                ["profile"] = JsonNode.Parse(CoreJsonSerializer.Serialize(CreateProfile(1, 1,
                    TimeSpan.FromHours(8), setupTimeframe: setup, contextTimeframe: context))),
                ["scenarioPolicies"] = JsonNode.Parse(CoreJsonSerializer.Serialize(CreateScenarioPolicies()))
            });
        }
        root["additionalProfiles"] = profiles;

        SignalOnlyConfiguration configuration = SignalOnlyConfiguration.Parse(root.ToJsonString());
        SignalOnlyConfiguration restored = SignalOnlyConfiguration.Parse(configuration.ToJson());
        Assert.Equal(SetupTimeframes,
            restored.ProfilesForSymbol("BTCUSDT").Select(item => item.Profile.Setup!.Timeframe));
        Assert.Equal(TimeframeStreamIds, restored.StreamIds());
        Assert.All(restored.ProfilesForSymbol("BTCUSDT"),
            item => Assert.Equal(0.1m, item.Profile.Indicators!.BoundaryMinimumChannelWidth));
        profiles.Add(profiles[0]!.DeepClone());
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(root.ToJsonString()));
    }

    [Fact]
    public void MultiSymbolConfigurationRejectsMissingOrInvalidWidths()
    {
        using TemporaryLedger inputDatabase = new();
        using TemporaryLedger journalDatabase = new();
        PublicSignalProfileConfiguration source = CreateProfile(1, 1, TimeSpan.FromHours(3));
        PublicSignalProfileConfiguration profile = new(source.FormatVersion,
            "multi-symbol-test-v1", source.Setup, source.Context, source.Indicators,
            new PublicSignalUniverseConfiguration("multi-symbol-test-v1", 1, 2));
        Assert.Throws<ArgumentException>(() => new SignalOnlyConfiguration(
            ["BTCUSDT", "ETHUSDT"], inputDatabase.Path, journalDatabase.Path,
            profile, CreateScenarioPolicies(), new Dictionary<string, decimal>
            {
                ["BTCUSDT"] = 0.1m
            }));
        Assert.Throws<ArgumentException>(() => new SignalOnlyConfiguration(
            ["BTCUSDT", "ETHUSDT"], inputDatabase.Path, journalDatabase.Path,
            profile, CreateScenarioPolicies(), new Dictionary<string, decimal>
            {
                ["BTCUSDT"] = 0.1m,
                ["ETHUSDT"] = 0m
            }));
    }

    [Fact]
    public void SignalOnlyCompositionHasNoPrivateOrExecutionDependencies()
    {
        string[] forbiddenNames =
        [
            "Private", "Signer", "Executor", "Risk", "Authorization",
            "OrderIntent", "Position", "Portfolio"
        ];
        Type[] roots = [typeof(SignalOnlyCommand), typeof(SignalOnlyInstrumentConsumer),
            typeof(SignalOnlyBoundedPreflight), typeof(SignalOnlyBoundedRun)];
        Type[] implementationTypes = roots.Concat(roots.SelectMany(type =>
            type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))).ToArray();
        Type[] dependencyTypes = implementationTypes.SelectMany(DeclaredTypes)
            .SelectMany(ExpandType).ToArray();

        Assert.DoesNotContain(dependencyTypes, type => forbiddenNames.Any(name =>
            type.Name.Contains(name, StringComparison.Ordinal)));
    }

    private static IEnumerable<Type> DeclaredTypes(Type type)
    {
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        return type.GetFields(flags).Select(static field => field.FieldType)
            .Concat(type.GetProperties(flags).Select(static property => property.PropertyType))
            .Concat(type.GetConstructors(flags).SelectMany(static constructor =>
                constructor.GetParameters().Select(static parameter => parameter.ParameterType)))
            .Concat(type.GetMethods(flags).SelectMany(static method =>
                new[] { method.ReturnType }.Concat(method.GetParameters()
                    .Select(static parameter => parameter.ParameterType))));
    }

    private static IEnumerable<Type> ExpandType(Type type)
    {
        if (type.HasElementType && type.GetElementType() is { } elementType)
        {
            foreach (Type element in ExpandType(elementType))
            {
                yield return element;
            }
        }

        yield return type;
        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                foreach (Type nested in ExpandType(argument))
                {
                    yield return nested;
                }
            }
        }
    }

    private static void AssertDurableOutcome(NativePublicKlineEvaluation evaluation,
        SignalJournalSnapshot snapshot, string sourceEventId)
    {
        Assert.NotNull(snapshot.Checkpoint);
        LaneASetupObservationProjection projection = evaluation.LaneA.SetupObservations;
        List<string> confirmedInputs = [];
        Add(projection.BoundaryLongStatus, SetupType.BoundaryRejection, Direction.Long);
        Add(projection.BoundaryShortStatus, SetupType.BoundaryRejection, Direction.Short);
        Add(projection.CenterRetestLongStatus, SetupType.CenterRetest, Direction.Long);
        Add(projection.CenterRetestShortStatus, SetupType.CenterRetest, Direction.Short);
        if (confirmedInputs.Count == 0)
        {
            string expectedCode = projection.IsComplete
                ? "no-confirmed-setup" : "signal-evaluation-unknown";
            Assert.Contains(snapshot.Diagnostics, diagnostic =>
                diagnostic.InputEventId == sourceEventId && diagnostic.Code == expectedCode);
            return;
        }

        Assert.NotNull(snapshot.ScenarioSnapshot);
        foreach (string inputEventId in confirmedInputs)
        {
            Assert.True(snapshot.ScenarioSnapshot.ProcessedInputs.Any(input =>
                    input.EventId == inputEventId)
                || snapshot.Diagnostics.Any(diagnostic =>
                    diagnostic.InputEventId == inputEventId));
        }

        void Add(LaneASetupObservationStatus status, SetupType family,
            Direction direction)
        {
            if (status == LaneASetupObservationStatus.Confirmed)
            {
                confirmedInputs.Add(
                    $"scenario-confirm:{sourceEventId}:{family}:{direction}");
            }
        }
    }

    private static SignalScenarioPolicySet CreateScenarioPolicies() => new(
        SignalScenarioPolicySet.CurrentFormatVersion,
        new SignalScenarioExpiryPolicy(SignalScenarioExpiryPolicy.CurrentFormatVersion,
            "signal-only-expiry-v1", TimeSpan.FromHours(24)),
        new SignalScenarioRearmPolicy(SignalScenarioRearmPolicy.CurrentFormatVersion,
            "signal-only-rearm-v1", TimeSpan.Zero, true),
        new SignalScenarioInvalidationPolicy(
            SignalScenarioInvalidationPolicy.CurrentFormatVersion,
            "signal-only-invalidation-v1", true, true));


    private static async Task<FeedFixture> CreateFixtureAsync(int setupSeedBars = 1,
        int setupWarmupBars = 1, int? missingSetupIndex = null,
        TimeSpan? maximumAge = null, string? ledgerPath = null,
        bool rejectRestRequests = false,
        string priceContextVersion = PriceContextFeatureCalculator.CurrentAlgorithmVersion)
    {
        FixedTimeProvider timeProvider = new(WarmupAt);
        BinanceKline[] bars = CreateRestBars(missingSetupIndex);
        KlineHandler handler = new(bars, rejectRestRequests);
        HttpClient httpClient = new(handler);
        BinancePublicRestClient rest = new(httpClient,
            new BinanceRestOptions(new Uri("https://fixture.test")), timeProvider);
        PublicSignalProfileConfiguration profile = CreateProfile(setupSeedBars,
            setupWarmupBars, maximumAge ?? TimeSpan.FromHours(3), priceContextVersion: priceContextVersion);
        SqliteNativeBarInputLedger? ledger = ledgerPath is null
            ? null : SqliteNativeBarInputLedger.Open(ledgerPath);
        NativePublicKlineFeed feed = ledger is null
            ? await NativePublicKlineFeed.WarmupAsync(rest, "BTCUSDT", profile, timeProvider)
            : await NativePublicKlineFeed.WarmupAsync(rest, "BTCUSDT", profile, ledger,
                timeProvider);
        return new FeedFixture(feed, handler, httpClient, ledger);
    }

    private static PublicSignalProfileConfiguration CreateProfile(int setupSeedBars,
        int setupWarmupBars, TimeSpan maximumAge, int htfSlowPeriodBars = 1,
        DateTimeOffset? contextHistoryStart = null, int channelCenterPeriodBars = 1,
        string priceContextVersion = PriceContextFeatureCalculator.CurrentAlgorithmVersion,
        string setupTimeframe = "15m", string contextTimeframe = "1h",
        PriceContextAtrMode atrMode = PriceContextAtrMode.Sma, int atrPeriodBars = 1)
    {
        PublicSignalTimeframeConfiguration Timeframe(string timeframe, int seedBars,
            int warmupBars, DateTimeOffset? historyStart = null) => new(timeframe,
            PublicSignalDataSource.BinanceUsdMNativeKlines,
            "binance-usdm-native-kline-v1", historyStart ?? HistoryStart, "history-v1",
            seedBars, "seed-v1", warmupBars, "warmup-v1", "freshness-v1",
            maximumAge, maximumAge);

        PublicSignalIndicatorConfiguration indicators = new(
            priceContextVersion: priceContextVersion,
            featureQualityVersion: FeatureQualityEvaluation.CurrentAlgorithmVersion,
            setupFamilyVersion: "lane-a-v1", pivotLeftBars: 1, pivotRightBars: 1,
            atrPeriodBars: atrPeriodBars, atrMode: atrMode,
            atrValueUnit: PublicSignalValueUnit.Price,
            channelCenterKind: PriceContextChannelCenterKind.Ema,
            channelCenterPeriodBars: channelCenterPeriodBars,
            hlc3SmoothingKind: PriceContextMovingAverageKind.Ema,
            channelCenterValueUnit: PublicSignalValueUnit.Price,
            channelWidthKind: PriceContextChannelWidthKind.Atr,
            channelWidthPeriodBars: atrPeriodBars, channelWidthMultiplier: 1m,
            channelWidthValueUnit: PublicSignalValueUnit.Price,
            channelWidthMultiplierUnit: PublicSignalMultiplierUnit.Dimensionless,
            levelBufferMultiplier: 1m,
            levelBufferMultiplierUnit: PublicSignalMultiplierUnit.Dimensionless,
            htfFastPeriodBars: 1, htfSlowPeriodBars: htfSlowPeriodBars,
            htfMovingAverageKind: PriceContextMovingAverageKind.Ema,
            htfConfirmationBars: 1,
            htfMovingAverageValueUnit: PublicSignalValueUnit.Price,
            boundaryMinimumChannelWidth: 1m,
            boundaryMinimumChannelWidthUnit: PublicSignalValueUnit.Price);
        return new PublicSignalProfileConfiguration(setupTimeframe == "15m" ? 1 : 2,
            setupTimeframe == "15m" ? "test-profile-v1" : $"test-profile-{setupTimeframe}-{contextTimeframe}",
            Timeframe(setupTimeframe, setupSeedBars, setupWarmupBars),
            Timeframe(contextTimeframe, 1, 1, contextHistoryStart), indicators,
            new PublicSignalUniverseConfiguration("test-universe-v1", 1, 1));
    }

    private static BinanceKline[] CreateRestBars(int? missingSetupIndex,
        DateTimeOffset? contextHistoryStart = null)
    {
        List<BinanceKline> bars = [];
        for (int index = 0; index <= 12; index++)
        {
            if (index != missingSetupIndex)
            {
                bars.Add(CreateKline(HistoryStart.AddMinutes(15 * index), "15m",
                    HistoryStart.AddMinutes(15 * index + 15) <= WarmupAt,
                    low: index == 11 ? 80m : 90m + index));
            }
        }

        DateTimeOffset contextStart = contextHistoryStart ?? HistoryStart;
        for (int index = 0; index <= 4; index++)
        {
            DateTimeOffset openTime = contextStart.AddHours(index);
            bars.Add(CreateKline(openTime, "1h",
                openTime.AddHours(1) <= WarmupAt));
        }

        return [.. bars];
    }

    private static BinanceKline CreateKline(DateTimeOffset openTime, string timeframe,
        bool isClosed, decimal? low = null, decimal? openOverride = null,
        decimal? highOverride = null, decimal? closeOverride = null)
    {
        if (!PublicSignalTimeframes.TryGetDurationMilliseconds(timeframe, out long duration))
        {
            throw new ArgumentOutOfRangeException(nameof(timeframe));
        }
        long openMilliseconds = openTime.ToUnixTimeMilliseconds();
        decimal open = openOverride
            ?? 100m + (decimal)(openTime - HistoryStart).TotalMinutes / 100m;
        decimal close = closeOverride ?? open + 0.5m;
        decimal high = highOverride ?? Math.Max(open, close) + 1m;
        decimal minimum = low ?? open - 1m;
        return new BinanceKline(openMilliseconds, open, high,
            Math.Min(minimum, Math.Min(open, close)), close, 10m,
            checked(openMilliseconds + duration - 1),
            1000m, 10, 5m, 500m, "0", timeframe, isClosed);
    }

    private static BinanceStreamEnvelope CreateEnvelope(BinanceKline kline,
        DateTimeOffset availability)
    {
        long eventTime = kline.CloseTimeMilliseconds + 1_001;
        DateTimeOffset received = availability.AddMilliseconds(-1);
        BinanceKlineEvent payload = new("BTCUSDT", eventTime, kline,
            new BinanceSubscription("BTCUSDT", BinanceWebSocketEventKind.Kline,
                kline.Timeframe).StreamName);
        return new BinanceStreamEnvelope("fixture-session", 0, payload,
            new UtcTimestamp(received), new UtcTimestamp(availability),
            new UtcTimestamp(DateTimeOffset.FromUnixTimeMilliseconds(eventTime)), "{}");
    }

    private static string StreamKline(DateTimeOffset open, string timeframe,
        bool closed, DateTimeOffset eventTime)
    {
        long start = open.ToUnixTimeMilliseconds();
        if (!PublicSignalTimeframes.TryGetDurationMilliseconds(timeframe, out long duration))
        {
            throw new ArgumentOutOfRangeException(nameof(timeframe));
        }
        long end = checked(start + duration - 1);
        long eventMilliseconds = eventTime.ToUnixTimeMilliseconds();
        return $"{{\"e\":\"kline\",\"E\":{eventMilliseconds},\"s\":\"BTCUSDT\",\"k\":{{\"t\":{start},\"T\":{end},\"s\":\"BTCUSDT\",\"i\":\"{timeframe}\",\"f\":1,\"L\":2,\"o\":\"100\",\"c\":\"101\",\"h\":\"102\",\"l\":\"99\",\"v\":\"1\",\"n\":2,\"x\":{closed.ToString().ToLowerInvariant()},\"q\":\"100\",\"V\":\"0.5\",\"Q\":\"50\",\"B\":\"0\"}}}}";
    }

    private sealed class ScriptedPublicTransport(IEnumerable<string> frames, Action<string>? onSend = null)
        : IBinanceWebSocketTransport
    {
        private readonly Queue<string> _frames = new(frames);
        public WebSocketState State { get; private set; } = WebSocketState.None;

        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            State = WebSocketState.Open;
            return Task.CompletedTask;
        }

        public Task SendAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            onSend?.Invoke(Encoding.UTF8.GetString(payload.Span));
            return Task.CompletedTask;
        }

        public Task<BinanceWebSocketReceiveResult> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (_frames.TryDequeue(out string? frame))
            {
                return Task.FromResult(new BinanceWebSocketReceiveResult(
                    WebSocketMessageType.Text, Encoding.UTF8.GetBytes(frame), true));
            }
            State = WebSocketState.Closed;
            return Task.FromResult(new BinanceWebSocketReceiveResult(
                WebSocketMessageType.Close, [], true));
        }

        public Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription,
            CancellationToken cancellationToken)
        {
            State = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public void Abort() => State = WebSocketState.Aborted;
        public void Dispose() => State = WebSocketState.Closed;
    }

    private static string Query(Uri uri, string name) => uri.Query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(pair => pair.Split('=', 2))
        .Where(pair => Uri.UnescapeDataString(pair[0]) == name)
        .Select(pair => Uri.UnescapeDataString(pair[1]))
        .Single();

    private sealed class FixtureMultiLaneSource(string mode) : ISignalMultiLaneSource
    {
        private static readonly InstrumentId Instrument = new("BTCUSDT");

        public SignalMultiLanePolicy Policy { get; } = new(
            SignalMultiLanePolicy.CurrentAlgorithmVersion, TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(10),
            new LaneCFeatureConfiguration("lane-c-formulas-v1", TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 1, 10));

        public SignalMultiLaneInput Capture(Direction direction, UtcTimestamp earliestDecisionAt)
        {
            UtcTimestamp decision = new(earliestDecisionAt.Value.AddMilliseconds(1));
            if (mode == "unknown")
            {
                return new SignalMultiLaneInput(Instrument, direction, decision, Policy,
                    null, null, null, null, null);
            }

            UtcTimestamp previousTime = new(decision.Value.AddSeconds(-60));
            UtcTimestamp currentTime = new(decision.Value.AddSeconds(-1));
            SignalMarkPriceObservation previousMark = Mark("mark-before", 100m, previousTime);
            SignalMarkPriceObservation currentMark = Mark("mark-current",
                mode == "veto" ? 99m : 101m, currentTime);
            SignalOpenInterestMarkSample previous = new(Interest("oi-before", 100m,
                previousTime, 0), previousMark);
            SignalOpenInterestMarkSample current = new(Interest("oi-current", 110m,
                currentTime, 1), currentMark);
            CaptureEnvelope[] records =
            [
                Book(0, 100, new UtcTimestamp(decision.Value.AddSeconds(-2))),
                Book(1, 101, currentTime),
                CaptureEnvelope.FromMarketEvent("fixture", 2,
                    new Trade("trade", Instrument, currentTime, new Price(100m),
                        new Quantity(1m), TradeSide.Buy), currentTime, currentTime, 2,
                    new CaptureProvenance("fixture", "trade", "session", "trade",
                        $"{{\"E\":{currentTime.Value.ToUnixTimeMilliseconds()}}}",
                        new ImmutableValueList<string>([]), null, 2))
            ];
            LaneCFeatureInput history = new(Instrument, records,
                new CausalEventCursor(decision, 2), "synthetic-fixture");
            return new SignalMultiLaneInput(Instrument, direction, decision, Policy,
                previous, current, currentMark, previousTime, history);
        }

        private static SignalMarkPriceObservation Mark(string id, decimal price,
            UtcTimestamp time) => new("fixture-mark", "session", id, Instrument,
                new Price(price), 0.001m, time, time, time, 0);

        private static LaneBOpenInterestObservation Interest(string id, decimal value,
            UtcTimestamp time, long sequence) => new("fixture-oi",
                new OIUpdate(id, Instrument, time, value), "fixture-quantity", "fixture",
                time, time, sequence);

        private static CaptureEnvelope Book(long sequence, long updateId, UtcTimestamp time) =>
            CaptureEnvelope.FromMarketEvent("fixture", sequence,
                new BookDelta($"book-{updateId}", Instrument, time,
                    [new BookLevel(new Price(99m), new Quantity(4m))],
                    [new BookLevel(new Price(101m), new Quantity(1m))]), time, time, sequence,
                new CaptureProvenance("fixture", "depth", "session", $"book-{updateId}", null,
                    new ImmutableValueList<string>([]), new CaptureDepthMetadata(updateId, updateId,
                        null, 1, true), sequence));
    }

    private sealed class FixtureContextMultiLaneSource : ISignalMultiLaneSource, ISignalMarketContextSource
    {
        private readonly FixtureMultiLaneSource _inner = new("confirmed");
        public SignalMultiLanePolicy Policy => _inner.Policy;
        public SignalMultiLaneInput Capture(Direction direction, UtcTimestamp earliestDecisionAt) =>
            _inner.Capture(direction, earliestDecisionAt);
        public SignalObservedPoc CapturePoc(UtcTimestamp asOf, decimal binSize) =>
            SignalMarketContextCalculator.CalculatePoc(asOf, Policy.Microstructure.Window, binSize,
                new UtcTimestamp(asOf.Value.AddMinutes(-1)),
                [new SignalContextTrade(100m, 1m, asOf.Value.AddSeconds(-1),
                    asOf.Value.AddSeconds(-1), asOf.Value.AddSeconds(-1))]);
        public SignalObservedLiquidation CaptureLiquidation(UtcTimestamp asOf)
        {
            UtcTimestamp observed = new(asOf.Value.AddSeconds(-1));
            return new SignalObservedLiquidation("fixture-liquidation", TradeSide.Sell, 2m, 99m,
                observed, observed, observed, observed);
        }
    }

    private sealed class CapturingTelegramHandler : HttpMessageHandler
    {
        public string Message { get; private set; } = string.Empty;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using JsonDocument body = JsonDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken));
            Message = body.RootElement.GetProperty("text").GetString()!;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":41}}",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FeedFixture(NativePublicKlineFeed feed, KlineHandler handler,
        HttpClient httpClient, SqliteNativeBarInputLedger? ledger) : IDisposable
    {
        public NativePublicKlineFeed Feed { get; } = feed;
        public KlineHandler Handler { get; } = handler;

        public void Dispose()
        {
            ledger?.Dispose();
            httpClient.Dispose();
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class KlineHandler(IReadOnlyList<BinanceKline> bars,
        bool rejectRequests, int maxRowsPerResponse = int.MaxValue, int timeouts = 0,
        CancellationTokenSource? cancel = null) : HttpMessageHandler
    {
        private readonly List<BinanceKline> _bars = [.. bars];
        private int _timeoutsRemaining = timeouts;

        public List<Uri> Requests { get; } = [];

        public void Add(BinanceKline kline) => _bars.Add(kline);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            Requests.Add(uri);
            if (_timeoutsRemaining > 0)
            {
                _timeoutsRemaining--;
                cancel?.Cancel();
                throw new TaskCanceledException("fixture timeout");
            }
            if (rejectRequests)
            {
                throw new InvalidOperationException("Unexpected REST history request.");
            }

            string interval = Query(uri, "interval");
            long start = long.Parse(Query(uri, "startTime"), CultureInfo.InvariantCulture);
            long end = long.Parse(Query(uri, "endTime"), CultureInfo.InvariantCulture);
            int limit = int.Parse(Query(uri, "limit"), CultureInfo.InvariantCulture);
            object?[][] rows = _bars.Where(bar => bar.Timeframe == interval
                    && bar.OpenTimeMilliseconds >= start && bar.OpenTimeMilliseconds <= end)
                .OrderBy(static bar => bar.OpenTimeMilliseconds)
                .Take(Math.Min(limit, maxRowsPerResponse))
                .Select(static bar => new object?[]
                {
                    bar.OpenTimeMilliseconds,
                    bar.Open.ToString(CultureInfo.InvariantCulture),
                    bar.High.ToString(CultureInfo.InvariantCulture),
                    bar.Low.ToString(CultureInfo.InvariantCulture),
                    bar.Close.ToString(CultureInfo.InvariantCulture),
                    bar.Volume.ToString(CultureInfo.InvariantCulture),
                    bar.CloseTimeMilliseconds,
                    bar.QuoteAssetVolume.ToString(CultureInfo.InvariantCulture),
                    bar.TradeCount,
                    bar.TakerBuyBaseVolume.ToString(CultureInfo.InvariantCulture),
                    bar.TakerBuyQuoteVolume.ToString(CultureInfo.InvariantCulture),
                    bar.Ignore
                }).ToArray();
            string json = JsonSerializer.Serialize(rows);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TemporaryLedger : IDisposable
    {
        public TemporaryLedger() => Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"tradingbot-feed-{Guid.NewGuid():N}.sqlite");

        public string Path { get; }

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
