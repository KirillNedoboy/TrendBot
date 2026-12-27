using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalRetrospectiveNetCostTests
{
    private static readonly string Repo = TestRepositoryPaths.FindRoot();

    [Fact]
    public void V2ReplayResolvesIntrabarCollisionPessimisticallyProduces10x15x20xNetReportAndClosesUnknown()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalQualityStudyPolicy quality = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.shadow.example.json")));

        DateTimeOffset start = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        List<(int Hours, int Duration, int Index)> schedule = [];
        for (int i = 0; i < 160; i++) schedule.Add((i, 1, i));
        for (int i = 0; i < 40; i++) schedule.Add((i * 4, 4, i));

        List<ScreenerBar> setup = [], higher = [];
        List<ReplayEnvelope> events = [];
        foreach (var point in schedule.OrderBy(p => p.Hours + p.Duration).ThenByDescending(p => p.Duration))
        {
            UtcTimestamp open = new(start.AddHours(point.Hours));
            UtcTimestamp close = new(open.Value.AddHours(point.Duration));
            bool signal = point.Duration == 1 && point.Index == 155;
            // Signal bar 155 breaks upper55 (high=104, close=101, vol=3); next bar 156 hits BOTH stop=98 and target=102!
            Bar bar = new($"fixture-v2:{point.Duration}:{point.Index}", new("BTCUSDT"), close, open, close,
                new(100m), new(signal ? 104m : 102m), new(98m), new(101m), new(signal ? 3m : 1m));
            ScreenerBar item = new("official-binance-archive", bar, 100m, close, close, events.Count + 1);
            (point.Duration == 1 ? setup : higher).Add(item);
            events.Add(new("fixture-v2", new(bar, close, close, item.StableSequence, new(close.Value.AddMilliseconds(-1)))));
        }

        FrozenResearchManifest manifest = FrozenResearchManifest.Create("fixture-v2", "fixture", "synthetic-native-fixture",
            ["BTCUSDT"], [], events, "fixture", [new("fixture", "explicit")], [new("fixture", "explicit")],
            "no-orders", "OHLC-reference-not-fills", ["synthetic-v2-fixture"]);
        SignalStudyManifest study = SignalStudyManifest.Create("fixture-v2",
            Enum.GetValues<SignalStudyInputKind>().Select(kind => SignalStudyHashDeclaration.Unknown(kind, "synthetic-fixture-not-OOS-evidence")),
            Enum.GetValues<SignalStudyCriterionKind>().Select(kind => SignalStudyCriterionDeclaration.Unknown(kind, "synthetic-fixture")),
            SignalStudyTemporalSplitPlan.Unknown("fixture"), SignalStudyTrialRegistry.Unknown("fixture"));

        SignalResearchPeriod period = new("fixture", setup[155].CloseTime.Value, setup[155].CloseTime.Value.AddDays(6));
        ResearchExecutionCostProfile costProfile = new(
            "vip0-base-v1", 2m, 5m, 1.5m, new ResearchVolatilitySlippageModel(1m, 0.1m),
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        Dictionary<string, ResearchSymbolFilters> symbolFilters = new(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = new ResearchSymbolFilters(0.1m, 0.001m, 0.001m, 5m)
        };
        SignalRetrospectiveNetCostPolicy netPolicy = new(
            costProfile,
            new([1.0m, 1.5m, 2.0m]),
            new ResearchSizingPolicy(10_000m, 0.01m, 5_000m),
            IntrabarCollisionPolicy.PessimisticStopFirst,
            symbolFilters);

        SignalRetrospectiveRequest request = new(
            "signal-retrospective-v2",
            Path.Combine(Repo, "configs/signal-only.flow-25.example.json"),
            Path.Combine(Repo, "configs/signal-quality.shadow.example.json"),
            Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"),
            7, 1, 96, 525, 10000, new("fixture-shadow", 14, 2), new([period]), netPolicy);

        ResearchFundingSeries marchFunding = new("BTCUSDT", new(["2024-03"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT",
                setup[156].CloseTime.Value.ToUnixTimeMilliseconds(), 8, 0.0001m)
        ]));

        ImmutableValueList<SignalResearchTrial> trials = new(SignalRetrospectiveProtocol.Trials(
                baseline.ResearchStrategies!, baseline.PriceLevelsPolicy!, donchian.DonchianFlowPolicy!.BodyFloor)
            .Where(trial => trial.Family == SetupType.DonchianFlowBreakout && trial.Baseline));

        string directory = Path.Combine(Path.GetTempPath(), "trendbot-replay-v2-" + Guid.NewGuid().ToString("N"));
        List<SignalResearchObservation> records = [];
        try
        {
            Directory.CreateDirectory(directory);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, "trials.json"), CoreJsonSerializer.Serialize(trials));

            SignalRetrospectiveCommand.ReplayCell(
                new(period, "BTCUSDT", "1h", new(setup), new(higher), new(events), manifest, study, marchFunding),
                request, baseline, quality, trials, directory, records, TestContext.Current.CancellationToken);

            SignalResearchObservation observed = Assert.Single(records, row => row.Trial == "baseline-DonchianFlowBreakout-v1");
            Assert.NotNull(observed.NetHoldingOutcomes);

            ResearchNetHoldingOutcome[] fixedOutcomes = observed.NetHoldingOutcomes!
                .Where(o => o.PolicyVersion == "ohlc-reference-FixedTarget-v1")
                .OrderBy(o => o.StressMultiplier)
                .ToArray();
            Assert.Equal([1.0m, 1.5m, 2.0m], fixedOutcomes.Select(o => o.StressMultiplier).ToArray());

            // Pessimistic SL/TP collision resolved to SL (Closed, negative Net PnL)
            Assert.All(fixedOutcomes, o =>
            {
                Assert.Equal(ResearchNetOutcomeState.Closed, o.State);
                Assert.True(o.IntrabarCollisionOccurred);
                Assert.NotNull(o.NetQuotePnl);
                Assert.True(o.NetQuotePnl < 0m);
                Assert.NotNull(o.NetReturnOnNotional);
                Assert.NotNull(o.NetRMultiple);
                Assert.Equal(1, o.FundingEventsApplied);
            });
            Assert.True(fixedOutcomes[0].NetReturnOnNotional > fixedOutcomes[1].NetReturnOnNotional);
            Assert.True(fixedOutcomes[1].NetReturnOnNotional > fixedOutcomes[2].NetReturnOnNotional);
            Assert.True(fixedOutcomes[0].NetRMultiple > fixedOutcomes[1].NetRMultiple);
            Assert.True(fixedOutcomes[1].NetRMultiple > fixedOutcomes[2].NetRMultiple);
            Assert.True(fixedOutcomes[0].Quantity >= fixedOutcomes[1].Quantity);
            Assert.True(fixedOutcomes[1].Quantity >= fixedOutcomes[2].Quantity);

            // Report closes UNKNOWN in v2 while preserving AutomaticExecutionAllowed=false
            SignalRetrospectiveReport.Write(directory, request, records, [], 1);
            using JsonDocument reportDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "report.json")));
            JsonElement root = reportDoc.RootElement;
            Assert.Equal("signal-retrospective-v2", root.GetProperty("version").GetString());
            Assert.False(root.GetProperty("automaticExecutionAllowed").GetBoolean());
            Assert.False(root.GetProperty("statisticalImprovementEstablished").GetBoolean());
            JsonElement netSummary = root.GetProperty("netCostSummary");
            Assert.Equal("MODELED_NET_COMPLETE_NO_EXECUTION_AUTHORITY", netSummary.GetProperty("overallEconomicState").GetString());
            Assert.Equal(3, netSummary.GetProperty("profiles").GetArrayLength());
            Assert.True(netSummary.GetProperty("stressMonotonicityVerified").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public void V2ValidationRejectsMissingStressMultipliersOrNullNetCostPolicy()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveRequest v1 = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.retrospective.example.json")));

        // v1 with NetCostPolicy is rejected; v2 without NetCostPolicy is rejected
        Assert.Throws<ArgumentException>(() => SignalRetrospectiveCommand.Validate(v1 with { Version = "signal-retrospective-v2" }, baseline, donchian));

        ResearchExecutionCostProfile costProfile = new(
            "vip0-base-v1", 2m, 5m, 1.5m, new ResearchVolatilitySlippageModel(1m, 0.1m),
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        SignalRetrospectiveNetCostPolicy missingStress20 = new(
            costProfile, new([1.0m, 1.5m]), new ResearchSizingPolicy(10_000m, 0.01m, 5_000m),
            IntrabarCollisionPolicy.PessimisticStopFirst, new Dictionary<string, ResearchSymbolFilters>(StringComparer.Ordinal));

        Assert.Throws<ArgumentException>(() => SignalRetrospectiveCommand.Validate(
            v1 with { Version = "signal-retrospective-v2", NetCostPolicy = missingStress20 }, baseline, donchian));
    }

    [Fact]
    public void ExampleNetCostV2ConfigDeserializesAndPassesValidation()
    {
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveRequest request = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.net-cost.example.json")));

        SignalRetrospectiveCommand.Validate(request, baseline, donchian);
        Assert.Equal("signal-retrospective-v2", request.Version);
        Assert.NotNull(request.NetCostPolicy);
        Assert.Equal(5m, request.NetCostPolicy!.CostProfile.TakerFeeBps);
        Assert.Equal(2m, request.NetCostPolicy.CostProfile.MakerFeeBps);
        Assert.Equal(ResearchLiquidityRole.Taker, request.NetCostPolicy.CostProfile.EntryLiquidity);
        Assert.Equal(ResearchLiquidityRole.Taker, request.NetCostPolicy.CostProfile.TargetLiquidity);
        Assert.Equal(ResearchLiquidityRole.Taker, request.NetCostPolicy.CostProfile.StopLiquidity);
        Assert.Equal(IntrabarCollisionPolicy.PessimisticStopFirst, request.NetCostPolicy.IntrabarCollision);
        Assert.Equal([1.0m, 1.5m, 2.0m], request.NetCostPolicy.StressMultipliers.ToArray());
        Assert.Equal(5, request.NetCostPolicy.SymbolFilters.Count);
    }
}
