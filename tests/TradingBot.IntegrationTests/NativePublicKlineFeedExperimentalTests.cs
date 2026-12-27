using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    private static readonly string[] ExperimentalSymbols =
    [
        "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT",
        "DOGEUSDT", "ADAUSDT", "AVAXUSDT", "LINKUSDT", "LTCUSDT",
        "BCHUSDT", "DOTUSDT", "NEARUSDT", "SUIUSDT", "APTUSDT",
        "TRXUSDT", "AAVEUSDT", "UNIUSDT", "FILUSDT", "ETCUSDT"
    ];
    private static readonly string[] CompressionExperimentalTimeframes = ["1h"];

    [Theory]
    [InlineData("1h", 60, false, 5)]
    [InlineData("1h", 60, true, 5)]
    [InlineData("30m", 30, false, 3)]
    [InlineData("30m", 30, true, 3)]
    public async Task ExperimentalExitsShareOneEntryRecoverIndependentlyAndKeepProtection(
        string timeframe, int minutes, bool shortSide, int policyCount)
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes, shortSide);
        await fixture.Consumer.CaptureExperimentalMarketStateAsync(TestContext.Current.CancellationToken);
        SignalJournalSnapshot warm = fixture.Journal.Read(fixture.StreamId);
        Assert.Empty(warm.Signals);
        SignalJournalDiagnostic market = Assert.Single(warm.Diagnostics);
        Assert.NotNull(market.BoberFeatures?.KemadAtr);
        Assert.NotNull(market.BoberFeatures?.AtrMtr);
        Assert.Equal(timeframe == "1h" ? "4h" : "1h", market.MarketState!.HigherTimeframe);
        Assert.Equal("regime-policy-unknown", market.MarketState.LocalRegime.UnknownReason);
        Assert.Null(Assert.Single(market.SavedCharts!).SignalId);

        await fixture.AcceptAsync(145, 100m, shortSide ? 101m : 104m,
            shortSide ? 79m : 98m, shortSide ? 90m : 101m, 30m);
        SignalJournalSnapshot entry = fixture.Journal.Read(fixture.StreamId);
        SignalJournalSignal signal = Assert.Single(entry.Signals);
        SignalScenarioProjectionSnapshot entryState = entry.ScenarioSnapshot!;
        Assert.Equal(policyCount, entryState.ExitScenarioStates.Count);
        Assert.All(entryState.ExitScenarioStates, item =>
        {
            Assert.Equal(signal.Signal.Identity.SignalId, item.Data.SignalId);
            Assert.Equal(shortSide ? 102m : 98m, item.Data.InitialStop);
            Assert.Equal(item.Data.InitialStop, item.Data.CurrentStop);
            Assert.Equal(SignalExitScenarioState.Active, item.Data.State);
        });
        Assert.Single(entry.Outbox);
        Assert.Equal(SignalScenarioEventKind.AlertCreated, entry.Outbox[0].ScenarioEvent.Kind);
        string chart = ReadSavedChart(fixture, entry.Diagnostics.Last(item => item.Code == "experimental-signal-entry"));
        Assert.Contains("data-event-id", chart, StringComparison.Ordinal);
        Assert.Contains("EXPERIMENTAL", chart, StringComparison.Ordinal);
        Assert.Contains("Initial protective SL", chart, StringComparison.Ordinal);

        using TemporaryLedger deliveryDatabase = new();
        using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        ExperimentalTelegramHandler telegram = new();
        using HttpClient http = new(telegram);
        TelegramOutboxDeliveryService sender = new(fixture.Journal, delivery, http,
            SignalOutboxDeliveryPolicy.Default, "12345:synthetic-fixture-not-a-credential", "-1000000000",
            new FixedTimeProvider(HistoryStart.AddMinutes(146 * minutes).AddSeconds(3)), fixture.ChartDirectory);
        Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged,
            (await sender.DispatchNextAsync(fixture.StreamId, TestContext.Current.CancellationToken))!.Status);
        Assert.Null(await sender.DispatchNextAsync(fixture.StreamId, TestContext.Current.CancellationToken));
        Assert.Single(telegram.Messages);
        Assert.Contains("Entry reference", telegram.Messages[0], StringComparison.Ordinal);
        Assert.Contains("Alternative exits", telegram.Messages[0], StringComparison.Ordinal);

        await fixture.AcceptAsync(146, shortSide ? 90m : 101m, shortSide ? 101m : 103m,
            shortSide ? 79m : 99m, shortSide ? 80m : 102m, 10m);
        SignalJournalSnapshot target = fixture.Journal.Read(fixture.StreamId);
        SignalExitScenarioData fixedExit = Assert.Single(target.ScenarioSnapshot!.ExitScenarioStates,
            item => item.Data.PolicyKey == "fixed-target").Data;
        Assert.Equal(SignalExitScenarioState.Closed, fixedExit.State);
        Assert.True(fixedExit.GrossPriceReturnPercent > fixedExit.NetBasePercent);
        Assert.True(fixedExit.NetBasePercent > fixedExit.NetElevatedPercent);
        Assert.True(fixedExit.NetElevatedPercent > fixedExit.NetStressPercent);
        Assert.Equal(policyCount - 1, target.ScenarioSnapshot.ExitScenarioStates.Count(
            item => item.Data.State == SignalExitScenarioState.Active));
        string durable = CoreJsonSerializer.Serialize(target.ScenarioSnapshot);
        fixture.Restart();
        Assert.Equal(durable, CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot));
        await fixture.AcceptAsync(146, shortSide ? 90m : 101m, shortSide ? 101m : 103m,
            shortSide ? 79m : 99m, shortSide ? 80m : 102m, 10m);
        Assert.Equal(durable, CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot));
        await fixture.AcceptAsync(147, shortSide ? 90m : 101m, shortSide ? 103m : 102m,
            shortSide ? 80m : 97m, shortSide ? 95m : 100m, 10m);
        SignalJournalSnapshot stopped = fixture.Journal.Read(fixture.StreamId);
        Assert.Single(stopped.Signals);
        Assert.All(stopped.ScenarioSnapshot!.ExitScenarioStates, item =>
        {
            Assert.Equal(SignalExitScenarioState.Closed, item.Data.State);
            Assert.Equal(shortSide ? 102m : 98m, item.Data.InitialStop);
            Assert.True(shortSide ? item.Data.CurrentStop <= item.Data.InitialStop
                : item.Data.CurrentStop >= item.Data.InitialStop);
            Assert.NotNull(item.Data.TerminalReason);
            Assert.False(item.Data.ActualExecutionObserved);
        });
        Assert.Equal(fixedExit, Assert.Single(stopped.ScenarioSnapshot.ExitScenarioStates,
            item => item.Data.PolicyKey == "fixed-target").Data);
        Assert.Single(stopped.Outbox, item => item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated);
        TelegramOutboxDeliveryService restoredSender = new(fixture.Journal, delivery, http,
            SignalOutboxDeliveryPolicy.Default, "12345:synthetic-fixture-not-a-credential", "-1000000000",
            new FixedTimeProvider(HistoryStart.AddMinutes(148 * minutes).AddSeconds(3)), fixture.ChartDirectory);
        for (int index = 1; index < stopped.Outbox.Count; index++)
            Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged,
                (await restoredSender.DispatchNextAsync(fixture.StreamId, TestContext.Current.CancellationToken))!.Status);
        Assert.Null(await restoredSender.DispatchNextAsync(fixture.StreamId, TestContext.Current.CancellationToken));
        Assert.Single(telegram.Messages, message => message.Contains("Entry reference", StringComparison.Ordinal));
        Assert.Contains(telegram.Messages, message => message.Contains("modeled net Base/Elevated/Stress", StringComparison.Ordinal));
        using JsonDocument view = JsonDocument.Parse(SignalOnlyJournalRenderer.RenderJson(fixture.StreamId, stopped));
        Assert.Equal(policyCount, view.RootElement.GetProperty("exitStatistics").GetArrayLength());
        Assert.All(view.RootElement.GetProperty("exitStatistics").EnumerateArray(), row =>
            Assert.Equal(1, row.GetProperty("confirmedOpportunities").GetInt32()));
    }

    [Theory]
    [InlineData("30m", 30, false)]
    [InlineData("30m", 30, true)]
    [InlineData("1h", 60, false)]
    [InlineData("1h", 60, true)]
    public async Task EarlyLocalReceiveClockCannotQuarantineIndependentExperimentalExits(string timeframe, int minutes, bool shortSide)
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes, shortSide);
        await fixture.AcceptAsync(145, 100m, shortSide ? 101m : 104m,
            shortSide ? 79m : 98m, shortSide ? 90m : 101m, 30m, TimeSpan.FromMilliseconds(-750));
        SignalJournalSnapshot entry = fixture.Journal.Read(fixture.StreamId);
        string signalId = Assert.Single(entry.Signals).Signal.Identity.SignalId;
        Assert.All(entry.ScenarioSnapshot!.ExitScenarioStates,
            item => Assert.True(item.Data.AvailabilityTime.Value >= item.Data.CreatedAt.Value));
        using JsonDocument entryRaw = JsonDocument.Parse(fixture.Ledger.Read(fixture.StreamId).Receipts[^1].PayloadJson);
        Assert.Equal(HistoryStart.AddMinutes(146 * minutes).AddMilliseconds(-750),
            entryRaw.RootElement.GetProperty("sourceMetadata").GetProperty("availabilityTime").GetProperty("value").GetDateTimeOffset());
        await fixture.AcceptAsync(146, shortSide ? 90m : 101m, shortSide ? 101m : 103m,
            shortSide ? 79m : 99m, shortSide ? 80m : 102m, 10m, TimeSpan.FromMilliseconds(-750));
        SignalJournalSnapshot advanced = fixture.Journal.Read(fixture.StreamId);
        Assert.All(advanced.ScenarioSnapshot!.ExitScenarioStates, item =>
        {
            Assert.Equal(signalId, item.Data.SignalId);
            Assert.True(item.Data.AvailabilityTime.Value >= item.Data.UpdatedAt.Value);
            Assert.Equal(shortSide ? 102m : 98m, item.Data.InitialStop);
        });
        Assert.Contains(advanced.ScenarioSnapshot.ExitScenarioStates, item => item.Data.State == SignalExitScenarioState.Active);
        Assert.Contains(advanced.ScenarioSnapshot.ExitScenarioStates, item => item.Data.State == SignalExitScenarioState.Closed);
        using JsonDocument raw = JsonDocument.Parse(fixture.Ledger.Read(fixture.StreamId).Receipts[^1].PayloadJson);
        DateTimeOffset sourceAvailability = raw.RootElement.GetProperty("sourceMetadata").GetProperty("availabilityTime").GetProperty("value").GetDateTimeOffset();
        Assert.Equal(HistoryStart.AddMinutes(147 * minutes).AddMilliseconds(-750), sourceAvailability);
        string durable = CoreJsonSerializer.Serialize(advanced.ScenarioSnapshot);
        fixture.Restart();
        await fixture.AcceptAsync(146, shortSide ? 90m : 101m, shortSide ? 101m : 103m,
            shortSide ? 79m : 99m, shortSide ? 80m : 102m, 10m, TimeSpan.FromMilliseconds(-750));
        SignalJournalSnapshot recovered = fixture.Journal.Read(fixture.StreamId);
        Assert.Equal(durable, CoreJsonSerializer.Serialize(recovered.ScenarioSnapshot));
        Assert.Single(recovered.Outbox, item => item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated);
    }

    [Theory]
    [InlineData("1h", 5)]
    [InlineData("30m", 3)]
    public async Task ExperimentalStopRetainsOpenScenariosAndRejectsFutureBoberEvidence(string timeframe, int policyCount)
    {
        int minutes = timeframe == "1h" ? 60 : 30;
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes, false);
        await fixture.AcceptAsync(145, 100m, 104m, 98m, 101m, 30m);
        await fixture.AcceptAsync(146, 101m, 101.5m, 99m, 101m, 10m);
        SignalJournalSnapshot before = fixture.Journal.Read(fixture.StreamId);
        Assert.Equal(policyCount, before.ScenarioSnapshot!.ExitScenarioStates.Count);
        Assert.All(before.ScenarioSnapshot.ExitScenarioStates, item =>
        {
            Assert.Equal(SignalExitScenarioState.Active, item.Data.State);
            Assert.Null(item.Data.ExitedAt);
            Assert.Null(item.Data.GrossPriceReturnPercent);
        });
        fixture.Restart();
        SignalJournalSnapshot restored = fixture.Journal.Read(fixture.StreamId);
        Assert.Equal(CoreJsonSerializer.Serialize(before.ScenarioSnapshot), CoreJsonSerializer.Serialize(restored.ScenarioSnapshot));
        ScreenerBar[] bars = fixture.Feed.SetupHistory.ToArray();
        BoberExitResearchPoint[] points = BoberExitResearch.Calculate(bars, []).ToArray();
        points[^1] = points[^1] with { AvailableAt = new(points[^1].AvailableAt.Value.AddHours(1)) };
        UtcTimestamp at = new(bars[^1].CloseTime.Value.AddHours(2));
        SignalScenarioInput input = SignalScenarioInput.Observe(fixture.StreamId,
            "synthetic-future-evidence-fixture", at, at, restored.Checkpoint!.StableSequence + 1);
        Assert.Throws<InvalidDataException>(() => SignalOnlyExitScenarioProjector.Advance(
            new SignalScenarioProjectionEngine(restored.ScenarioSnapshot!.Policies), restored.ScenarioSnapshot,
            input, restored.ScenarioSnapshot.Policies, bars, points,
            restored.Signals.ToDictionary(static item => item.Signal.Identity.SignalId, StringComparer.Ordinal)));
        Assert.Equal(CoreJsonSerializer.Serialize(before.ScenarioSnapshot),
            CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot));
    }

    [Theory]
    [InlineData("1h", 60)]
    [InlineData("30m", 30)]
    public async Task InitialExperimentalAnalysisIncludesHtfReceivedAfterSetupHistory(string timeframe, int minutes)
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes,
            false, advancingClock: true);
        await fixture.Consumer.CaptureExperimentalMarketStateAsync(TestContext.Current.CancellationToken);
        SignalJournalMarketState state = Assert.Single(fixture.Journal.Read(fixture.StreamId).Diagnostics).MarketState!;
        Assert.NotNull(state.HigherRegime.SourceEventId);
        Assert.Contains(fixture.Feed.ContextHistory, bar => bar.Bar.EventId == state.HigherRegime.SourceEventId);
        Assert.True(state.Cursor.AsOf.Value >= fixture.Feed.ContextHistory[^1].AvailabilityTime.Value);
    }

    private sealed class AdvancingCaptureClock(DateTimeOffset start) : TimeProvider
    {
        private int _calls;
        public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Interlocked.Increment(ref _calls));
    }

    [Fact]
    public void ExperimentalProfileUsesFrozenStrategiesWithoutAdditionalEntryFilters()
    {
        string root = TestRepositoryPaths.FindRoot();
        SignalOnlyConfiguration experimental = SignalOnlyConfiguration.Load(Path.Combine(root,
            "signal-only.experimental-local.example.json"));
        SignalOnlyConfiguration saved = SignalOnlyConfiguration.Load(Path.Combine(root,
            "configs/signal-only.flow-25.example.json"));
        Assert.Equal(ExperimentalSymbols, experimental.Symbols);
        Assert.Equal(20, experimental.StreamIds().Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(saved.PriceLevelsPolicy, experimental.PriceLevelsPolicy);
        Assert.Equal(saved.MultiLanePolicy, experimental.MultiLanePolicy);
        Assert.Equal(saved.ResearchStrategies!.StructuralMaximumAgeBars, experimental.ResearchStrategies!.StructuralMaximumAgeBars);
        Assert.Empty(experimental.ResearchStrategies.FailedReclaimTimeframes);
        Assert.Equal(CompressionExperimentalTimeframes, experimental.ResearchStrategies.CompressionTimeframes);
        Assert.Equal(72, experimental.ResearchStrategies.CompressionLookbackBars);
        Assert.NotNull(experimental.ResearchStrategies.Compression);
        Assert.Equal(12, experimental.ResearchStrategies.Compression.BoxBreakoutBars);
        Assert.True(experimental.ResearchStrategies.Compression.RequireHtfTrendAlignment);
        Assert.NotNull(experimental.DonchianFlowPolicy!.VolatilityGuard);
        Assert.Equal(1.25m, experimental.DonchianFlowPolicy.VolatilityGuard.MaxDailyRangeMultiple);
        Assert.Empty(experimental.ResearchStrategies.FlowAtrTimeframes);
        Assert.Equal(13, experimental.DonchianFlowPolicy!.StopChannelBars);
        Assert.Equal(89, experimental.DonchianFlowPolicy.TargetChannelBars);
        Assert.Equal(0.000001m, experimental.DonchianFlowPolicy.BodyFloor);
        Assert.Equal(experimental.ToJson(), SignalOnlyConfiguration.Parse(experimental.ToJson()).ToJson());
        JsonObject invalid = JsonNode.Parse(experimental.ToJson())!.AsObject();
        invalid["donchianFlowPolicy"]!["stopChannelBars"] = 21;
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(invalid.ToJsonString()));
        invalid = JsonNode.Parse(experimental.ToJson())!.AsObject();
        invalid["researchStrategies"]!["flowAtrTimeframes"] = new JsonArray("30m");
        Assert.Throws<JsonException>(() => SignalOnlyConfiguration.Parse(invalid.ToJsonString()));
    }

    [Theory]
    [InlineData("--duration", "00:00:00")]
    [InlineData("--duration", "2.01:00:00")]
    [InlineData("--until", "not-a-date")]
    [InlineData("--lifecycle", "forever")]
    [InlineData("--symbols", "PEPEUSDT")]
    public async Task ExperimentalCliRejectsUnboundedOrUnconfiguredInputsBeforeNetwork(string option, string value)
    {
        string root = TestRepositoryPaths.FindRoot();
        using StringWriter output = new();
        using StringWriter error = new();
        Assert.Equal(2, await SignalOnlyCommand.RunAsync(["signal-only", "--config",
            Path.Combine(root, "signal-only.experimental-local.example.json"), option, value],
            output, error, TestContext.Current.CancellationToken));
        Assert.NotEmpty(error.ToString());
    }

    [Theory]
    [InlineData("--duration", "00:00:10")]
    [InlineData("--until", "2099-01-01T00:00:00+00:00")]
    public async Task ContinuousLifecycleRejectsConflictingDeadlineOptionsBeforeNetwork(string option, string value)
    {
        string root = TestRepositoryPaths.FindRoot();
        using StringWriter output = new();
        using StringWriter error = new();
        Assert.Equal(2, await SignalOnlyCommand.RunAsync(["signal-only", "--config",
            Path.Combine(root, "signal-only.experimental-local.example.json"), "--lifecycle", "continuous", option, value],
            output, error, TestContext.Current.CancellationToken));
        Assert.NotEmpty(error.ToString());
    }

    [Fact]
    public async Task ContinuousLifecycleAllowsExperimentalProfileWithoutDeadlineAndHonorsStopFile()
    {
        string root = TestRepositoryPaths.FindRoot();
        string path = Path.Combine(root, "signal-only.experimental-local.example.json");
        using StringWriter output = new();
        using StringWriter error = new();
        using TemporaryLedger stop = new();
        File.WriteAllText(stop.Path, "synthetic-stop-file");
        Assert.Equal(0, await SignalOnlyCommand.RunAsync(["signal-only", "--config", path,
            "--lifecycle", "continuous", "--stop-file", stop.Path], output, error,
            TestContext.Current.CancellationToken));
        Assert.Contains("open scenarios retained", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task ExperimentalCliExpiredDeadlineOrStopFileNeverClosesScenariosOrStartsNetwork()
    {
        string root = TestRepositoryPaths.FindRoot();
        string path = Path.Combine(root, "signal-only.experimental-local.example.json");
        using StringWriter output = new();
        using StringWriter error = new();
        Assert.Equal(0, await SignalOnlyCommand.RunAsync(["signal-only", "--config", path,
            "--until", "2000-01-01T00:00:00+00:00"], output, error, TestContext.Current.CancellationToken));
        using TemporaryLedger stop = new();
        File.WriteAllText(stop.Path, "synthetic-stop-file");
        Assert.Equal(0, await SignalOnlyCommand.RunAsync(["signal-only", "--config", path,
            "--duration", "00:00:10", "--stop-file", stop.Path], output, error,
            TestContext.Current.CancellationToken));
        Assert.Contains("open scenarios retained", output.ToString(), StringComparison.Ordinal);
    }

    private static string ReadSavedChart(ExperimentalFixture fixture, SignalJournalDiagnostic diagnostic)
    {
        SignalJournalChartReference reference = Assert.Single(diagnostic.SavedCharts!);
        byte[] content = File.ReadAllBytes(Path.Combine(fixture.ChartDirectory, reference.FileName));
        Assert.Equal(reference.Sha256, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
        return Encoding.UTF8.GetString(content);
    }

    private sealed class ExperimentalTelegramHandler : HttpMessageHandler
    {
        public List<string> Messages { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.EndsWith("/sendDocument", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            string content = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains("EXPERIMENTAL", content, StringComparison.Ordinal);
            Assert.Contains("<svg", content, StringComparison.Ordinal);
            MultipartFormDataContent parts = Assert.IsType<MultipartFormDataContent>(request.Content);
            HttpContent caption = Assert.Single(parts, static part =>
                StringComparer.Ordinal.Equals(part.Headers.ContentDisposition?.Name?.Trim('"'), "caption"));
            Messages.Add(await caption.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":42}}", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task DonchianRecoveryAllowsExactFiveToTwentyUniverseExpansionOnly()
    {
        PublicSignalUniverseConfiguration fiveUniverse = new("local-experimental-five-public-v1", 1, 5);
        PublicSignalUniverseConfiguration twentyUniverse = new("local-experimental-twenty-public-v1", 1, 20);
        PublicSignalUniverseConfiguration unrelatedUniverse = new("local-experimental-ten-public-v1", 1, 10);
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("1h", 60, false,
            universe: fiveUniverse);
        await fixture.AcceptAsync(145, 100m, 104m, 98m, 101m, 30m);
        SignalJournalSnapshot initial = fixture.Journal.Read(fixture.StreamId);
        SignalJournalSignal signal = Assert.Single(initial.Signals);
        DonchianFlowSignalPolicy donchianPolicy = new(0.000001m, 13, 89);
        PublicSignalProfileConfiguration fiveProfile = fixture.Profile;
        PublicSignalProfileConfiguration twentyProfile = new(fiveProfile.FormatVersion,
            fiveProfile.ProfileVersion, fiveProfile.Setup, fiveProfile.Context, fiveProfile.Indicators,
            twentyUniverse);
        PublicSignalProfileConfiguration unrelatedProfile = new(fiveProfile.FormatVersion,
            fiveProfile.ProfileVersion, fiveProfile.Setup, fiveProfile.Context, fiveProfile.Indicators,
            unrelatedUniverse);
        string fiveHash = SignalOnlyInstrumentConsumer.ComputeConfiguredProfileHash(fiveProfile, null, null, null,
            donchianPolicy, SignalOnlyExitScenarioProjector.Version);
        string twentyHash = SignalOnlyInstrumentConsumer.ComputeConfiguredProfileHash(twentyProfile, null, null, null,
            donchianPolicy, SignalOnlyExitScenarioProjector.Version);
        Assert.NotEqual(fiveHash, twentyHash);
        Assert.Equal(fiveHash, signal.Evidence.Provenance.ProfileConfigurationHash);

        fixture.RestartWith(twentyProfile);
        SignalJournalSnapshot recovered = fixture.Journal.Read(fixture.StreamId);
        Assert.Equal(signal.Signal.Identity.SignalId, Assert.Single(recovered.Signals).Signal.Identity.SignalId);

        InvalidDataException exitMismatch = Assert.Throws<InvalidDataException>(() =>
            fixture.CreateConsumerFor(twentyProfile, experimentalExitSetVersion: "different-exit-set-v99"));
        Assert.Equal("The Donchian journal has a different profile.", exitMismatch.Message);

        InvalidDataException universeMismatch = Assert.Throws<InvalidDataException>(() =>
            fixture.CreateConsumerFor(unrelatedProfile));
        Assert.Equal("The Donchian journal has a different profile.", universeMismatch.Message);
    }

    private sealed class ExperimentalFixture : IDisposable
    {
        private readonly TemporaryLedger _input = new();
        private readonly TemporaryLedger _journal = new();
        private readonly HttpClient _http;
        private readonly BinancePublicRestClient _rest;
        private readonly PublicSignalProfileConfiguration _profile;
        public PublicSignalProfileConfiguration Profile => _profile;
        private readonly TimeProvider _clock;
        private readonly int _minutes;
        private readonly KlineHandler _handler;
        private readonly SignalResearchStrategyPolicy? _research;
        private readonly SignalPriceLevelPolicy? _levels;
        private readonly ISignalMultiLaneSource? _lanes;
        public string StreamId { get; }
        public string ChartDirectory => _journal.Path + ".charts";
        public SqliteNativeBarInputLedger Ledger { get; private set; }
        public SqliteSignalJournalStore Journal { get; private set; }
        public NativePublicKlineFeed Feed { get; private set; } = null!;
        public SignalOnlyInstrumentConsumer Consumer { get; private set; } = null!;

        private ExperimentalFixture(string timeframe, int minutes, bool shortSide, bool advancingClock,
            bool composite, string? laneMode, bool reclaimSeed, TimeProvider? clock,
            bool enableFailedReclaim, bool compressionSeed, PublicSignalUniverseConfiguration? universe)
        {
            _minutes = minutes;
            string higher = timeframe == "1h" ? "4h" : "1h";
            int higherMinutes = timeframe == "1h" ? 240 : 60;
            List<BinanceKline> bars = Enumerable.Range(0, 145)
                .Select(index => Candle(index, 100m, 102m, shortSide ? 80m : 98m, 101m, 10m)).ToList();
            if (reclaimSeed)
            {
                bars[130] = Candle(130, 100m, 102m, 96m, 101m, 10m);
                bars[134] = Candle(134, 100m, 108m, 98m, 101m, 10m);
            }
            if (compressionSeed)
            {
                for (int step = 0; step < 80; step++)
                {
                    int index = 65 + step;
                    decimal halfRange = Math.Max(0.1m, 4.0m - step * 0.049m);
                    bars[index] = Candle(index, 100m, 100m + halfRange, 100m - halfRange, 100m, 10m);
                }
            }
            for (int index = 0; index < 145 * minutes / higherMinutes; index++)
            {
                decimal htfClose = !compressionSeed ? 101m
                    : index < 17 ? 102m
                    : index == 17 ? 95m
                    : 105m + (index - 18) * 1.5m;
                decimal htfOpen = compressionSeed ? htfClose - 0.5m : 100m;
                decimal htfHigh = compressionSeed ? htfClose + 1m : 102m;
                decimal htfLow = compressionSeed ? (index == 17 ? 90m : htfClose - 1m) : 98m;
                bars.Add(CreateKline(HistoryStart.AddMinutes(index * higherMinutes), higher, true,
                    low: htfLow, openOverride: htfOpen, highOverride: htfHigh, closeOverride: htfClose));
            }
            _handler = new KlineHandler(bars, false);
            _http = new HttpClient(_handler);
            DateTimeOffset now = HistoryStart.AddMinutes(145 * minutes + minutes - 1);
            _clock = clock ?? (advancingClock ? new AdvancingCaptureClock(now) : new FixedTimeProvider(now));
            _rest = new BinancePublicRestClient(_http, new BinanceRestOptions(new Uri("https://fixture.test")), _clock);
            _profile = CreateProfile(1, 1, TimeSpan.FromHours(8),
                htfSlowPeriodBars: compressionSeed ? 5 : 1,
                setupTimeframe: timeframe, contextTimeframe: higher,
                atrMode: composite ? PriceContextAtrMode.Rma : PriceContextAtrMode.Sma, atrPeriodBars: composite ? 14 : 1);
            if (universe is not null)
            {
                _profile = new PublicSignalProfileConfiguration(_profile.FormatVersion, _profile.ProfileVersion,
                    _profile.Setup, _profile.Context, _profile.Indicators, universe);
            }
            if (composite)
            {
                string root = TestRepositoryPaths.FindRoot();
                SignalOnlyConfiguration configuration = SignalOnlyConfiguration.Load(Path.Combine(root, "signal-only.experimental-local.example.json"));
                SignalResearchStrategyPolicy loaded = configuration.ResearchStrategies!;
                _research = enableFailedReclaim
                    ? new SignalResearchStrategyPolicy(loaded.FormatVersion, loaded.PolicyVersion,
                        loaded.BoundaryTimeframes, loaded.CenterRetestTimeframes,
                        new ImmutableValueList<string>([timeframe]), loaded.BreakoutRetestTimeframes,
                        loaded.FlowStochasticTimeframes, loaded.FlowRsiTimeframes,
                        loaded.FlowAtrTimeframes, loaded.CompressionTimeframes,
                        loaded.StructuralMaximumAgeBars, loaded.FlowLookbackBars, loaded.FlowSmoothingBars,
                        loaded.FlowLowerExtreme, loaded.FlowUpperExtreme, loaded.FlowAtrScale,
                        loaded.CompressionLookbackBars, loaded.FailedReclaim)
                    : loaded;
                _levels = configuration.PriceLevelsPolicy;
            }
            _lanes = laneMode is null ? null : new FixtureMultiLaneSource(laneMode);
            Ledger = SqliteNativeBarInputLedger.Open(_input.Path);
            Journal = SqliteSignalJournalStore.Open(_journal.Path);
            StreamId = SignalOnlyStreamId.For("BTCUSDT", timeframe);
        }
        private Func<DateTimeOffset, decimal?>? _filledTick;
        public static async Task<ExperimentalFixture> CreateAsync(string timeframe, int minutes,
            bool shortSide, bool advancingClock = false, bool composite = false,
            string? laneMode = null, bool reclaimSeed = false, TimeProvider? clock = null,
            bool enableFailedReclaim = false, bool compressionSeed = false,
            Func<DateTimeOffset, decimal?>? filledTick = null,
            PublicSignalUniverseConfiguration? universe = null)
        {
            ExperimentalFixture fixture = new(timeframe, minutes, shortSide, advancingClock, composite,
                laneMode, reclaimSeed, clock, enableFailedReclaim, compressionSeed, universe);
            fixture._filledTick = filledTick;
            try
            {
                fixture.Feed = await NativePublicKlineFeed.WarmupAsync(fixture._rest,
                    "BTCUSDT", fixture._profile, fixture.Ledger, fixture._clock,
                    TestContext.Current.CancellationToken);
                fixture.Consumer = fixture.CreateConsumer();
                return fixture;
            }
            catch { fixture.Dispose(); throw; }
        }
        private SignalOnlyInstrumentConsumer CreateConsumer() => CreateConsumerFor(_profile);
        public SignalOnlyInstrumentConsumer CreateConsumerFor(PublicSignalProfileConfiguration profile,
            string? experimentalExitSetVersion = SignalOnlyExitScenarioProjector.Version) => new("BTCUSDT", profile,
            CreateScenarioPolicies(), Feed, Ledger, Journal, _lanes, _research, _levels,
            donchianFlowPolicy: new DonchianFlowSignalPolicy(0.000001m, 13, 89),
            experimentalExitSetVersion: experimentalExitSetVersion, chartDirectory: ChartDirectory,
            filledExitTickAt: _filledTick);
        public void RestartWith(PublicSignalProfileConfiguration profile)
        {
            Consumer.Dispose();
            Ledger.Dispose();
            Journal.Dispose();
            Ledger = SqliteNativeBarInputLedger.Open(_input.Path);
            Journal = SqliteSignalJournalStore.Open(_journal.Path);
            Feed = NativePublicKlineFeed.RestoreFromLedger(_rest, "BTCUSDT", profile, Ledger, _clock);
            Consumer = CreateConsumerFor(profile);
        }
        public async Task AcceptAsync(int index, decimal open, decimal high, decimal low, decimal close, decimal volume,
            TimeSpan? receiveOffset = null) =>
            await Consumer.ProcessAsync(CreateEnvelope(Candle(index, open, high, low, close, volume),
                HistoryStart.AddMinutes((index + 1) * _minutes) + (receiveOffset ?? TimeSpan.FromSeconds(2))), TestContext.Current.CancellationToken);
        public void Restart()
        {
            Consumer.Dispose();
            Ledger.Dispose();
            Journal.Dispose();
            Ledger = SqliteNativeBarInputLedger.Open(_input.Path);
            Journal = SqliteSignalJournalStore.Open(_journal.Path);
            Feed = NativePublicKlineFeed.RestoreFromLedger(_rest, "BTCUSDT", _profile, Ledger, _clock);
            Consumer = CreateConsumer();
        }
        public void PersistUnprocessed(int index, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
            Feed.AcceptWithReceipt(CreateEnvelope(Candle(index, open, high, low, close, volume),
                HistoryStart.AddMinutes((index + 1) * _minutes).AddSeconds(2)));
        public void AddRestCandle(int index, decimal open, decimal high, decimal low, decimal close, decimal volume) =>
            _handler.Add(Candle(index, open, high, low, close, volume));
        public void AddRestContext(int index)
        {
            string timeframe = _minutes == 60 ? "4h" : "1h";
            int minutes = _minutes == 60 ? 240 : 60;
            _handler.Add(CreateKline(HistoryStart.AddMinutes(index * minutes), timeframe, true,
                low: 98m, openOverride: 100m, highOverride: 102m, closeOverride: 101m));
        }
        private BinanceKline Candle(int index, decimal open, decimal high, decimal low, decimal close, decimal volume)
        {
            long start = HistoryStart.AddMinutes(index * _minutes).ToUnixTimeMilliseconds();
            return new BinanceKline(start, open, high, low, close, volume,
                start + _minutes * 60_000L - 1, volume * close, 10, 1m, 100m, "0",
                _minutes == 60 ? "1h" : "30m", true);
        }
        public void Dispose()
        {
            Consumer?.Dispose();
            Ledger.Dispose();
            Journal.Dispose();
            _http.Dispose();
            _input.Dispose();
            _journal.Dispose();
            if (Directory.Exists(ChartDirectory)) Directory.Delete(ChartDirectory, recursive: true);
        }
    }
}
