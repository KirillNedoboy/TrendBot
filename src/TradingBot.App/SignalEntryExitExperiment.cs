using System.Security.Cryptography;
using System.Text;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalEntryExitExperimentRow(string PairId, string Instrument, string Timeframe, SetupType Family,
    Direction Direction, string EntryVersion, string ExitVersion, UtcTimestamp ConfirmedAt, string DatasetHash,
    TradePlanState GeometryState, decimal? Stop, decimal? Target, ResearchHoldingTrace? ReferenceOutcome,
    ImmutableValueList<string> Reasons);

/// <summary>Each counterfactual exit is constructed from Core evidence at its own entry clock, never a later confirmation.</summary>
internal static class SignalEntryExitExperiment
{
    public static async Task<ImmutableValueList<SignalEntryExitExperimentRow>> RunAsync(SignalMarketStudyRequest request,
        IReadOnlyList<SignalResearchObservation> candidates, string outputDirectory, CancellationToken cancellationToken,
        bool compareTargetHierarchy = false)
    {
        if (request.FrozenStudyDirectory is null || request.KlineArchiveDirectory is null) return new([]);
        using SignalFrozenStudyReader reader = new(request.FrozenStudyDirectory, request.KlineArchiveDirectory);
        SignalOnlyConfiguration baseline = reader.Baseline;
        SignalOnlyConfiguration donchian = reader.Donchian;
        List<SignalEntryExitExperimentRow> result = [];
        foreach (var cell in candidates.GroupBy(row => (row.Period, row.SetupTimeframe)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string timeframe = cell.Key.SetupTimeframe, higherTimeframe = PublicSignalTimeframes.ContextForSetup(timeframe)!;
            SignalFrozenCell frozen = await reader.ReadAsync(cell.Key.Period, request.Symbol, timeframe, cancellationToken).ConfigureAwait(false);
            FrozenResearchManifest manifest = frozen.Manifest;
            PriceContextFeatureInput full = frozen.Input;
            PriceContextFeatureConfiguration configuration = frozen.Configuration;
            ImmutableValueList<ScreenerBar> setup = full.SetupBars, higher = full.HtfBars;
            MarketStructureSeries localSeries = new(full, configuration, false), higherSeries = new(full, configuration, true);
            List<object> matches = [];
            foreach (var detector in cell.GroupBy(row => (row.Family, row.Direction, row.DetectedAt)))
            {
                SignalResearchObservation[] first = detector.Where(row => row.Trial.StartsWith("baseline-", StringComparison.Ordinal)).ToArray();
                SignalResearchObservation[] second = detector.Where(row => row.Trial.StartsWith("structural-", StringComparison.Ordinal)
                    || row.Trial == "donchian-structural-space-v1").ToArray();
                string pairId = Hash(CoreJsonSerializer.Serialize(new
                {
                    cell.Key.Period,
                    cell.Key.SetupTimeframe,
                    detector.Key.Family,
                    detector.Key.Direction,
                    detector.Key.DetectedAt,
                    request.Symbol
                }));
                matches.Add(new
                {
                    PairId = pairId,
                    Baseline = first.Length,
                    Structural = second.Length,
                    AdmissibleOneToOne = first.Length == 1 && second.Length == 1
                });
                if (first.Length != 1 || second.Length != 1) continue;
                foreach (SignalResearchObservation entry in new[] { first[0], second[0] })
                {
                    ScreenerBar[] visible = setup.Where(bar => bar.ClosedValueAvailableAt.Value <= entry.ConfirmedAt.Value).ToArray();
                    ScreenerBar[] htfVisible = higher.Where(bar => bar.ClosedValueAvailableAt.Value <= entry.ConfirmedAt.Value).ToArray();
                    if (visible.Length == 0 || htfVisible.Length == 0) throw new InvalidDataException("Entry has no causal source prefix.");
                    long sequence = Math.Max(visible[^1].StableSequence, htfVisible[^1].StableSequence);
                    CausalEventCursor cut = new(entry.ConfirmedAt, sequence);
                    MarketStructureEvidence local = localSeries.ObservedAt(cut), htf = higherSeries.ObservedAt(cut);
                    StructuralTradeGeometry structural = StructuralTradePlanEvaluator.ObserveGeometry(entry.Direction, entry.EntryReference,
                        local, htf, additionalObstacles: entry.Family == SetupType.DonchianFlowBreakout
                            ? StructuralTradePlanEvaluator.DonchianTargetObstacles(local, entry.Direction) : null);
                    decimal? stop, target;
                    if (entry.Family == SetupType.DonchianFlowBreakout)
                    {
                        DonchianFlowSignalResult channel = DonchianFlowSignalEvaluator.EvaluateVariant(visible, cut,
                            new("original-described-flow-wick-v1", DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak,
                                donchian.DonchianFlowPolicy!.BodyFloor, 13));
                        stop = entry.Direction == Direction.Long ? channel.Lower13 : channel.Upper13;
                        target = entry.Direction == Direction.Long ? channel.Upper89 : channel.Lower89;
                    }
                    else
                    {
                        PriceContextFeatureInput prefix = new(full.SourceId, full.InstrumentId, timeframe, full.SetupHistoryStart,
                            visible, higherTimeframe, full.HtfHistoryStart, htfVisible, []);
                        PriceContextFeatureResult context = PriceContextFeatureCalculator.Calculate(prefix, cut, configuration);
                        SignalPriceLevels levels = SignalPriceLevelEvaluator.Evaluate(context, visible[^1], entry.Family, entry.Direction, baseline.PriceLevelsPolicy!);
                        stop = levels.StopLoss;
                        target = levels.TakeProfit2;
                    }
                    Observe("baseline-atr-or-channel-exit-at-own-cut-v1", stop, target, stop is not null && target is not null ? TradePlanState.Ready : TradePlanState.Unknown, new([]));
                    Observe("structural-exit-at-own-cut-v1", structural.StopLoss, structural.TakeProfit, structural.State, structural.Reasons);
                    if (compareTargetHierarchy)
                    {
                        StructuralTargetMap targets = StructuralTargetMapEvaluator.Observe(entry.Direction, entry.EntryReference, local, htf);
                        string targetName = "target-map-" + Hash(CoreJsonSerializer.Serialize(new { pairId, entry.Trial }))[..16] + ".json";
                        SignalQualityStudyCommand.WriteImmutable(Path.Combine(outputDirectory, targetName), CoreJsonSerializer.Serialize(targets));
                        decimal? primary = targets.PrimaryObjective is not { } objective ? null
                            : entry.Direction == Direction.Long ? objective.Lower : objective.Upper;
                        Observe(targets.Version, targets.InitialStop, primary, targets.State, targets.Reasons);
                    }
                    void Observe(string exit, decimal? initialStop, decimal? goal, TradePlanState state, ImmutableValueList<string> reasons)
                    {
                        foreach (ResearchHoldingExit holding in Enum.GetValues<ResearchHoldingExit>())
                        {
                            ResearchHoldingTrace? outcome = state == TradePlanState.Ready && initialStop is { } loss && goal is not null
                                ? SignalHoldingOutcomeObserver.ObserveWithTrace(entry.Direction, entry.ConfirmedAt, loss, goal, setup,
                                    new("entry-exit-factorial-" + holding + "-reference-v1", holding,
                                        timeframe == "15m" ? TimeSpan.FromHours(24) : timeframe == "30m" ? TimeSpan.FromHours(48) : TimeSpan.FromHours(96), 0.5m, null)) : null;
                            result.Add(new(pairId, request.Symbol, timeframe, entry.Family, entry.Direction, entry.Trial, exit + "/" + holding,
                                entry.ConfirmedAt, manifest.DatasetContentHash, state, initialStop, goal, outcome, reasons));
                            if (outcome?.Outcome.EnteredAt is not null && outcome.Outcome.ExitedAt is not null
                                && outcome.Outcome.State is ResearchHoldingState.Closed or ResearchHoldingState.Censored or ResearchHoldingState.Ambiguous)
                            {
                                SignalEntryExitExperimentRow savedRow = result[^1];
                                string chartName = "holding-" + Hash(CoreJsonSerializer.Serialize(savedRow))[..16] + ".svg";
                                SignalQualityStudyCommand.WriteImmutable(Path.Combine(outputDirectory, chartName), SignalManagementChartRenderer.Render(savedRow, setup));
                            }
                        }
                    }
                }
            }
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(outputDirectory, "entry-exit-" + cell.Key.Period + "-" + timeframe + "-matching.json"),
                CoreJsonSerializer.Serialize(new { manifest.Identity, manifest.DatasetContentHash, Matches = matches, FreshOutOfSampleClaim = false }));
        }
        return new(result);
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
