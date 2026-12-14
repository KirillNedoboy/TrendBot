using System.Globalization;
using System.Text;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record AblationStressHypothesisMetrics(
    string HypothesisId,
    string Title,
    SetupType Family,
    string SetupTimeframe,
    string ContextTimeframe,
    AblationLaneBCMode LaneBCMode,
    AblationStopMode StopMode,
    AblationExitMode ExitMode,
    AblationContextGateKind ContextGate,
    AblationRegimeFilterKind RegimeFilter,
    decimal StressMultiplier,
    int Observations,
    int Unique,
    int Admitted,
    int RejectedByGate,
    int UnknownByGate,
    int Closed,
    int UnknownOutcome,
    int Wins,
    int Losses,
    decimal? WinRate,
    decimal? NetExpectancyQuote,
    decimal? NetExpectancyR,
    decimal? NetProfitFactor,
    decimal TotalFeesQuote,
    decimal TotalSpreadQuote,
    decimal TotalSlippageQuote,
    decimal TotalFundingQuote,
    decimal TotalNetPnlQuote);

public sealed record AblationMatrixReport(
    string Version,
    string ManifestVersion,
    string DeclaredManifestSha256,
    string ComputedManifestSha256,
    ImmutableValueList<string> Symbols,
    int PriorEvaluatedTrials,
    int MatrixHypothesisCount,
    int TotalTrials,
    ResearchSizingPolicy Sizing,
    ResearchExecutionCostProfile CostProfile,
    ImmutableValueList<decimal> StressMultipliers,
    int CellsReplayed,
    int ExcludedCells,
    string PromotionVerdict,
    ImmutableValueList<AblationStressHypothesisMetrics> Rows);

/// <summary>Executes and summarizes the preregistered H1–H9 ablation matrix inside quality-replay.</summary>
public static class SignalRetrospectiveAblation
{
    public const string RequestVersion = "signal-retrospective-ablation-v1";
    public const string ReportVersion = "ablation-matrix-report-v1";

    public static ImmutableValueList<SignalResearchTrial> BuildRegisteredTrials(
        ResearchAblationMatrixManifest matrix,
        SignalOnlyConfiguration donchian)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(donchian);
        decimal bodyFloor = donchian.DonchianFlowPolicy!.BodyFloor;
        return new ImmutableValueList<SignalResearchTrial>(matrix.Hypotheses.Select(h =>
            new SignalResearchTrial(
                h.HypothesisId,
                h.Family,
                Baseline: h.HypothesisId is "H1" or "H6",
                Revised: null,
                Donchian: h.Family == SetupType.DonchianFlowBreakout
                    ? new DonchianResearchPolicy("ablation-donchian-1h-v1", DonchianTrendModel.LiquidityFlow,
                        DonchianEntryTrigger.WickBreak, bodyFloor, 13)
                    : null)));
    }

    public static ResearchHoldingPolicy HoldingPolicyFor(ResearchAblationHypothesis hypothesis)
    {
        ArgumentNullException.ThrowIfNull(hypothesis);
        ResearchHoldingExit exit = hypothesis.ExitMode == AblationExitMode.Trailing21
            ? ResearchHoldingExit.Trailing21
            : ResearchHoldingExit.FixedTarget;
        TimeSpan horizon = TimeSpan.FromHours(hypothesis.SetupTimeframe == "30m" ? 48 : 96);
        return new ResearchHoldingPolicy($"ablation-{hypothesis.HypothesisId}-{exit}-v1", exit, horizon, 0.5m, null);
    }

    internal static void ReplayCell(
        SignalRetrospectiveCommand.PreparedCell cell,
        SignalRetrospectiveRequest request,
        SignalOnlyConfiguration baseline,
        ResearchAblationMatrixManifest matrix,
        List<SignalResearchObservation> observations,
        CancellationToken cancellationToken,
        Func<string, UtcTimestamp, Direction, bool?>? historicalLaneBC = null)
    {
        ArgumentNullException.ThrowIfNull(cell);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(observations);

        ResearchAblationHypothesis[] activeHypotheses = matrix.Hypotheses
            .Where(h => StringComparer.Ordinal.Equals(h.SetupTimeframe, cell.Timeframe))
            .ToArray();
        if (activeHypotheses.Length == 0)
        {
            return;
        }

        SignalOnlyConfiguration donchianConfig = SignalOnlyConfiguration.Load(request.DonchianConfiguration);
        PublicSignalProfileConfiguration profile = baseline.ProfilesForSymbol(cell.Symbol)
            .FirstOrDefault(item => item.Profile.Setup!.Timeframe == cell.Timeframe)?.Profile ?? donchianConfig.Profile;
        PriceContextFeatureConfiguration configuration = profile.CreatePriceContextConfiguration();
        if (configuration.SetupTimeframe != cell.Timeframe)
        {
            throw new InvalidDataException("Missing exact native timeframe profile for ablation cell.");
        }

        FeatureQualityPolicy ttl = new(null, profile.Setup!.MaximumMarketDataAge, profile.Context!.MaximumMarketDataAge, null);
        LaneASignalEvaluationConfiguration laneConfiguration = new(configuration, ttl, profile.Indicators!.BoundaryMinimumChannelWidth);

        SignalResearchStrategyPolicy baseResearch = baseline.ResearchStrategies!;
        ImmutableValueList<string> cellTf = new([cell.Timeframe]);
        SignalResearchStrategyPolicy baselineReclaimPolicy = new(
            baseResearch.FormatVersion, baseResearch.PolicyVersion, new([]), new([]),
            cellTf, new([]), new([]), new([]), new([]), cellTf,
            baseResearch.StructuralMaximumAgeBars, baseResearch.FlowLookbackBars,
            baseResearch.FlowSmoothingBars, baseResearch.FlowLowerExtreme,
            baseResearch.FlowUpperExtreme, baseResearch.FlowAtrScale,
            baseResearch.CompressionLookbackBars, failedReclaim: null,
            compression: baseResearch.Compression);

        Dictionary<string, SignalResearchStrategyPolicy> reclaimPolicies = new(StringComparer.Ordinal);
        foreach (ResearchAblationHypothesis h in activeHypotheses)
        {
            if (h.Family == SetupType.FailedBreakoutReclaim && h.FailedReclaim is not null)
            {
                reclaimPolicies[h.HypothesisId] = new SignalResearchStrategyPolicy(
                    baseResearch.FormatVersion, baseResearch.PolicyVersion, new([]), new([]),
                    cellTf, new([]), new([]), new([]), new([]), new([]),
                    baseResearch.StructuralMaximumAgeBars, baseResearch.FlowLookbackBars,
                    baseResearch.FlowSmoothingBars, baseResearch.FlowLowerExtreme,
                    baseResearch.FlowUpperExtreme, baseResearch.FlowAtrScale,
                    baseResearch.CompressionLookbackBars, failedReclaim: h.FailedReclaim);
            }
        }

        SignalRetrospectiveNetCostPolicy netPolicy = request.NetCostPolicy!;
        decimal?[] causalAtrBySetupBar = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(cell.Setup, 14);
        ResearchSymbolFilters? symbolFilters = netPolicy.SymbolFilters.TryGetValue(cell.Symbol, out ResearchSymbolFilters? declaredFilters)
            ? declaredFilters : null;

        PriceContextFeatureInput frozenInput = new("official-binance-archive", new(cell.Symbol), cell.Timeframe, cell.Setup[0].Bar.OpenTime,
            cell.Setup, PublicSignalTimeframes.ContextForSetup(cell.Timeframe)!, cell.Higher[0].Bar.OpenTime, cell.Higher, new([]));
        MarketStructureSeries localSeries = new(frozenInput, configuration, false);
        MarketStructureSeries higherSeries = new(frozenInput, configuration, true);

        MarketRegimeSnapshot localRegime = MarketRegimeSnapshot.Initial(new(cell.Symbol), cell.Timeframe, request.Regime);
        Dictionary<string, HashSet<string>> seenIds = activeHypotheses.ToDictionary(
            h => h.HypothesisId, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        Dictionary<string, ScreenerBar> inputs = cell.Setup.Concat(cell.Higher)
            .ToDictionary(bar => bar.Bar.EventId, StringComparer.Ordinal);

        List<ScreenerBar> setup = [];
        List<ScreenerBar> higher = [];
        int durationMinutes = cell.Timeframe == "30m" ? 30 : 60;
        DonchianResearchPolicy donchianPolicy = new("ablation-donchian-1h-v1", DonchianTrendModel.LiquidityFlow,
            DonchianEntryTrigger.WickBreak, donchianConfig.DonchianFlowPolicy!.BodyFloor, 13);

        ReplayRunResult replay = cell.Manifest.RunReplay(cell.Manifest.StreamId, cell.Events, (Action<ReplayStepContext>)(step =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar current = inputs[step.Event.EventId];
            bool localEvent = current.Bar.CloseTime.Value - current.Bar.OpenTime.Value == TimeSpan.FromMinutes(durationMinutes);
            (localEvent ? setup : higher).Add(current);
            if (!localEvent || higher.Count == 0
                || current.CloseTime.Value < cell.Period.ValidationStart.AddMinutes(-baseResearch.StructuralMaximumAgeBars * durationMinutes)
                || current.CloseTime.Value >= cell.Period.OutOfSampleStart.AddHours(request.EntryHours))
            {
                return;
            }

            string? split = current.CloseTime.Value >= cell.Period.ValidationStart
                && current.CloseTime.Value < cell.Period.ValidationStart.AddHours(request.EntryHours)
                ? "validation"
                : current.CloseTime.Value >= cell.Period.OutOfSampleStart ? "oos" : null;
            if (split is null)
            {
                return;
            }

            PriceContextFeatureInput input = new("official-binance-archive", new(cell.Symbol), cell.Timeframe, cell.Setup[0].Bar.OpenTime,
                setup, PublicSignalTimeframes.ContextForSetup(cell.Timeframe)!, cell.Higher[0].Bar.OpenTime, higher, []);
            LaneASignalEvaluationResult lane = LaneASignalEvaluator.Evaluate(input, step.Cursor, laneConfiguration);
            MarketStructureEvidence local = localSeries.ObservedAt(step.Cursor);
            MarketStructureEvidence htf = higherSeries.ObservedAt(step.Cursor);
            localRegime = MarketRegimeProjector.Apply(localRegime, local, request.Regime).Snapshot;

            SignalResearchStrategyEvaluation baselineEval = SignalResearchStrategyEvaluator.Evaluate(lane.PriceContext, baselineReclaimPolicy);
            DonchianFlowSignalResult? donchianResult = cell.Timeframe == "1h"
                ? DonchianFlowSignalEvaluator.EvaluateVariant(setup, step.Cursor, donchianPolicy)
                : null;
            int setupBarIndex = setup.Count - 1;

            foreach (ResearchAblationHypothesis hypothesis in activeHypotheses)
            {
                List<(Direction Direction, ScreenerBar Anchor, decimal? SweepExtreme)> found = [];
                if (hypothesis.Family == SetupType.DonchianFlowBreakout)
                {
                    if (donchianResult is { State: DonchianFlowSignalState.Ready, Direction: { } dir })
                    {
                        ScreenerBar anchor = dir == Direction.Long ? donchianResult.UpperAnchor! : donchianResult.LowerAnchor!;
                        found.Add((dir, anchor, null));
                    }
                }
                else if (hypothesis.Family == SetupType.FailedBreakoutReclaim)
                {
                    SignalResearchStrategyEvaluation eval = reclaimPolicies.TryGetValue(hypothesis.HypothesisId, out SignalResearchStrategyPolicy? custom)
                        ? SignalResearchStrategyEvaluator.Evaluate(lane.PriceContext, custom)
                        : baselineEval;
                    foreach (SignalResearchStrategyCandidate cand in eval.Candidates)
                    {
                        if (cand.Family != SetupType.FailedBreakoutReclaim)
                        {
                            continue;
                        }
                        decimal? sweep = SignalResearchStrategyEvaluator.TryParseSweepExtreme(cand.Reasons, out decimal parsedSweep)
                            ? parsedSweep
                            : ComputeSweepExtreme(setup, cand.SetupDetectionBar.CloseTime.Value, cand.Direction);
                        found.Add((cand.Direction, cand.AnchorBar, sweep));
                    }
                }
                else if (hypothesis.Family == SetupType.VolatilityCompressionExpansion)
                {
                    foreach (SignalResearchStrategyCandidate cand in baselineEval.Candidates)
                    {
                        if (cand.Family == SetupType.VolatilityCompressionExpansion)
                        {
                            found.Add((cand.Direction, cand.AnchorBar, null));
                        }
                    }
                }

                foreach ((Direction direction, ScreenerBar anchor, decimal? sweepExtreme) in found)
                {
                    if (observations.Count >= request.MaximumObservations)
                    {
                        throw new InvalidOperationException("Frozen observation bound exceeded; ablation study incomplete.");
                    }

                    string opportunityId = $"{hypothesis.HypothesisId}:{cell.Symbol}:{cell.Timeframe}:{direction}:{anchor.Bar.EventId}";
                    bool repeated = !seenIds[hypothesis.HypothesisId].Add(opportunityId);

                    List<string> gateReasons = [];
                    TradePlanState state = TradePlanState.Ready;

                    // Gate 1: Lane B/C
                    bool? laneBCAllowed = historicalLaneBC?.Invoke(cell.Symbol, current.ClosedValueAvailableAt, direction);
                    AblationGateEvaluation laneBC = ResearchAblationGates.EvaluateLaneBCGate(hypothesis.LaneBCMode, laneBCAllowed);
                    gateReasons.Add(laneBC.Reason);
                    if (laneBC.State == AblationGateState.Unknown)
                    {
                        state = TradePlanState.Unknown;
                    }
                    else if (laneBC.State == AblationGateState.Rejected)
                    {
                        state = TradePlanState.Rejected;
                    }

                    // Gate 2: v6 context gate (H5 UTC-VWAP or Liquidation)
                    if (state == TradePlanState.Ready && hypothesis.ContextGate != AblationContextGateKind.None)
                    {
                        AblationGateEvaluation ctxGate = ResearchAblationGates.EvaluateUtcVwapGate(
                            setup, setupBarIndex, direction, hypothesis.ContextGate);
                        gateReasons.Add(ctxGate.Reason);
                        if (ctxGate.State == AblationGateState.Unknown)
                        {
                            state = TradePlanState.Unknown;
                        }
                        else if (ctxGate.State == AblationGateState.Rejected)
                        {
                            state = TradePlanState.Rejected;
                        }
                    }

                    // Gate 3: Predeclared regime/funding filter (H8)
                    if (state == TradePlanState.Ready && hypothesis.RegimeFilter == AblationRegimeFilterKind.FundingCrowding)
                    {
                        AblationGateEvaluation fundGate = ResearchAblationGates.EvaluateFundingCrowdingGate(
                            cell.Funding, current.CloseTime.Value, direction, hypothesis.MaxAdverseFundingRateBps!.Value);
                        gateReasons.Add(fundGate.Reason);
                        if (fundGate.State == AblationGateState.Unknown)
                        {
                            state = TradePlanState.Unknown;
                        }
                        else if (fundGate.State == AblationGateState.Rejected)
                        {
                            state = TradePlanState.Rejected;
                        }
                    }

                    // Stop & Target geometry per hypothesis ablation rule
                    decimal? stop = null;
                    decimal? target = null;
                    if (state == TradePlanState.Ready)
                    {
                        if (hypothesis.StopMode == AblationStopMode.DonchianChannel13)
                        {
                            stop = direction == Direction.Long ? donchianResult!.Lower13 : donchianResult!.Upper13;
                            target = hypothesis.ExitMode == AblationExitMode.FixedTarget
                                ? (direction == Direction.Long ? donchianResult!.Upper89 : donchianResult!.Lower89)
                                : null;
                        }
                        else if (hypothesis.StopMode == AblationStopMode.StructuralSweepExtremum)
                        {
                            decimal? atr = causalAtrBySetupBar[setupBarIndex] ?? local.Atr;
                            decimal extreme = sweepExtreme ?? (direction == Direction.Long ? current.Bar.Low.Value : current.Bar.High.Value);
                            if (atr is > 0m && extreme > 0m)
                            {
                                decimal buffer = checked(hypothesis.StructuralStopBufferAtr!.Value * atr.Value);
                                stop = direction == Direction.Long ? extreme - buffer : extreme + buffer;
                                decimal risk = Math.Abs(current.Close.Value - stop.Value);
                                target = hypothesis.ExitMode == AblationExitMode.FixedTarget && risk > 0m
                                    ? (direction == Direction.Long ? current.Close.Value + (2m * risk) : current.Close.Value - (2m * risk))
                                    : null;
                            }
                        }
                        else
                        {
                            SignalPriceLevels levels = SignalPriceLevelEvaluator.Evaluate(
                                lane.PriceContext, current, hypothesis.Family, direction, baseline.PriceLevelsPolicy!);
                            stop = levels.StopLoss;
                            target = hypothesis.ExitMode == AblationExitMode.FixedTarget ? levels.TakeProfit2 : null;
                        }

                        bool validStop = stop is > 0m && (direction == Direction.Long
                            ? stop.Value < current.Close.Value
                            : stop.Value > current.Close.Value);
                        bool validTarget = hypothesis.ExitMode == AblationExitMode.Trailing21
                            || (target is > 0m && (direction == Direction.Long
                                ? target.Value > current.Close.Value
                                : target.Value < current.Close.Value));
                        if (!validStop || !validTarget)
                        {
                            state = TradePlanState.Unknown;
                            gateReasons.Add("ablation-geometry-unavailable-or-invalid");
                        }
                    }

                    ResearchHoldingPolicy holdingPolicy = HoldingPolicyFor(hypothesis);
                    ImmutableValueList<ResearchHoldingOutcome> grossOutcomes = !repeated && state == TradePlanState.Ready && stop is { } sl
                        ? new([SignalHoldingOutcomeObserver.Observe(direction, current.ClosedValueAvailableAt, sl, target, cell.Setup, holdingPolicy)])
                        : new([]);
                    ImmutableValueList<ResearchNetHoldingOutcome> netOutcomes = !repeated && state == TradePlanState.Ready && stop is { } netSl
                        ? ResearchCostStressEvaluator.EvaluateStressSuite(
                            direction, current.ClosedValueAvailableAt, netSl, target, cell.Setup, causalAtrBySetupBar,
                            holdingPolicy, netPolicy.CostProfile, symbolFilters, netPolicy.Sizing, cell.Funding,
                            netPolicy.IntrabarCollision, netPolicy.StressMultipliers)
                        : new([]);

                    decimal? closeLocation = local.CloseLocation is { } loc ? (direction == Direction.Long ? loc : 1m - loc) : null;
                    decimal? breakout = direction == Direction.Long ? donchianResult?.Upper55 : donchianResult?.Lower55;
                    decimal? distance = local.Atr is > 0m && breakout is { } lvl
                        ? (direction == Direction.Long ? current.Close.Value - lvl : lvl - current.Close.Value) / local.Atr : null;

                    observations.Add(new SignalResearchObservation(
                        cell.Period.Name, split, cell.Symbol, cell.Timeframe, htf.Timeline.Timeframe,
                        hypothesis.HypothesisId, hypothesis.Family, direction, opportunityId, repeated,
                        anchor.ClosedValueAvailableAt, current.ClosedValueAvailableAt, localRegime.Confirmed, htf.Direction,
                        current.Close.Value, stop, target, state, new(gateReasons), closeLocation, local.CandleRangeAtr,
                        distance, grossOutcomes, netOutcomes));
                }
            }
        }));

        if (!replay.Succeeded || replay.Diagnostics.Count != 0)
        {
            throw new InvalidDataException("Causal ablation replay failed.", replay.Failure);
        }
    }

    public static AblationMatrixReport BuildReport(
        ResearchAblationMatrixManifest matrix,
        IReadOnlyList<SignalResearchObservation> observations,
        int cellsReplayed,
        int excludedCells)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        ArgumentNullException.ThrowIfNull(observations);

        List<AblationStressHypothesisMetrics> rows = [];
        foreach (ResearchAblationHypothesis hypothesis in matrix.Hypotheses)
        {
            SignalResearchObservation[] hypObs = observations
                .Where(o => StringComparer.Ordinal.Equals(o.Trial, hypothesis.HypothesisId))
                .ToArray();
            SignalResearchObservation[] unique = hypObs.Where(static o => !o.Repeated).ToArray();
            int admitted = unique.Count(static o => o.GeometryState == TradePlanState.Ready);
            int rejectedByGate = unique.Count(static o => o.GeometryState == TradePlanState.Rejected);
            int unknownByGate = unique.Count(static o => o.GeometryState == TradePlanState.Unknown);

            foreach (decimal stress in matrix.StressMultipliers)
            {
                ResearchNetHoldingOutcome[] stressOutcomes = unique
                    .Where(static o => o.NetHoldingOutcomes is not null)
                    .SelectMany(static o => o.NetHoldingOutcomes!)
                    .Where(o => o.StressMultiplier == stress)
                    .ToArray();

                ResearchNetHoldingOutcome[] closed = stressOutcomes
                    .Where(static o => o.State == ResearchNetOutcomeState.Closed && o.NetQuotePnl is not null && o.Costs is not null)
                    .ToArray();
                int unknownOutcome = stressOutcomes.Count(static o => o.State != ResearchNetOutcomeState.Closed);

                decimal[] pnls = closed.Select(static o => o.NetQuotePnl!.Value).ToArray();
                decimal[] rMultiples = closed.Where(static o => o.NetRMultiple is not null).Select(static o => o.NetRMultiple!.Value).ToArray();
                int wins = pnls.Count(static p => p > 0m);
                int losses = pnls.Count(static p => p < 0m);
                decimal winSum = pnls.Where(static p => p > 0m).Sum();
                decimal lossSum = pnls.Where(static p => p < 0m).Sum();

                rows.Add(new AblationStressHypothesisMetrics(
                    hypothesis.HypothesisId,
                    hypothesis.Title,
                    hypothesis.Family,
                    hypothesis.SetupTimeframe,
                    hypothesis.ContextTimeframe,
                    hypothesis.LaneBCMode,
                    hypothesis.StopMode,
                    hypothesis.ExitMode,
                    hypothesis.ContextGate,
                    hypothesis.RegimeFilter,
                    stress,
                    hypObs.Length,
                    unique.Length,
                    admitted,
                    rejectedByGate,
                    unknownByGate,
                    closed.Length,
                    unknownOutcome,
                    wins,
                    losses,
                    closed.Length == 0 ? null : (decimal)wins / closed.Length,
                    closed.Length == 0 ? null : pnls.Sum() / closed.Length,
                    rMultiples.Length == 0 ? null : rMultiples.Sum() / rMultiples.Length,
                    lossSum < 0m ? winSum / -lossSum : null,
                    closed.Sum(static o => o.Costs.Fees),
                    closed.Sum(static o => o.Costs.Spread),
                    closed.Sum(static o => o.Costs.Slippage),
                    closed.Sum(static o => o.Costs.Funding),
                    pnls.Sum()));
            }
        }

        return new AblationMatrixReport(
            ReportVersion,
            matrix.Version,
            matrix.DeclaredManifestSha256 ?? string.Empty,
            matrix.ComputeManifestSha256(),
            matrix.Symbols,
            matrix.PriorEvaluatedTrials,
            matrix.Hypotheses.Count,
            matrix.TotalTrials,
            matrix.Sizing,
            matrix.CostProfile,
            matrix.StressMultipliers,
            cellsReplayed,
            excludedCells,
            "DESCRIPTIVE-ABLATION-ONLY-STAGE-3-REQUIRED",
            new(rows));
    }

    public static void WriteReport(string root, AblationMatrixReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        SignalQualityStudyCommand.WriteImmutable(
            Path.Combine(root, "ablation-report.json"),
            CoreJsonSerializer.Serialize(report));

        StringBuilder md = new();
        md.AppendLine("# Preregistered Ablation Matrix Report (H1–H9)");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Manifest Version:** `{report.ManifestVersion}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Manifest SHA-256:** `{report.ComputedManifestSha256}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Symbols:** `{string.Join(", ", report.Symbols)}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Trial Counter (`M_total`):** `{report.TotalTrials}` (prior `{report.PriorEvaluatedTrials}` + matrix `{report.MatrixHypothesisCount}`)");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Fixed Risk / Trade:** `{report.Sizing.PerTradeRiskFraction.ToString("0.####", CultureInfo.InvariantCulture)}` of `{report.Sizing.InitialEquityUsdt.ToString("0.##", CultureInfo.InvariantCulture)} {report.Sizing.Currency}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Promotion Verdict:** `{report.PromotionVerdict}`");
        md.AppendLine();
        md.AppendLine("| ID | Family | TF | Stress | Unique | Admitted | Rejected | UnknownGate | Closed | UnknownOut | NetExp(R) | NetPF | TotalNetPnL | Fees | Spread | Slip | Funding |");
        md.AppendLine("|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (AblationStressHypothesisMetrics r in report.Rows)
        {
            string fmtR = r.NetExpectancyR?.ToString("0.####", CultureInfo.InvariantCulture) ?? "Unknown";
            string fmtPf = r.NetProfitFactor?.ToString("0.###", CultureInfo.InvariantCulture) ?? "Unknown";
            md.AppendLine(CultureInfo.InvariantCulture, $"| {r.HypothesisId} | {r.Family} | {r.SetupTimeframe}/{r.ContextTimeframe} | {r.StressMultiplier.ToString("0.0", CultureInfo.InvariantCulture)}x | {r.Unique} | {r.Admitted} | {r.RejectedByGate} | {r.UnknownByGate} | {r.Closed} | {r.UnknownOutcome} | {fmtR} | {fmtPf} | {r.TotalNetPnlQuote.ToString("0.##", CultureInfo.InvariantCulture)} | {r.TotalFeesQuote.ToString("0.##", CultureInfo.InvariantCulture)} | {r.TotalSpreadQuote.ToString("0.##", CultureInfo.InvariantCulture)} | {r.TotalSlippageQuote.ToString("0.##", CultureInfo.InvariantCulture)} | {r.TotalFundingQuote.ToString("0.##", CultureInfo.InvariantCulture)} |");
        }
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "ablation-summary.md"), md.ToString());
    }

    private static decimal? ComputeSweepExtreme(List<ScreenerBar> setup, DateTimeOffset sweepStartCloseUtc, Direction direction)
    {
        decimal? extreme = null;
        for (int index = setup.Count - 1; index >= 0; index--)
        {
            ScreenerBar bar = setup[index];
            if (bar.CloseTime.Value < sweepStartCloseUtc)
            {
                break;
            }

            decimal candidate = direction == Direction.Long ? bar.Bar.Low.Value : bar.Bar.High.Value;
            extreme = extreme is null
                ? candidate
                : direction == Direction.Long
                    ? Math.Min(extreme.Value, candidate)
                    : Math.Max(extreme.Value, candidate);
        }

        return extreme;
    }
}
