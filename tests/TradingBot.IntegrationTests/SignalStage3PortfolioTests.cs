using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalStage3PortfolioTests
{
    private static readonly string Repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Fact]
    public void ExampleStage3PolicyDeserializesAndEnforcesCleanWalkForwardAndHoldoutGuards()
    {
        ResearchStage3Policy policy = CoreJsonSerializer.Deserialize<ResearchStage3Policy>(
            File.ReadAllText(Path.Combine(Repo, "signal-quality.stage3-portfolio.example.json")));

        Assert.Equal(ResearchStage3Policy.CurrentVersion, policy.Version);
        Assert.Equal(96, policy.MaxHoldingHorizonHours);
        Assert.Equal(3, policy.Aggregation.MaxOpenPositions);
        Assert.Equal(20000, policy.Bootstrap.Iterations);
        Assert.Equal(3, policy.WalkForwardFolds.Count);
        Assert.NotNull(policy.BlindHoldout);
    }

    [Fact]
    public void Stage3ExplicitlyFlagsInsufficientBootstrapIterationsForHolmAtMTotal441()
    {
        ResearchAblationMatrixManifest manifest = LoadExampleManifest();
        ResearchStage3Policy basePolicy = LoadExamplePolicy();
        // B = 2000 -> min p = 1/2001 = 0.0005 > 0.05/441 = 0.000113 -> Holm mathematically unreachable!
        ResearchStage3Policy lowBPolicy = new(
            basePolicy.Version, basePolicy.MaxHoldingHorizonHours, basePolicy.Aggregation,
            new ResearchBootstrapPolicy(iterations: 2_000, meanBlockLength: 5.0, seed: 42UL),
            basePolicy.MultipleTesting, basePolicy.WalkForwardFolds);

        Stage3PortfolioReport report = SignalStage3PortfolioCommand.Evaluate(
            manifest, [], lowBPolicy, new(new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero)));

        Assert.All(report.Hypotheses, h =>
            Assert.Contains("bootstrap-iterations-insufficient-for-holm", h.FailedGates));
    }

    [Fact]
    public void Stage3ReturnsNoQualifiedScenarioWhenNoHypothesisClearsAllOverfittingGates()
    {
        ResearchAblationMatrixManifest manifest = LoadExampleManifest();
        ResearchStage3Policy basePolicy = LoadExamplePolicy();
        ResearchStage3Policy policy = new(basePolicy.Version, basePolicy.MaxHoldingHorizonHours,
            basePolicy.Aggregation, basePolicy.Bootstrap, basePolicy.MultipleTesting, basePolicy.WalkForwardFolds);

        // Noisy zero-edge OOS outcomes across 2025-01 and 2025-04
        List<SignalResearchObservation> observations = [];
        DateTimeOffset q1 = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 20; i++)
        {
            decimal pnl = i % 2 == 0 ? 40m : -45m;
            observations.Add(BuildSyntheticObservation("H1", "BTCUSDT", "clean-2025-q1", "oos",
                q1.AddDays(i), q1.AddDays(i).AddHours(12), pnl, pnl - 10m, pnl - 20m));
        }

        Stage3PortfolioReport report = SignalStage3PortfolioCommand.Evaluate(
            manifest, observations, policy, new(new(2026, 12, 10, 21, 0, 0, TimeSpan.Zero)));

        Assert.Equal(ResearchStage3Verdict.NoQualifiedScenario, report.Verdict);
        Assert.Equal("NO QUALIFIED SCENARIO", report.VerdictText);
        Assert.False(report.AutomaticExecutionAllowed);
        Assert.Equal(441, report.TotalTrialsM);
        Assert.Empty(report.QualifiedHypotheses);
        Assert.All(report.Hypotheses, h => Assert.False(h.Qualified));
    }

    [Fact]
    public void Stage3QualifiesConsistentCrossSymbolCrossWindowEdgeForStage4ParityOnly()
    {
        ResearchAblationMatrixManifest manifest = LoadExampleManifest();
        ResearchStage3Policy basePolicy = LoadExamplePolicy();
        // Use 20000 bootstrap iterations so finite-sample min p-value = 1/20001 ≈ 0.00005 < 0.05/441 ≈ 0.000113!
        ResearchStage3Policy policy = new(
            basePolicy.Version, basePolicy.MaxHoldingHorizonHours, basePolicy.Aggregation,
            new ResearchBootstrapPolicy(iterations: 20_000, meanBlockLength: 3.0, seed: 777UL, minBuckets: 20, minAdmittedTrades: 20),
            basePolicy.MultipleTesting, basePolicy.WalkForwardFolds);

        List<SignalResearchObservation> observations = [];
        string[] symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
        (string Period, DateTimeOffset Start)[] windows =
        [
            ("clean-2025-q1", new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)),
            ("clean-2025-q2", new(2025, 4, 15, 0, 0, 0, TimeSpan.Zero)),
            ("clean-2025-q3", new(2025, 7, 15, 0, 0, 0, TimeSpan.Zero))
        ];

        // H7 has genuine consistent positive net edge across all 5 symbols and all 3 clean 2025 windows, surviving 1.5x and 2.0x stress!
        int seq = 0;
        foreach (var (period, start) in windows)
        {
            for (int day = 0; day < 25; day++)
            {
                string symbol = symbols[seq % symbols.Length];
                decimal pnl10 = day % 7 == 0 ? -30m : 140m;
                decimal pnl15 = day % 7 == 0 ? -35m : 125m;
                decimal pnl20 = day % 7 == 0 ? -40m : 110m;
                observations.Add(BuildSyntheticObservation("H7", symbol, period, "oos",
                    start.AddDays(day), start.AddDays(day).AddHours(10), pnl10, pnl15, pnl20));
                seq++;
            }
        }

        // Add one validation trade leaking into wf-2025-q1 embargo zone to verify purging count
        observations.Add(BuildSyntheticObservation("H7", "BTCUSDT", "clean-2025-q1", "validation",
            new(2025, 1, 9, 0, 0, 0, TimeSpan.Zero), new(2025, 1, 12, 0, 0, 0, TimeSpan.Zero), 50m, 40m, 30m));

        Stage3PortfolioReport report = SignalStage3PortfolioCommand.Evaluate(
            manifest, observations, policy, new(new(2026, 12, 10, 21, 0, 0, TimeSpan.Zero)));

        Assert.Equal(ResearchStage3Verdict.QualifiedForStage4ParityOnly, report.Verdict);
        Assert.False(report.AutomaticExecutionAllowed);
        Assert.Equal(1, report.TotalPurgedTrainingTrades);
        Assert.Equal(["H7"], report.QualifiedHypotheses.ToArray());

        Stage3HypothesisEvaluation h7 = Assert.Single(report.Hypotheses, h => h.HypothesisId == "H7");
        Assert.True(h7.Qualified);
        Assert.Empty(h7.FailedGates);
        Assert.True(h7.MultipleTesting.PassesHolm);
        Assert.True(h7.MultipleTesting.PassesBhFdr);
        Assert.True(h7.MultipleTesting.PassesDsr);
        Assert.True(h7.LeaveOneSymbolOut.AllPositive);
        Assert.True(h7.LeaveOneWindowOut.AllPositive);
    }

    [Fact]
    public void Stage3FailsClosedWhenAnyOosObservationLeaksIntoViewedSevenRetrospectiveWindows()
    {
        ResearchAblationMatrixManifest manifest = LoadExampleManifest();
        ResearchStage3Policy basePolicy = LoadExamplePolicy();
        ResearchStage3Policy policy = new(basePolicy.Version, basePolicy.MaxHoldingHorizonHours,
            basePolicy.Aggregation, basePolicy.Bootstrap, basePolicy.MultipleTesting, basePolicy.WalkForwardFolds);

        // 2024-11-10 is inside the previously viewed "strong-rise" window!
        SignalResearchObservation leaked = BuildSyntheticObservation(
            "H1", "BTCUSDT", "leaked-period", "oos",
            new(2024, 11, 10, 0, 0, 0, TimeSpan.Zero),
            new(2024, 11, 11, 0, 0, 0, TimeSpan.Zero),
            100m, 90m, 80m);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            SignalStage3PortfolioCommand.Evaluate(
                manifest, [leaked], policy, new(new(2026, 12, 10, 21, 0, 0, TimeSpan.Zero))));
        Assert.Contains("strong-rise", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage3CliWritesReportsAndBlocksSecondManifestOnSameBlindHoldout()
    {
        ResearchAblationMatrixManifest manifest = LoadExampleManifest();
        ResearchStage3Policy policy = LoadExamplePolicy();

        string tempRoot = Path.Combine(Path.GetTempPath(), "trendbot-stage3-cli-" + Guid.NewGuid().ToString("N"));
        string obsPath = Path.Combine(tempRoot, "observations.json");
        string manifestPath = Path.Combine(tempRoot, "ablation-manifest.json");
        string policyPath = Path.Combine(tempRoot, "stage3-policy.json");
        string outDir1 = Path.Combine(tempRoot, "run1");
        string outDir2 = Path.Combine(tempRoot, "run2");
        try
        {
            Directory.CreateDirectory(tempRoot);
            await File.WriteAllTextAsync(obsPath, CoreJsonSerializer.Serialize(new ImmutableValueList<SignalResearchObservation>([])), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(manifestPath, CoreJsonSerializer.Serialize(manifest), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(policyPath, CoreJsonSerializer.Serialize(policy), TestContext.Current.CancellationToken);

            using StringWriter stdout1 = new();
            using StringWriter stderr1 = new();
            int exit1 = await SignalOnlyCommand.RunAsync(
                ["signal-only", "stage3-evaluate", "--observations", obsPath, "--manifest", manifestPath, "--policy", policyPath, "--output", outDir1],
                stdout1, stderr1, TestContext.Current.CancellationToken);

            Assert.Equal(0, exit1);
            Assert.Contains("NO QUALIFIED SCENARIO", stdout1.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(outDir1, "stage3-portfolio-report.json")));
            Assert.True(File.Exists(Path.Combine(outDir1, "stage3-portfolio-summary.md")));

            using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir1, "stage3-portfolio-report.json"), TestContext.Current.CancellationToken));
            Assert.Equal("NO QUALIFIED SCENARIO", doc.RootElement.GetProperty("verdictText").GetString());
            Assert.False(doc.RootElement.GetProperty("automaticExecutionAllowed").GetBoolean());
            Assert.Equal(441, doc.RootElement.GetProperty("totalTrialsM").GetInt32());

            // Now try evaluating a DIFFERENT manifest (priorEvaluatedTrials=433 -> new SHA-256) against the SAME Blind Holdout -> MUST FAIL CLOSED!
            ResearchAblationMatrixManifest secondManifest = new(
                manifest.Version, manifest.Symbols, manifest.Sizing, manifest.CostProfile,
                manifest.StressMultipliers, priorEvaluatedTrials: 433, manifest.Hypotheses);
            secondManifest = secondManifest with { DeclaredManifestSha256 = secondManifest.ComputeManifestSha256() };
            string manifestPath2 = Path.Combine(tempRoot, "ablation-manifest-2.json");
            await File.WriteAllTextAsync(manifestPath2, CoreJsonSerializer.Serialize(secondManifest), TestContext.Current.CancellationToken);

            using StringWriter stdout2 = new();
            using StringWriter stderr2 = new();
            int exit2 = await SignalOnlyCommand.RunAsync(
                ["signal-only", "stage3-evaluate", "--observations", obsPath, "--manifest", manifestPath2, "--policy", policyPath, "--output", outDir2],
                stdout2, stderr2, TestContext.Current.CancellationToken);

            Assert.Equal(1, exit2);
            Assert.Contains("already consumed", stderr2.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(outDir2));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
    }

    private static ResearchAblationMatrixManifest LoadExampleManifest()
    {
        SignalRetrospectiveRequest req = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
            File.ReadAllText(Path.Combine(Repo, "signal-quality.ablation-h1-h9.example.json")));
        return req.AblationMatrix!;
    }

    private static ResearchStage3Policy LoadExamplePolicy() =>
        CoreJsonSerializer.Deserialize<ResearchStage3Policy>(
            File.ReadAllText(Path.Combine(Repo, "signal-quality.stage3-portfolio.example.json")));

    private static SignalResearchObservation BuildSyntheticObservation(
        string hypothesisId,
        string symbol,
        string period,
        string split,
        DateTimeOffset enteredUtc,
        DateTimeOffset exitedUtc,
        decimal netPnl10x,
        decimal netPnl15x,
        decimal netPnl20x)
    {
        ResearchNetHoldingOutcome MakeOutcome(decimal stress, decimal netPnl) =>
            new(
                PolicyVersion: $"ablation-{hypothesisId}-v1",
                CostProfileVersion: "binance-usdm-vip0-conservative-taker-v1",
                StressMultiplier: stress,
                State: ResearchNetOutcomeState.Closed,
                EnteredAtUtc: new(enteredUtc),
                ExitedAtUtc: new(exitedUtc),
                Quantity: 1m,
                EntryReference: 2000m,
                EntryFillPrice: 2000m,
                InitialQuantizedStop: 1950m,
                LastStop: 1950m,
                TargetPrice: 2150m,
                EntryNotional: 2000m,
                GrossQuotePnl: netPnl + 5m,
                Costs: new ResearchNetCostBreakdown(2m, 1.5m, 1m, 0.5m),
                NetQuotePnl: netPnl,
                NetReturnOnNotional: netPnl / 2000m,
                NetReturnPercent: (netPnl / 2000m) * 100m,
                GrossReturnPercent: ((netPnl + 5m) / 2000m) * 100m,
                NetRMultiple: netPnl / 50m,
                IntrabarCollisionOccurred: false,
                FundingEventsApplied: 1,
                FundingAccrualBasis: ResearchFundingSeries.AccrualBasis,
                VenueFilterSourceBasis: ResearchSymbolFilters.DefaultSourceBasis,
                MaximumAdversePercent: -0.5m,
                MaximumFavorablePercent: 3.0m,
                DurationHours: (decimal)(exitedUtc - enteredUtc).TotalHours,
                Reason: "synthetic-stage3-test");

        UtcTimestamp detected = new(enteredUtc.AddHours(-1));
        UtcTimestamp confirmed = new(enteredUtc);
        return new SignalResearchObservation(
            period, split, symbol, "1h", "4h", hypothesisId, SetupType.DonchianFlowBreakout, Direction.Long,
            $"{hypothesisId}:{symbol}:{enteredUtc:O}", false, detected, confirmed,
            MarketRegime.TrendUp, StructuralDirection.Up, 2000m, 1950m, 2150m, TradePlanState.Ready,
            new([]), 0.8m, 1.0m, 0.2m, new([]),
            new([MakeOutcome(1.0m, netPnl10x), MakeOutcome(1.5m, netPnl15x), MakeOutcome(2.0m, netPnl20x)]));
    }
}
