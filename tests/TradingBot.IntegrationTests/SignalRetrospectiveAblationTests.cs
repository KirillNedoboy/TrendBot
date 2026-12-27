using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalRetrospectiveAblationTests
{
    private static readonly string Repo = TestRepositoryPaths.FindRoot();

    [Fact]
    public async Task TamperedOrMissingManifestSha256FailsClosedBeforeAnyNetworkAccess()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveRequest valid = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.ablation-h1-h9.example.json")));

        SignalRetrospectiveCommand.Validate(valid, baseline, donchian);

        // Missing hash fails closed
        SignalRetrospectiveRequest missingHash = valid with
        {
            AblationMatrix = valid.AblationMatrix! with { DeclaredManifestSha256 = null }
        };
        Assert.Throws<InvalidDataException>(() => SignalRetrospectiveCommand.Validate(missingHash, baseline, donchian));

        // Tampered hash fails closed in Validate and returns exit code 1 in RunAsync without network access
        SignalRetrospectiveRequest tampered = valid with
        {
            BaselineConfiguration = Path.Combine(Repo, valid.BaselineConfiguration),
            DonchianConfiguration = Path.Combine(Repo, valid.DonchianConfiguration),
            QualityPolicy = Path.Combine(Repo, valid.QualityPolicy),
            AblationMatrix = valid.AblationMatrix! with { DeclaredManifestSha256 = new string('a', 64) }
        };
        Assert.Throws<InvalidDataException>(() => SignalRetrospectiveCommand.Validate(tampered, baseline, donchian));

        string tempDir = Path.Combine(Path.GetTempPath(), "trendbot-ablation-tamper-" + Guid.NewGuid().ToString("N"));
        string requestFile = Path.Combine(tempDir, "tampered.json");
        string outputDir = Path.Combine(tempDir, "out");
        try
        {
            Directory.CreateDirectory(tempDir);
            await File.WriteAllTextAsync(requestFile, CoreJsonSerializer.Serialize(tampered), TestContext.Current.CancellationToken);
            using StringWriter stdout = new();
            using StringWriter stderr = new();

            int exitCode = await SignalRetrospectiveCommand.RunAsync(
                ["signal-only", "quality-replay", "--request", requestFile, "--output", outputDir],
                stdout, stderr, TestContext.Current.CancellationToken);

            Assert.Equal(1, exitCode);
            Assert.Contains("SHA-256 mismatch", stderr.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(outputDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Ablation30mCellEvaluatesH1ControlH2LaneBCH4StructuralStopAndH5UtcVwapGate()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalRetrospectiveRequest example = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.ablation-h1-h9.example.json")));
        ResearchAblationMatrixManifest matrix = example.AblationMatrix!;

        // Build 30m/1h synthetic series with a confirmed support pivot around bar 30 (low=100),
        // a sharp sweep below 100 on bar 44 (low=96, close=99), and reclaim on bar 45 (close=101, below UTC VWAP ~104).
        DateTimeOffset start = new(2025, 1, 14, 0, 0, 0, TimeSpan.Zero);
        List<(int Minutes, int Duration, int Index)> schedule = [];
        for (int i = 0; i < 90; i++) schedule.Add((i * 30, 30, i));
        for (int i = 0; i < 45; i++) schedule.Add((i * 60, 60, i));

        List<ScreenerBar> setup = [], higher = [];
        List<ReplayEnvelope> events = [];
        foreach (var point in schedule.OrderBy(p => p.Minutes + p.Duration).ThenByDescending(p => p.Duration))
        {
            UtcTimestamp open = new(start.AddMinutes(point.Minutes));
            UtcTimestamp close = new(open.Value.AddMinutes(point.Duration));
            decimal o = 104m, h = 105m, l = 103m, c = 104m, vol = 10m;
            if (point.Duration == 30)
            {
                if (point.Index == 30) { o = 102m; h = 103m; l = 100m; c = 102m; }
                else if (point.Index is 28 or 29 or 31 or 32) { o = 103m; h = 104m; l = 101.5m; c = 103m; }
                else if (point.Index == 44) { o = 101m; h = 101.5m; l = 96m; c = 99m; vol = 20m; }
                else if (point.Index == 45) { o = 99m; h = 101.5m; l = 98.5m; c = 101m; vol = 12m; }
                else if (point.Index == 46) { o = 101m; h = 115m; l = 100.5m; c = 114m; vol = 15m; }
                else if (point.Index >= 47) { o = 114m; h = 116m; l = 113m; c = 115m; vol = 10m; }
            }

            decimal quoteVol = c * vol;
            Bar bar = new($"ablation-30m:{point.Duration}:{point.Index}", new("BTCUSDT"), close, open, close,
                new(o), new(h), new(l), new(c), new(vol));
            ScreenerBar item = new("official-binance-archive", bar, quoteVol, close, close, events.Count + 1);
            (point.Duration == 30 ? setup : higher).Add(item);
            events.Add(new("ablation-30m", new(bar, close, close, item.StableSequence, new(close.Value.AddMilliseconds(-1)))));
        }

        SignalResearchPeriod period = new("fixture-30m", setup[45].CloseTime.Value, setup[45].CloseTime.Value.AddDays(6));
        SignalRetrospectiveRequest request = example with
        {
            BaselineConfiguration = Path.Combine(Repo, example.BaselineConfiguration),
            DonchianConfiguration = Path.Combine(Repo, example.DonchianConfiguration),
            QualityPolicy = Path.Combine(Repo, example.QualityPolicy),
            Periods = new([period])
        };

        ResearchFundingSeries funding = new("BTCUSDT", new(["2025-01"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT",
                new DateTimeOffset(2025, 1, 14, 16, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), 8, 0.0001m)
        ]));

        SignalRetrospectiveCommand.PreparedCell cell = CreatePreparedCell(period, "BTCUSDT", "30m", setup, higher, events, funding);

        // Pass 1: No historical Lane B/C capture available -> H2 must fail closed as Unknown
        List<SignalResearchObservation> withoutLaneBC = [];
        SignalRetrospectiveAblation.ReplayCell(cell, request, baseline, matrix, withoutLaneBC, TestContext.Current.CancellationToken);

        SignalResearchObservation h1 = Assert.Single(withoutLaneBC, o => o.Trial == "H1" && !o.Repeated);
        SignalResearchObservation h2 = Assert.Single(withoutLaneBC, o => o.Trial == "H2" && !o.Repeated);
        SignalResearchObservation h4 = Assert.Single(withoutLaneBC, o => o.Trial == "H4" && !o.Repeated);
        SignalResearchObservation h5 = Assert.Single(withoutLaneBC, o => o.Trial == "H5" && !o.Repeated);

        Assert.Equal(TradePlanState.Ready, h1.GeometryState);
        Assert.NotNull(h1.NetHoldingOutcomes);
        Assert.Equal([1.0m, 1.5m, 2.0m], h1.NetHoldingOutcomes!.Select(o => o.StressMultiplier).ToArray());

        // H2 fails closed without Lane B/C capture
        Assert.Equal(TradePlanState.Unknown, h2.GeometryState);
        Assert.Contains("ablation-lane-bc-coverage-unavailable", h2.Reasons);
        Assert.Empty(h2.NetHoldingOutcomes!);

        // H4 places structural SL at sweepExtreme (96) - 0.1 * causalATR, strictly different from H1 baseline ATR SL
        Assert.Equal(TradePlanState.Ready, h4.GeometryState);
        decimal?[] causalAtr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(setup, 14);
        decimal expectedH4Stop = 96m - (0.1m * causalAtr[45]!.Value);
        Assert.Equal(expectedH4Stop, h4.StopLoss);
        Assert.NotEqual(h1.StopLoss, h4.StopLoss);

        // H5 causal UTC-VWAP gate admits long when close (101) <= current UTC-day VWAP (~103.5)
        Assert.Equal(TradePlanState.Ready, h5.GeometryState);
        Assert.Contains("ablation-utc-vwap-discount-passed", h5.Reasons);

        // Pass 2: With Lane B/C allowing the signal -> H2 is admitted with 3 stress outcomes
        List<SignalResearchObservation> withLaneBC = [];
        SignalRetrospectiveAblation.ReplayCell(
            cell, request, baseline, matrix, withLaneBC, TestContext.Current.CancellationToken,
            historicalLaneBC: static (_, _, _) => true);
        SignalResearchObservation h2Admitted = Assert.Single(withLaneBC, o => o.Trial == "H2" && !o.Repeated);
        Assert.Equal(TradePlanState.Ready, h2Admitted.GeometryState);
        Assert.Equal(3, h2Admitted.NetHoldingOutcomes!.Count);
    }

    [Fact]
    public void Ablation1hCellEvaluatesH6FixedH7TrailingH8FundingCrowdingAndWritesReportWithMTotal441()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalRetrospectiveRequest example = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.ablation-h1-h9.example.json")));
        ResearchAblationMatrixManifest matrix = example.AblationMatrix!;

        DateTimeOffset start = new(2025, 1, 10, 0, 0, 0, TimeSpan.Zero);
        List<(int Hours, int Duration, int Index)> schedule = [];
        for (int i = 0; i < 170; i++) schedule.Add((i, 1, i));
        for (int i = 0; i < 43; i++) schedule.Add((i * 4, 4, i));

        List<ScreenerBar> setup = [], higher = [];
        List<ReplayEnvelope> events = [];
        foreach (var point in schedule.OrderBy(p => p.Hours + p.Duration).ThenByDescending(p => p.Duration))
        {
            UtcTimestamp open = new(start.AddHours(point.Hours));
            UtcTimestamp close = new(open.Value.AddHours(point.Duration));
            bool signal = point.Duration == 1 && point.Index == 155;
            bool rally = point.Duration == 1 && point.Index == 156;
            Bar bar = new($"ablation-1h:{point.Duration}:{point.Index}", new("BTCUSDT"), close, open, close,
                new(rally ? 101m : 100m),
                new(signal ? 104m : rally ? 112m : 102m),
                new(rally ? 100.5m : 98m),
                new(rally ? 111m : 101m),
                new(signal ? 3m : 1m));
            ScreenerBar item = new("official-binance-archive", bar, 100m, close, close, events.Count + 1);
            (point.Duration == 1 ? setup : higher).Add(item);
            events.Add(new("ablation-1h", new(bar, close, close, item.StableSequence, new(close.Value.AddMilliseconds(-1)))));
        }

        SignalResearchPeriod period = new("fixture-1h", setup[155].CloseTime.Value, setup[155].CloseTime.Value.AddDays(6));
        SignalRetrospectiveRequest request = example with
        {
            BaselineConfiguration = Path.Combine(Repo, example.BaselineConfiguration),
            DonchianConfiguration = Path.Combine(Repo, example.DonchianConfiguration),
            QualityPolicy = Path.Combine(Repo, example.QualityPolicy),
            Periods = new([period])
        };

        long priorFundingMs = setup[154].CloseTime.Value.ToUnixTimeMilliseconds();
        long exitFundingMs = setup[156].CloseTime.Value.ToUnixTimeMilliseconds();

        // Crowded funding (+8 bps > 5 bps) -> H8 rejects
        ResearchFundingSeries crowdedFunding = new("BTCUSDT", new(["2025-01"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT", priorFundingMs, 8, 0.0008m),
            ResearchFundingRateObservation.Create("BTCUSDT", exitFundingMs, 8, 0.0001m)
        ]));
        SignalRetrospectiveCommand.PreparedCell crowdedCell = CreatePreparedCell(period, "BTCUSDT", "1h", setup, higher, events, crowdedFunding);

        List<SignalResearchObservation> crowdedObs = [];
        SignalRetrospectiveAblation.ReplayCell(crowdedCell, request, baseline, matrix, crowdedObs, TestContext.Current.CancellationToken);

        SignalResearchObservation h6 = Assert.Single(crowdedObs, o => o.Trial == "H6" && !o.Repeated);
        SignalResearchObservation h7 = Assert.Single(crowdedObs, o => o.Trial == "H7" && !o.Repeated);
        SignalResearchObservation h8Crowded = Assert.Single(crowdedObs, o => o.Trial == "H8" && !o.Repeated);

        Assert.Equal(TradePlanState.Ready, h6.GeometryState);
        Assert.NotNull(h6.TakeProfit);
        Assert.Equal(TradePlanState.Ready, h7.GeometryState);
        Assert.Null(h7.TakeProfit);
        Assert.Equal(TradePlanState.Rejected, h8Crowded.GeometryState);
        Assert.Contains("ablation-funding-crowding-rejected", h8Crowded.Reasons);
        Assert.Empty(h8Crowded.NetHoldingOutcomes!);

        // Uncrowded funding (+2 bps <= 5 bps) -> H8 admits
        ResearchFundingSeries calmFunding = new("BTCUSDT", new(["2025-01"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT", priorFundingMs, 8, 0.0002m),
            ResearchFundingRateObservation.Create("BTCUSDT", exitFundingMs, 8, 0.0001m)
        ]));
        SignalRetrospectiveCommand.PreparedCell calmCell = CreatePreparedCell(period, "BTCUSDT", "1h", setup, higher, events, calmFunding);
        List<SignalResearchObservation> calmObs = [];
        SignalRetrospectiveAblation.ReplayCell(calmCell, request, baseline, matrix, calmObs, TestContext.Current.CancellationToken);

        SignalResearchObservation h8Calm = Assert.Single(calmObs, o => o.Trial == "H8" && !o.Repeated);
        Assert.Equal(TradePlanState.Ready, h8Calm.GeometryState);
        Assert.Equal(3, h8Calm.NetHoldingOutcomes!.Count);

        // Build & write ablation report
        AblationMatrixReport report = SignalRetrospectiveAblation.BuildReport(matrix, crowdedObs, cellsReplayed: 1, excludedCells: 0);
        Assert.Equal(441, report.TotalTrials);
        Assert.Equal(432, report.PriorEvaluatedTrials);
        Assert.Equal(9, report.MatrixHypothesisCount);
        Assert.Equal(report.DeclaredManifestSha256, report.ComputedManifestSha256);
        Assert.Equal(27, report.Rows.Count);
        Assert.Equal("DESCRIPTIVE-ABLATION-ONLY-STAGE-3-REQUIRED", report.PromotionVerdict);

        string outDir = Path.Combine(Path.GetTempPath(), "trendbot-ablation-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(outDir);
            SignalRetrospectiveAblation.WriteReport(outDir, report);
            string json = File.ReadAllText(Path.Combine(outDir, "ablation-report.json"));
            string md = File.ReadAllText(Path.Combine(outDir, "ablation-summary.md"));
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal(441, doc.RootElement.GetProperty("totalTrials").GetInt32());
            Assert.Equal(27, doc.RootElement.GetProperty("rows").GetArrayLength());
            Assert.Contains("441", md, StringComparison.Ordinal);
            Assert.Contains("H1", md, StringComparison.Ordinal);
            Assert.Contains("H9", md, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, true);
            }
        }
    }

    [Fact]
    public void ExampleAblationH1H9ManifestDeserializesVerifiesSha256AndPassesValidation()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveRequest request = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.ablation-h1-h9.example.json")));

        Assert.Equal(SignalRetrospectiveAblation.RequestVersion, request.Version);
        Assert.NotNull(request.AblationMatrix);
        Assert.NotNull(request.NetCostPolicy);

        request.AblationMatrix!.VerifyDeclaredHash();
        SignalRetrospectiveCommand.Validate(request, baseline, donchian);

        Assert.Equal(441, request.AblationMatrix.TotalTrials);
        Assert.Equal(432, request.AblationMatrix.PriorEvaluatedTrials);
        Assert.Equal(["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"], request.AblationMatrix.Symbols.ToArray());
        Assert.Equal(["H1", "H2", "H3", "H4", "H5", "H6", "H7", "H8", "H9"],
            request.AblationMatrix.Hypotheses.Select(static h => h.HypothesisId).ToArray());
        Assert.Equal(0.005m, request.AblationMatrix.Sizing.PerTradeRiskFraction);
        Assert.Equal([1.0m, 1.5m, 2.0m], request.AblationMatrix.StressMultipliers.ToArray());
    }

    [Fact]
    public void AblationFreezeStudyRegistersExactNineHypothesesWithSingleHoldingPolicyEach()
    {
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveRequest example = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.ablation-h1-h9.example.json")));
        ResearchAblationMatrixManifest matrix = example.AblationMatrix!;
        ImmutableValueList<SignalResearchTrial> trials = SignalRetrospectiveAblation.BuildRegisteredTrials(matrix, donchian);
        Assert.Equal(9, trials.Count);

        SignalResearchPeriod period = example.Periods[0];
        DateTimeOffset start = period.ValidationStart;
        List<ScreenerBar> setup = [];
        List<ReplayEnvelope> events = [];
        for (int i = 0; i < 6; i++)
        {
            UtcTimestamp open = new(start.AddHours(i));
            UtcTimestamp close = new(open.Value.AddHours(1));
            Bar bar = new($"freeze-1h:{i}", new("BTCUSDT"), close, open, close,
                new(100m), new(101m), new(99m), new(100.5m), new(10m));
            ScreenerBar item = new("official-binance-archive", bar, 1005m, close, close, i + 1);
            setup.Add(item);
            events.Add(new("retrospective:clean-2025-q1:BTCUSDT:1h",
                new(bar, close, close, item.StableSequence, new(close.Value.AddMilliseconds(-1)))));
        }

        UtcTimestamp oosOpen = new(period.OutOfSampleStart);
        UtcTimestamp oosClose = new(oosOpen.Value.AddHours(1));
        Bar oosBar = new("freeze-1h:oos", new("BTCUSDT"), oosClose, oosOpen, oosClose,
            new(100m), new(101m), new(99m), new(100.5m), new(10m));
        ScreenerBar oosItem = new("official-binance-archive", oosBar, 1005m, oosClose, oosClose, 7);
        setup.Add(oosItem);
        events.Add(new("retrospective:clean-2025-q1:BTCUSDT:1h",
            new(oosBar, oosClose, oosClose, oosItem.StableSequence, new(oosClose.Value.AddMilliseconds(-1)))));

        FrozenResearchManifest manifest = FrozenResearchManifest.Create(
            "retrospective:clean-2025-q1:BTCUSDT:1h", "fixture", "synthetic-native-fixture",
            ["BTCUSDT"], [], events, "cfg-hash", [new("fixture", "explicit")], [new("fixture", "explicit")],
            "no-orders", "OHLC-reference-not-fills", ["synthetic-freeze-test"]);

        SignalStudyManifest study = SignalRetrospectiveCommand.FreezeStudy(
            example, period, manifest.StreamId, manifest, trials, setup, "cfg-hash");

        Assert.Equal(9, study.TrialRegistry.Trials.Count);
        Assert.Equal(2, study.TrialRegistry.Trials.Count(t => t.Role == SignalStudyTrialRole.Control));
        Assert.Equal(7, study.TrialRegistry.Trials.Count(t => t.Role == SignalStudyTrialRole.Candidate));
        Assert.Contains(study.TrialRegistry.Trials, t => t.TrialId == "H6:ablation-H6-FixedTarget-v1");
        Assert.Contains(study.TrialRegistry.Trials, t => t.TrialId == "H7:ablation-H7-Trailing21-v1");
        Assert.Contains(study.TrialRegistry.Trials, t => t.TrialId == "H9:ablation-H9-Trailing21-v1");
    }

    private static SignalRetrospectiveCommand.PreparedCell CreatePreparedCell(
        SignalResearchPeriod period,
        string symbol,
        string timeframe,
        List<ScreenerBar> setup,
        List<ScreenerBar> higher,
        List<ReplayEnvelope> events,
        ResearchFundingSeries funding)
    {
        FrozenResearchManifest manifest = FrozenResearchManifest.Create($"fixture:{timeframe}", "fixture", "synthetic-native-fixture",
            [symbol], [], events, "fixture", [new("fixture", "explicit")], [new("fixture", "explicit")],
            "no-orders", "OHLC-reference-not-fills", ["synthetic-ablation-fixture"]);
        SignalStudyManifest study = SignalStudyManifest.Create($"fixture:{timeframe}",
            Enum.GetValues<SignalStudyInputKind>().Select(kind => SignalStudyHashDeclaration.Unknown(kind, "synthetic-fixture")),
            Enum.GetValues<SignalStudyCriterionKind>().Select(kind => SignalStudyCriterionDeclaration.Unknown(kind, "synthetic-fixture")),
            SignalStudyTemporalSplitPlan.Unknown("fixture"), SignalStudyTrialRegistry.Unknown("fixture"));
        return new SignalRetrospectiveCommand.PreparedCell(
            period, symbol, timeframe, new(setup), new(higher), new(events), manifest, study, funding);
    }
}
