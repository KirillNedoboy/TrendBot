using System.Globalization;
using System.Text;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record Stage3HypothesisEvaluation(
    string HypothesisId,
    string Title,
    PortfolioAggregationSummary Portfolio10x,
    PortfolioAggregationSummary Portfolio15x,
    PortfolioAggregationSummary Portfolio20x,
    StationaryBootstrapResult Bootstrap10x,
    StationaryBootstrapResult Bootstrap15x,
    MultipleTestingHypothesisResult MultipleTesting,
    LeaveOneOutSummary LeaveOneSymbolOut,
    LeaveOneOutSummary LeaveOneWindowOut,
    bool Qualified,
    ImmutableValueList<string> FailedGates);

public sealed record Stage3PortfolioReport(
    string Version,
    string ManifestSha256,
    int TotalTrialsM,
    ResearchStage3Verdict Verdict,
    string VerdictText,
    bool AutomaticExecutionAllowed,
    int TotalPurgedTrainingTrades,
    BlindHoldoutReceipt? BlindHoldoutReceipt,
    ImmutableValueList<string> QualifiedHypotheses,
    ImmutableValueList<Stage3HypothesisEvaluation> Hypotheses);

/// <summary>
/// Stage 3 portfolio statistics and overfitting-protection evaluator and CLI command.
/// Public-only / research-only; never grants live execution authority.
/// </summary>
public static class SignalStage3PortfolioCommand
{
    public const string SubcommandName = "stage3-evaluate";
    public const string ReportVersion = "stage3-portfolio-report-v1";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length != 10
            || args[0] != SignalOnlyCommand.CommandName
            || args[1] != SubcommandName
            || args[2] != "--observations"
            || args[4] != "--manifest"
            || args[6] != "--policy"
            || args[8] != "--output")
        {
            error.WriteLine("Usage: signal-only stage3-evaluate --observations <observations.json> --manifest <ablation-manifest.json> --policy <stage3-policy.json> --output <new-isolated-directory>");
            return 2;
        }

        try
        {
            string observationsPath = Path.GetFullPath(args[3]);
            string manifestPath = Path.GetFullPath(args[5]);
            string policyPath = Path.GetFullPath(args[7]);
            string outputDir = Path.GetFullPath(args[9]);

            if (File.Exists(outputDir) || Directory.Exists(outputDir))
            {
                throw new ArgumentException("A new isolated output directory is required.");
            }

            ImmutableValueList<SignalResearchObservation> observations = CoreJsonSerializer.Deserialize<ImmutableValueList<SignalResearchObservation>>(
                await File.ReadAllTextAsync(observationsPath, cancellationToken).ConfigureAwait(false));
            ResearchAblationMatrixManifest manifest = CoreJsonSerializer.Deserialize<ResearchAblationMatrixManifest>(
                await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false));
            ResearchStage3Policy policy = CoreJsonSerializer.Deserialize<ResearchStage3Policy>(
                await File.ReadAllTextAsync(policyPath, cancellationToken).ConfigureAwait(false));

            string holdoutJournalDir = Path.Combine(Path.GetDirectoryName(outputDir)!, ".stage3-blind-holdout-receipts");
            Stage3PortfolioReport report = Evaluate(
                manifest, observations, policy, new UtcTimestamp(DateTimeOffset.UtcNow), holdoutJournalDir);

            Directory.CreateDirectory(outputDir);
            WriteReport(outputDir, report);
            output.WriteLine(
                $"stage3-evaluate complete; verdict={report.VerdictText}; mTotal={report.TotalTrialsM}; qualified={report.QualifiedHypotheses.Count}; execution=false");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        {
            error.WriteLine($"stage3-evaluate failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    public static Stage3PortfolioReport Evaluate(
        ResearchAblationMatrixManifest manifest,
        IReadOnlyList<SignalResearchObservation> observations,
        ResearchStage3Policy policy,
        UtcTimestamp nowUtc,
        string? blindHoldoutJournalDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(nowUtc);

        manifest.VerifyDeclaredHash();
        string manifestHash = manifest.ComputeManifestSha256();
        ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout(
            policy.WalkForwardFolds, policy.MaxHoldingHorizonHours, policy.BlindHoldout);

        // Enforce single-use blind holdout receipt BEFORE inspecting any outcomes
        BlindHoldoutReceipt? holdoutReceipt = null;
        if (policy.BlindHoldout is { } blindHoldout)
        {
            if (string.IsNullOrWhiteSpace(blindHoldoutJournalDirectory))
            {
                throw new InvalidDataException("Blind holdout evaluation requires an explicit persistent receipt journal directory.");
            }

            ResearchBlindHoldoutJournal journal = new(blindHoldoutJournalDirectory);
            holdoutReceipt = journal.ConsumeOnce(blindHoldout, manifestHash, nowUtc);
        }

        // Project closed unique net outcomes into portfolio trade records
        List<ResearchPortfolioTradeRecord> allOosTrades = [];
        List<ResearchPortfolioTradeRecord> allValidationTrades = [];
        foreach (SignalResearchObservation obs in observations)
        {
            if (obs.Repeated || obs.NetHoldingOutcomes is null)
            {
                continue;
            }

            foreach (ResearchNetHoldingOutcome outcome in obs.NetHoldingOutcomes)
            {
                if (outcome.State != ResearchNetOutcomeState.Closed
                    || outcome.EnteredAtUtc is null
                    || outcome.ExitedAtUtc is null
                    || outcome.EntryNotional is not > 0m
                    || outcome.NetQuotePnl is null
                    || outcome.NetReturnOnNotional is null)
                {
                    continue;
                }

                ResearchPortfolioTradeRecord record = new(
                    obs.Trial,
                    obs.Instrument,
                    obs.Period,
                    obs.Split,
                    outcome.StressMultiplier,
                    outcome.EnteredAtUtc,
                    outcome.ExitedAtUtc,
                    outcome.EntryNotional.Value,
                    outcome.NetQuotePnl.Value,
                    outcome.NetReturnOnNotional.Value,
                    outcome.NetRMultiple);

                if (StringComparer.OrdinalIgnoreCase.Equals(obs.Split, "oos"))
                {
                    // Defense-in-depth: fail closed if ANY OOS trade overlaps the 7 previously viewed retrospective windows
                    foreach (ResearchExcludedWindow viewed in ResearchHistoricalLeakageGuard.ViewedSevenRetrospectiveWindows)
                    {
                        if (viewed.Overlaps(record.EnteredAtUtc.Value, record.ExitedAtUtc.Value))
                        {
                            throw new InvalidDataException(
                                $"OOS trade ({record.HypothesisId} {record.Symbol} {record.EnteredAtUtc.Value:O}..{record.ExitedAtUtc.Value:O}) leaks into previously viewed retrospective window '{viewed.Name}'.");
                        }
                    }

                    allOosTrades.Add(record);
                }
                else
                {
                    allValidationTrades.Add(record);
                }
            }
        }

        // Count purged training trades across all walk-forward folds at 1.0x
        ResearchPortfolioTradeRecord[] baseValidationTrades = allValidationTrades
            .Where(static t => t.StressMultiplier == 1.0m)
            .ToArray();
        int totalPurged = 0;
        foreach (ResearchWalkForwardFoldSpec fold in policy.WalkForwardFolds)
        {
            totalPurged += ResearchHistoricalLeakageGuard.PurgeTrainingTrades(baseValidationTrades, fold).PurgedCount;
        }

        string[] observedWindows = allOosTrades
            .Select(static t => t.Period)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        // Step 1: Per-hypothesis portfolio aggregation, stationary bootstrap, and LOSO/LOWO
        var perHypothesis = new List<(
            ResearchAblationHypothesis Hypothesis,
            PortfolioAggregationSummary P10,
            PortfolioAggregationSummary P15,
            PortfolioAggregationSummary P20,
            StationaryBootstrapResult Boot10,
            StationaryBootstrapResult Boot15,
            LeaveOneOutSummary Loso,
            LeaveOneOutSummary Lowo)>(manifest.Hypotheses.Count);

        List<MultipleTestingInput> mtInputs = new(manifest.Hypotheses.Count);

        foreach (ResearchAblationHypothesis hypothesis in manifest.Hypotheses)
        {
            ResearchPortfolioTradeRecord[] t10 = allOosTrades
                .Where(t => StringComparer.Ordinal.Equals(t.HypothesisId, hypothesis.HypothesisId) && t.StressMultiplier == 1.0m)
                .ToArray();
            ResearchPortfolioTradeRecord[] t15 = allOosTrades
                .Where(t => StringComparer.Ordinal.Equals(t.HypothesisId, hypothesis.HypothesisId) && t.StressMultiplier == 1.5m)
                .ToArray();
            ResearchPortfolioTradeRecord[] t20 = allOosTrades
                .Where(t => StringComparer.Ordinal.Equals(t.HypothesisId, hypothesis.HypothesisId) && t.StressMultiplier == 2.0m)
                .ToArray();

            PortfolioAggregationSummary p10 = ResearchPortfolioSeriesAggregator.Aggregate(t10, policy.Aggregation);
            PortfolioAggregationSummary p15 = ResearchPortfolioSeriesAggregator.Aggregate(t15, policy.Aggregation);
            PortfolioAggregationSummary p20 = ResearchPortfolioSeriesAggregator.Aggregate(t20, policy.Aggregation);

            StationaryBootstrapResult boot10 = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(p10, policy.Bootstrap);
            StationaryBootstrapResult boot15 = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(p15, policy.Bootstrap);

            LeaveOneOutSummary loso = ResearchLeaveOneOutEvaluator.EvaluateLeaveOneSymbolOut(t10, manifest.Symbols, policy.Aggregation);
            LeaveOneOutSummary lowo = ResearchLeaveOneOutEvaluator.EvaluateLeaveOneWindowOut(t10, observedWindows, policy.Aggregation);

            perHypothesis.Add((hypothesis, p10, p15, p20, boot10, boot15, loso, lowo));
            mtInputs.Add(new MultipleTestingInput(
                hypothesis.HypothesisId,
                boot10.OneSidedMeanPValue,
                p10.PerBucketSharpe,
                p10.Buckets.Count,
                p10.Skewness,
                p10.ExcessKurtosis));
        }

        // Step 2: Multiple-testing correction over M_total (441)
        ImmutableValueList<MultipleTestingHypothesisResult> mtResults = ResearchMultipleTestingEvaluator.Evaluate(
            mtInputs, manifest.TotalTrials, policy.MultipleTesting);

        // Step 3: Fail-closed qualification gating
        List<Stage3HypothesisEvaluation> evaluations = new(manifest.Hypotheses.Count);
        List<string> qualifiedIds = [];

        for (int i = 0; i < perHypothesis.Count; i++)
        {
            var item = perHypothesis[i];
            MultipleTestingHypothesisResult mt = mtResults[i];
            List<string> failed = [];

            if (!item.Boot10.SufficientSample)
            {
                failed.Add("insufficient-sample-1.0x");
            }
            if (item.Boot10.MeanBucketReturnCiLower is not > 0.0)
            {
                failed.Add("bootstrap-1.0x-ci-lower-non-positive");
            }
            if (policy.MultipleTesting.RequirePositive15xBootstrapLowerBound
                && (!item.Boot15.SufficientSample || item.Boot15.MeanBucketReturnCiLower is not > 0.0))
            {
                failed.Add("bootstrap-1.5x-ci-lower-non-positive");
            }
            if (policy.MultipleTesting.RequireNonNegative20xNetPnl && item.P20.TotalNetPnlQuote < 0m)
            {
                failed.Add("stress-2.0x-net-pnl-negative");
            }
            if (policy.MultipleTesting.RequireHolmBonferroni
                && (1.0 / (policy.Bootstrap.Iterations + 1.0)) > (policy.MultipleTesting.Alpha / manifest.TotalTrials))
            {
                failed.Add("bootstrap-iterations-insufficient-for-holm");
            }
            if (policy.MultipleTesting.RequireHolmBonferroni && !mt.PassesHolm)
            {
                failed.Add("holm-bonferroni-failed");
            }
            if (policy.MultipleTesting.RequireBhFdr && !mt.PassesBhFdr)
            {
                failed.Add("bh-fdr-failed");
            }
            if (!mt.PassesDsr)
            {
                failed.Add("deflated-sharpe-failed");
            }
            if (policy.MultipleTesting.RequireAllLosoPositive && !item.Loso.AllPositive)
            {
                failed.Add("leave-one-symbol-out-failed");
            }
            if (policy.MultipleTesting.RequireAllLowoPositive && !item.Lowo.AllPositive)
            {
                failed.Add("leave-one-window-out-failed");
            }

            bool qualified = failed.Count == 0;
            if (qualified)
            {
                qualifiedIds.Add(item.Hypothesis.HypothesisId);
            }

            evaluations.Add(new Stage3HypothesisEvaluation(
                item.Hypothesis.HypothesisId,
                item.Hypothesis.Title,
                item.P10,
                item.P15,
                item.P20,
                item.Boot10,
                item.Boot15,
                mt,
                item.Loso,
                item.Lowo,
                qualified,
                new ImmutableValueList<string>(failed)));
        }

        ResearchStage3Verdict verdict = qualifiedIds.Count > 0
            ? ResearchStage3Verdict.QualifiedForStage4ParityOnly
            : ResearchStage3Verdict.NoQualifiedScenario;
        string verdictText = verdict == ResearchStage3Verdict.NoQualifiedScenario
            ? "NO QUALIFIED SCENARIO"
            : "QUALIFIED_FOR_STAGE4_PARITY_ONLY_NO_LIVE_EXECUTION";

        return new Stage3PortfolioReport(
            ReportVersion,
            manifestHash,
            manifest.TotalTrials,
            verdict,
            verdictText,
            AutomaticExecutionAllowed: false,
            totalPurged,
            holdoutReceipt,
            new ImmutableValueList<string>(qualifiedIds),
            new ImmutableValueList<Stage3HypothesisEvaluation>(evaluations));
    }

    public static void WriteReport(string root, Stage3PortfolioReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        SignalQualityStudyCommand.WriteImmutable(
            Path.Combine(root, "stage3-portfolio-report.json"),
            CoreJsonSerializer.Serialize(report));

        StringBuilder md = new();
        md.AppendLine("# Stage 3 — Portfolio Statistics & Overfitting Protection Report");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Verdict:** `{report.VerdictText}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Automatic Execution Allowed:** `{report.AutomaticExecutionAllowed}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Manifest SHA-256:** `{report.ManifestSha256}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Cumulative Trials (`M_total`):** `{report.TotalTrialsM}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Purged Walk-Forward Training Trades:** `{report.TotalPurgedTrainingTrades}`");
        if (report.BlindHoldoutReceipt is { } receipt)
        {
            md.AppendLine(CultureInfo.InvariantCulture, $"- **Blind Holdout Receipt:** `{receipt.HoldoutId}` (consumed `{receipt.ConsumedAtUtc.Value:O}`)");
        }
        md.AppendLine();
        md.AppendLine("| ID | Admitted(1x) | Buckets | NetPnL(1x) | NetPnL(1.5x) | NetPnL(2x) | MaxDD | AnnSharpe | 95% Boot Mean CI | Raw p | Holm p | BH q | DSR | LOSO | LOWO | Qualified |");
        md.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---|---:|---:|---:|---:|---|---|---|");
        foreach (Stage3HypothesisEvaluation h in report.Hypotheses)
        {
            string sharpe = h.Portfolio10x.AnnualizedSharpe?.ToString("0.###", CultureInfo.InvariantCulture) ?? "Unknown";
            string ci = h.Bootstrap10x.SufficientSample
                ? $"[{h.Bootstrap10x.MeanBucketReturnCiLower:0.#####}, {h.Bootstrap10x.MeanBucketReturnCiUpper:0.#####}]"
                : "Insufficient";
            string dsr = h.MultipleTesting.DeflatedSharpeProbability?.ToString("0.####", CultureInfo.InvariantCulture) ?? "Unknown";
            md.AppendLine(CultureInfo.InvariantCulture,
                $"| {h.HypothesisId} | {h.Portfolio10x.AdmittedTrades} | {h.Portfolio10x.Buckets.Count} | {h.Portfolio10x.TotalNetPnlQuote:0.##} | {h.Portfolio15x.TotalNetPnlQuote:0.##} | {h.Portfolio20x.TotalNetPnlQuote:0.##} | {h.Portfolio10x.MaxDrawdownFraction:0.####} | {sharpe} | {ci} | {h.MultipleTesting.RawPValue:0.#####} | {h.MultipleTesting.HolmAdjustedPValue:0.#####} | {h.MultipleTesting.BhFdrQValue:0.#####} | {dsr} | {(h.LeaveOneSymbolOut.AllPositive ? "PASS" : "FAIL")} | {(h.LeaveOneWindowOut.AllPositive ? "PASS" : "FAIL")} | {(h.Qualified ? "YES" : "NO")} |");
        }

        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "stage3-portfolio-summary.md"), md.ToString());
    }
}
