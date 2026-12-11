using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public static partial class SignalRetrospectiveCommand
{
    private sealed record FrozenScenarioStop(Direction Direction, decimal Price);
    internal static void ReplayCell(PreparedCell cell, SignalRetrospectiveRequest request, SignalOnlyConfiguration baseline,
        SignalQualityStudyPolicy quality, ImmutableValueList<SignalResearchTrial> allTrials, string root,
        List<SignalResearchObservation> observations, CancellationToken cancellationToken, HashSet<string>? representatives = null)
    {
        SignalOnlyConfiguration donchianConfiguration = SignalOnlyConfiguration.Load(request.DonchianConfiguration);
        PublicSignalProfileConfiguration profile = baseline.ProfilesForSymbol(cell.Symbol)
            .FirstOrDefault(item => item.Profile.Setup!.Timeframe == cell.Timeframe)?.Profile ?? donchianConfiguration.Profile;
        PriceContextFeatureConfiguration configuration = profile.CreatePriceContextConfiguration();
        if (configuration.SetupTimeframe != cell.Timeframe) throw new InvalidDataException("Missing exact native timeframe profile.");
        FeatureQualityPolicy ttl = new(null, profile.Setup!.MaximumMarketDataAge, profile.Context!.MaximumMarketDataAge, null);
        LaneASignalEvaluationConfiguration laneConfiguration = new(configuration, ttl, profile.Indicators!.BoundaryMinimumChannelWidth);
        SignalResearchTrial[] trials = allTrials.Where(trial => cell.Timeframe != "15m" || trial.Family != SetupType.DonchianFlowBreakout).ToArray();
        SignalResearchStrategyPolicy research = trials.FirstOrDefault(trial => trial.Revised is not null)?.Revised!.Research ?? baseline.ResearchStrategies!;
        Dictionary<string, RevisedSetupSnapshot> patterns = trials.Where(trial => trial.Revised is not null)
            .ToDictionary(trial => trial.Version, trial => RevisedSetupSnapshot.Initial(new(cell.Symbol), cell.Timeframe, trial.Revised!), StringComparer.Ordinal);
        SignalScenarioPolicySet policies = new(1, new(1, "shadow-timeframe-expiry-v1", TimeSpan.FromHours(cell.Timeframe == "15m" ? 24 : cell.Timeframe == "30m" ? 48 : 96)),
            new(1, "independent-structural-anchor-v1", TimeSpan.Zero, true, true), new(1, "explicit-structure-only-v1", true, false));
        SignalScenarioProjectionEngine engine = new(policies);
        Dictionary<string, SignalScenarioProjectionSnapshot> lifecycle = trials.Where(trial => trial.Revised is not null)
            .ToDictionary(trial => trial.Version, _ => engine.CreateInitialSnapshot(), StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, FrozenScenarioStop>> guards = trials.Where(trial => trial.Revised is not null)
            .ToDictionary(trial => trial.Version, _ => new Dictionary<string, FrozenScenarioStop>(StringComparer.Ordinal), StringComparer.Ordinal);
        HashSet<string> baselineIdentities = new(StringComparer.Ordinal);
        HashSet<string> charted = representatives ?? new(StringComparer.Ordinal);
        Dictionary<string, long> diagnostics = new(StringComparer.Ordinal);
        MarketRegimeSnapshot localRegime = MarketRegimeSnapshot.Initial(new(cell.Symbol), cell.Timeframe, request.Regime);
        MarketRegimeSnapshot higherRegime = MarketRegimeSnapshot.Initial(new(cell.Symbol), PublicSignalTimeframes.ContextForSetup(cell.Timeframe)!, request.Regime);
        string profileHash = Hash(new
        {
            configuration,
            research,
            trials,
            policies
        });
        List<ScreenerBar> setup = [], higher = [];
        ImmutableValueList<ResearchHoldingPolicy> holdingPolicies = SignalRetrospectiveProtocol.Exits(cell.Timeframe);
        decimal?[]? causalAtrBySetupBar = request.NetCostPolicy is null ? null : SignalNetHoldingEvaluator.ComputeCausalRmaAtr(cell.Setup, 14);
        ResearchSymbolFilters? symbolFilters = request.NetCostPolicy is { } netCfg
            && netCfg.SymbolFilters.TryGetValue(cell.Symbol, out ResearchSymbolFilters? declaredFilters)
            ? declaredFilters : null;
        PriceContextFeatureInput frozenInput = new("official-binance-archive", new(cell.Symbol), cell.Timeframe, cell.Setup[0].Bar.OpenTime,
            cell.Setup, PublicSignalTimeframes.ContextForSetup(cell.Timeframe)!, cell.Higher[0].Bar.OpenTime, cell.Higher, new([]));
        MarketStructureSeries localSeries = new(frozenInput, configuration, false), higherSeries = new(frozenInput, configuration, true);
        CausalEventCursor fullCut = new(new(cell.Setup.Concat(cell.Higher).Max(bar => bar.ClosedValueAvailableAt.Value)),
            Math.Max(cell.Setup[^1].StableSequence, cell.Higher[^1].StableSequence));
        PriceContextFeatureResult fullContext = PriceContextFeatureCalculator.Calculate(frozenInput, fullCut, configuration);
        Dictionary<SetupType, ImmutableValueList<SignalIndicatorPoint>> cachedTraces = FlowFamilies.ToDictionary(family => family,
            family => SignalResearchStrategyEvaluator.TraceIndicators(fullContext, research, family, out _));
        bool useTraceCache = cachedTraces.Values.All(trace => trace.Count != 0);
        Dictionary<SetupType, Dictionary<string, SignalIndicatorPoint>> waveByEvent = cachedTraces.ToDictionary(item => item.Key,
            item => item.Value.ToDictionary(point => point.SourceEventId, StringComparer.Ordinal));
        Dictionary<string, ScreenerBar> inputs = cell.Setup.Concat(cell.Higher).ToDictionary(bar => bar.Bar.EventId, StringComparer.Ordinal);
        ReplayRunResult replay = cell.Manifest.RunReplay(cell.Manifest.StreamId, cell.Events, (Action<ReplayStepContext>)(step =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar current = inputs[step.Event.EventId];
            bool localEvent = current.Bar.CloseTime.Value - current.Bar.OpenTime.Value == TimeSpan.FromMinutes(Duration(cell.Timeframe));
            (localEvent ? setup : higher).Add(current);
            if (!localEvent || higher.Count == 0 || current.CloseTime.Value < cell.Period.ValidationStart.AddMinutes(-research.StructuralMaximumAgeBars * Duration(cell.Timeframe))
                || current.CloseTime.Value >= cell.Period.OutOfSampleStart.AddHours(request.EntryHours)) return;
            PriceContextFeatureInput input = new("official-binance-archive", new(cell.Symbol), cell.Timeframe, cell.Setup[0].Bar.OpenTime,
                setup, PublicSignalTimeframes.ContextForSetup(cell.Timeframe)!, cell.Higher[0].Bar.OpenTime, higher, []);
            LaneASignalEvaluationResult lane = LaneASignalEvaluator.Evaluate(input, step.Cursor, laneConfiguration);
            MarketStructureEvidence local = localSeries.ObservedAt(step.Cursor);
            MarketStructureEvidence htf = higherSeries.ObservedAt(step.Cursor);
            localRegime = MarketRegimeProjector.Apply(localRegime, local, request.Regime).Snapshot;
            if (htf.Timeline.Frames.Count != 0 && htf.Timeline.Frames[^1].Bar.Bar.EventId != higherRegime.SourceEventId)
                higherRegime = MarketRegimeProjector.Apply(higherRegime, htf, request.Regime).Snapshot;
            string? split = current.CloseTime.Value >= cell.Period.ValidationStart && current.CloseTime.Value < cell.Period.ValidationStart.AddHours(request.EntryHours)
                ? "validation" : current.CloseTime.Value >= cell.Period.OutOfSampleStart ? "oos" : null;
            SignalResearchStrategyEvaluation legacy = SignalResearchStrategyEvaluator.Evaluate(lane.PriceContext, research);
            Dictionary<SetupType, ImmutableValueList<SignalIndicatorPoint>> traces = cachedTraces;
            if (!useTraceCache)
            {
                traces = FlowFamilies.ToDictionary(family => family,
                    family => SignalResearchStrategyEvaluator.TraceIndicators(lane.PriceContext, research, family, out _));
            }
            ImmutableValueList<string> reasons = new(local.Timeline.Reasons.Concat(htf.Timeline.Reasons));
            Count("bars:" + (split ?? "warmup"));
            Count("structure:" + local.Timeline.State);
            Count("htf:" + htf.Timeline.State);
            Count("regime:" + (split ?? "warmup") + ":" + localRegime.Confirmed);
            foreach (string reason in reasons) Count("quality:" + reason);
            foreach (string reason in legacy.UnknownReasons) Count("baseline:" + reason);
            foreach (SignalResearchTrial trial in trials)
            {
                DonchianFlowSignalResult? donchian = trial.Donchian is null ? null : DonchianFlowSignalEvaluator.EvaluateVariant(setup, step.Cursor, trial.Donchian);
                if (trial.Baseline)
                {
                    foreach (var candidate in LegacyCandidates(trial.Family, lane, legacy, donchian))
                    {
                        string id = Hash(new
                        {
                            cell.Symbol,
                            cell.Timeframe,
                            trial.Version,
                            candidate.Direction,
                            candidate.Anchor.Bar.EventId
                        });
                        bool repeated = !baselineIdentities.Add(id);
                        if (split is null) continue;
                        decimal? stop, target;
                        if (trial.Family == SetupType.DonchianFlowBreakout)
                        {
                            stop = candidate.Direction == Direction.Long ? donchian!.Lower13 : donchian!.Upper13;
                            target = candidate.Direction == Direction.Long ? donchian!.Upper89 : donchian!.Lower89;
                        }
                        else
                        {
                            SignalPriceLevels levels = SignalPriceLevelEvaluator.Evaluate(lane.PriceContext, current, trial.Family, candidate.Direction, baseline.PriceLevelsPolicy!, candidate.StructuralExtreme);
                            stop = levels.StopLoss;
                            target = levels.TakeProfit2;
                        }
                        bool ordered = stop is > 0m && target is > 0m && (candidate.Direction == Direction.Long
                            ? stop < current.Close.Value && target > current.Close.Value : stop > current.Close.Value && target < current.Close.Value);
                        AddObservation(trial, candidate.Direction, candidate.Anchor.ClosedValueAvailableAt, id, repeated, stop, target,
                            ordered ? TradePlanState.Ready : TradePlanState.Unknown, new(ordered ? [] : ["baseline-levels-unavailable-or-wrong-side"]), donchian);
                    }
                    continue;
                }
                SignalScenarioProjectionSnapshot projection = lifecycle[trial.Version];
                long sequence = checked(current.StableSequence * (request.MaximumObservations + 2L));
                if (projection.Episodes.Any(episode => episode.State == SignalScenarioEpisodeState.Active))
                    projection = engine.Apply(projection, SignalScenarioInput.Observe(trial.Version, current.Bar.EventId + ":observe",
                    current.EventTime, current.ClosedValueAvailableAt, sequence)).NextSnapshot;
                foreach (SignalScenarioEpisode episode in projection.Episodes)
                {
                    if (episode.State != SignalScenarioEpisodeState.Active || !guards[trial.Version].TryGetValue(episode.Identity.SignalId, out FrozenScenarioStop? frozen)) continue;
                    if (frozen.Direction == Direction.Long ? current.Close.Value >= frozen.Price : current.Close.Value <= frozen.Price) continue;
                    projection = engine.Apply(projection, SignalScenarioInput.Invalidate(trial.Version,
                        current.Bar.EventId + ":invalidate:" + episode.Identity.SignalId, episode.Identity.SignalId,
                        "closed-structural-invalidation", current.EventTime, current.ClosedValueAvailableAt, ++sequence)).NextSnapshot;
                }
                traces.TryGetValue(trial.Family, out ImmutableValueList<SignalIndicatorPoint>? trace);
                decimal? wave = useTraceCache && waveByEvent.TryGetValue(trial.Family, out Dictionary<string, SignalIndicatorPoint>? byEvent)
                    ? byEvent.TryGetValue(current.Bar.EventId, out SignalIndicatorPoint? point) ? point.Value : null
                    : trace is not null && trace.Count != 0 && trace[^1].SourceEventId == current.Bar.EventId ? trace[^1].Value : null;
                RevisedSetupEvaluation evaluation = RevisedSignalSetupEvaluator.Apply(patterns[trial.Version], new(local, htf, wave, donchian, reasons), trial.Revised!);
                patterns[trial.Version] = evaluation.Snapshot;
                foreach (string reason in evaluation.Diagnostics) Count("pattern:" + trial.Version + ":" + reason);
                foreach (RevisedSetupCandidate candidate in evaluation.Candidates)
                {
                    SignalScenarioAnchor anchor = RevisedSignalRecordFactory.CreateAnchor(candidate, local);
                    SignalScenarioProjectionTransition transition = engine.Apply(projection,
                        SignalScenarioInput.Confirm(trial.Version, current.Bar.EventId + ":" + candidate.Direction, anchor,
                            current.EventTime, current.ClosedValueAvailableAt, ++sequence));
                    projection = transition.NextSnapshot;
                    bool repeated = !transition.EmittedEvents.Any(item => item.Kind == SignalScenarioEventKind.AlertCreated);
                    ImmutableValueList<StructuralZone>? extra = candidate.Family == SetupType.DonchianFlowBreakout
                        ? StructuralTradePlanEvaluator.DonchianTargetObstacles(local, candidate.Direction) : null;
                    StructuralTradeGeometry geometry = StructuralTradePlanEvaluator.ObserveGeometry(candidate.Direction, current.Close.Value, local, htf, candidate.Invalidation, extra);
                    if (!repeated && geometry.State == TradePlanState.Ready && geometry.StopLoss is { } frozenStop)
                        guards[trial.Version].Add(anchor.Identity.SignalId, new(candidate.Direction, frozenStop));
                    if (split is null) continue;
                    AddObservation(trial, candidate.Direction, candidate.DetectedBar.ClosedValueAvailableAt, anchor.Identity.SignalId,
                        repeated, geometry.StopLoss, geometry.TakeProfit, geometry.State, geometry.Reasons, donchian);
                    if (!repeated && charted.Add(cell.Timeframe + ":" + trial.Version))
                    {
                        SignalQualityVariant variant = new(trial.Version, SignalQualityHypothesis.RevisedStructure);
                        var saved = RevisedSignalRecordFactory.Create(candidate, local, htf, profileHash);
                        MarketStructureEvidence chartLocal = SignalDecisionVisibleEvidence.Window(localSeries.ObservedAt(step.Cursor, true), candidate.DetectedBar.ClosedValueAvailableAt);
                        MarketStructureEvidence chartHigher = SignalDecisionVisibleEvidence.Window(higherSeries.ObservedAt(step.Cursor, true));
                        SignalEvidenceWindow window = new("saved-core-visible-window-v1", cell.Manifest.DatasetContentHash,
                            chartLocal.Timeline.Frames[0].Bar.Bar.OpenTime, chartHigher.Timeline.Frames[0].Bar.Bar.OpenTime);
                        ImmutableValueList<SignalIndicatorPoint> chartTrace = trial.Donchian is not null
                            ? DonchianFlowSignalEvaluator.TraceVariantIndicators(cell.Setup, step.Cursor, trial.Donchian)
                            : trace ?? new([]);
                        SignalQualityDecision decision = SignalQualityEvaluator.Evaluate(variant, saved.Signal, saved.Evidence, chartLocal, chartHigher,
                            localRegime, higherRegime, new(chartTrace.Where(point =>
                                point.AvailableAt.Value <= step.Cursor.AsOf.Value && point.StableSequence <= step.Cursor.MaxStableSequence
                                && point.ClosedAt.Value > window.LocalVisibleStart.Value)), quality.Economics,
                            quality.VenueRules.TryGetValue(cell.Symbol, out ResearchVenueRules? venue) ? venue : new("BINANCE_USDM", null),
                            reasons, true, SignalSetupDetection.Capture(candidate.DetectedBar), candidate, visibleWindow: window);
                        string directory = Path.Combine(root, "decisions", cell.Period.Name, cell.Symbol, cell.Timeframe);
                        SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, decision.DecisionId + ".json"), CoreJsonSerializer.Serialize(decision));
                        SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, decision.DecisionId + ".svg"), SignalDecisionChartRenderer.Render(decision));
                    }
                }
                lifecycle[trial.Version] = projection;
            }

            void AddObservation(SignalResearchTrial trial, Direction direction, UtcTimestamp detected, string id, bool repeated,
                decimal? stop, decimal? target, TradePlanState state, ImmutableValueList<string> rejectionReasons, DonchianFlowSignalResult? dc)
            {
                if (observations.Count >= request.MaximumObservations) throw new InvalidOperationException("Frozen observation bound exceeded; study incomplete.");
                decimal? closeLocation = local.CloseLocation is { } location ? direction == Direction.Long ? location : 1m - location : null;
                decimal? breakout = direction == Direction.Long ? dc?.Upper55 : dc?.Lower55;
                decimal? distance = local.Atr is > 0m && breakout is { } level
                    ? (direction == Direction.Long ? current.Close.Value - level : level - current.Close.Value) / local.Atr : null;
                ImmutableValueList<ResearchHoldingOutcome> outcomes = !repeated && state == TradePlanState.Ready && stop is { } sl
                    ? new(holdingPolicies.Select(exit => SignalHoldingOutcomeObserver.Observe(direction,
                        current.ClosedValueAvailableAt, sl, target, cell.Setup, exit))) : new([]);
                ImmutableValueList<ResearchNetHoldingOutcome>? netOutcomes = null;
                if (request.NetCostPolicy is { } netPolicy)
                {
                    netOutcomes = !repeated && state == TradePlanState.Ready && stop is { } netStop
                        ? new(holdingPolicies.SelectMany(exit => ResearchCostStressEvaluator.EvaluateStressSuite(
                            direction, current.ClosedValueAvailableAt, netStop, target, cell.Setup, causalAtrBySetupBar!,
                            exit, netPolicy.CostProfile, symbolFilters, netPolicy.Sizing, cell.Funding,
                            netPolicy.IntrabarCollision, netPolicy.StressMultipliers)))
                        : new([]);
                }
                observations.Add(new(cell.Period.Name, split!, cell.Symbol, cell.Timeframe, htf.Timeline.Timeframe, trial.Version,
                    trial.Family, direction, id, repeated, detected, current.ClosedValueAvailableAt, localRegime.Confirmed, htf.Direction,
                    current.Close.Value, stop, target, state, rejectionReasons, closeLocation, local.CandleRangeAtr, distance, outcomes, netOutcomes));
            }
        }));
        if (!replay.Succeeded || replay.Diagnostics.Count != 0) throw new InvalidDataException("Causal replay failed.", replay.Failure);
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "checkpoints", cell.Period.Name, cell.Symbol, cell.Timeframe + ".json"),
            CoreJsonSerializer.Serialize(new
            {
                patterns,
                lifecycle,
                guards,
                localRegime,
                higherRegime,
                cell.Manifest.Identity
            }));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "diagnostics", cell.Period.Name, cell.Symbol, cell.Timeframe + ".json"),
            CoreJsonSerializer.Serialize(new
            {
                cell.Period.Name,
                cell.Symbol,
                cell.Timeframe,
                FullDatasetHash = cell.Manifest.DatasetContentHash,
                Counts = diagnostics.OrderBy(item => item.Key, StringComparer.Ordinal).ToDictionary(item => item.Key, item => item.Value)
            }));

        void Count(string reason) => diagnostics[reason] = diagnostics.GetValueOrDefault(reason) + 1;
    }

    private static IEnumerable<(Direction Direction, ScreenerBar Anchor, decimal? StructuralExtreme)> LegacyCandidates(SetupType family,
        LaneASignalEvaluationResult lane, SignalResearchStrategyEvaluation research, DonchianFlowSignalResult? donchian)
    {
        if (family == SetupType.DonchianFlowBreakout)
        {
            if (donchian is { State: DonchianFlowSignalState.Ready, Direction: { } direction })
                yield return (direction, direction == Direction.Long ? donchian.UpperAnchor! : donchian.LowerAnchor!, null);
            yield break;
        }
        if (family is not (SetupType.BoundaryRejection or SetupType.CenterRetest))
        {
            foreach (SignalResearchStrategyCandidate candidate in research.Candidates)
            {
                if (candidate.Family != family) continue;
                decimal? structuralExtreme = family == SetupType.FailedBreakoutReclaim
                    && SignalResearchStrategyEvaluator.TryParseSweepExtreme(candidate.Reasons, out decimal parsedSweepExtreme)
                    ? parsedSweepExtreme
                    : null;
                yield return (candidate.Direction, candidate.AnchorBar, structuralExtreme);
            }
            yield break;
        }
        foreach (Direction direction in Enum.GetValues<Direction>())
        {
            bool confirmed = family == SetupType.BoundaryRejection
                ? (direction == Direction.Long ? lane.BoundaryRejection.Long : lane.BoundaryRejection.Short).IsReady
                : (direction == Direction.Long ? lane.CenterRetest.Long : lane.CenterRetest.Short).IsReady;
            if (!confirmed) continue;
            PriceContextPivotKind kind = direction == Direction.Long ? PriceContextPivotKind.Low : PriceContextPivotKind.High;
            ScreenerBar? anchor = lane.PriceContext.ConfirmedPivots.Pivots.Where(pivot => pivot.Kind == kind
                && pivot.PivotBar.EventTime.Value < lane.PriceContext.Cursor.AsOf.Value).LastOrDefault()?.PivotBar;
            if (anchor is not null) yield return (direction, anchor, null);
        }
    }
}
