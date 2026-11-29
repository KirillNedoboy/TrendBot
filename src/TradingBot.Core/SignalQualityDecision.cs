using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum SignalQualityHypothesis { StructuralPlan, FlowTrendPullback, FlowCounterTrendReversal, DonchianCloseConfirmation, RevisedStructure }
public enum SignalDecisionStage { MarketData, DataQuality, MarketStructure, HigherTimeframeContext, MarketRegime, StrategySetup, EntryConfirmation, TradePlan, RiskValidation, SignalLifecycle, Publication }
public sealed record SignalStageResult(SignalDecisionStage Stage, TradePlanState State, string Reason);
public sealed record SignalQualityVariant(string Version, SignalQualityHypothesis Hypothesis)
{
    public bool AppliesTo(SetupType family) => Hypothesis switch
    {
        SignalQualityHypothesis.StructuralPlan or SignalQualityHypothesis.RevisedStructure => true,
        SignalQualityHypothesis.DonchianCloseConfirmation => family == SetupType.DonchianFlowBreakout,
        SignalQualityHypothesis.FlowTrendPullback or SignalQualityHypothesis.FlowCounterTrendReversal =>
            family is SetupType.FlowAtrRecovery or SetupType.FlowStochasticRecovery or SetupType.FlowRsiRecovery,
        _ => false
    };
}

public sealed record SignalSetupDetection(string MethodVersion, string SourceEventId,
    UtcTimestamp ClosedAt, UtcTimestamp AvailableAt, long StableSequence, string ClockBasis)
{
    public static SignalSetupDetection Capture(ScreenerBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        return new("core-setup-detection-v1", bar.Bar.EventId, bar.CloseTime,
            bar.ClosedValueAvailableAt, bar.StableSequence, "causal-core-replay");
    }
}

public sealed record SignalEvidenceWindow(string Version, string FullDatasetHash,
    UtcTimestamp LocalVisibleStart, UtcTimestamp HigherVisibleStart);

public sealed record SignalQualityDecisionMaterial(SignalQualityVariant Variant,
    SignalRecord Baseline, SignalEvidenceRecord BaselineEvidence,
    MarketStructureEvidence Local, MarketStructureEvidence Higher,
    MarketRegimeSnapshot LocalRegime, MarketRegimeSnapshot HigherRegime,
    ImmutableValueList<SignalIndicatorPoint> IndicatorTrace, ImmutableValueList<string> InputQualityReasons,
    StructuralTradePlan Plan,
    ImmutableValueList<SignalStageResult> Stages, TradePlanState State,
    string ConfirmationReason, string CancellationRule,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignalSetupDetection? SetupDetection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignalEntryGeometry? EntryGeometry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RevisedSetupCandidate? RevisedSetup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignalMarketQualityObservation? MarketQuality = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignalEvidenceWindow? VisibleWindow = null);

/// <summary>Detached research evidence, deliberately not a SignalRecord accepted by executors.</summary>
public sealed record SignalQualityDecision
{
    public int FormatVersion { get; }
    public string DecisionId { get; }
    public SignalQualityDecisionMaterial Evidence { get; }
    public string ContentHash { get; }
    public bool AutomaticExecutionAllowed { get; }

    [JsonConstructor]
    public SignalQualityDecision(int formatVersion, string decisionId,
        SignalQualityDecisionMaterial evidence, string contentHash)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Baseline);
        ArgumentNullException.ThrowIfNull(evidence.BaselineEvidence);
        ArgumentNullException.ThrowIfNull(evidence.Variant);
        ArgumentNullException.ThrowIfNull(evidence.Local);
        ArgumentNullException.ThrowIfNull(evidence.Higher);
        ArgumentNullException.ThrowIfNull(evidence.Plan);
        ArgumentOutOfRangeException.ThrowIfNotEqual(formatVersion, 1);
        string expectedId = Identity(evidence.Variant, evidence.Baseline.Identity);
        if (decisionId != expectedId || contentHash != SignalContractHash.Compute(evidence))
            throw new ArgumentException("Quality evidence identity or hash mismatch.");
        evidence.BaselineEvidence.ValidateFor(evidence.Baseline.Identity);
        if (evidence.Baseline.EvidenceHash != evidence.BaselineEvidence.RecordHash
            || evidence.Local.Timeline.InstrumentId != evidence.Baseline.Identity.InstrumentId
            || evidence.Local.Timeline.Timeframe != evidence.Baseline.Identity.SetupTimeframe
            || evidence.Local.Timeline.Cursor != evidence.Higher.Timeline.Cursor
            || evidence.Local.Timeline.Cursor != evidence.BaselineEvidence.Provenance.DecisionCut)
            throw new ArgumentException("Quality evidence does not match the saved decision cut.");
        if (evidence.SetupDetection is { } detection
            && (detection.MethodVersion != "core-setup-detection-v1" || detection.ClockBasis != "causal-core-replay"
                || detection.ClosedAt is null || detection.AvailableAt is null
                || detection.AvailableAt.Value < detection.ClosedAt.Value
                || detection.AvailableAt.Value > evidence.Local.Timeline.Cursor.AsOf.Value
                || detection.StableSequence < 0 || detection.StableSequence > evidence.Local.Timeline.Cursor.MaxStableSequence
                || !evidence.Local.Timeline.Frames.Any(frame => frame.Bar.Bar.EventId == detection.SourceEventId
                    && frame.Bar.CloseTime == detection.ClosedAt && frame.Bar.ClosedValueAvailableAt == detection.AvailableAt
                    && frame.Bar.StableSequence == detection.StableSequence)))
            throw new ArgumentException("Setup detection does not match the saved causal Core input.");
        if (evidence.VisibleWindow is { } window)
        {
            SignalContractHash.RequireSha256(window.FullDatasetHash, nameof(evidence));
            if (window.Version != "saved-core-visible-window-v1"
                || evidence.Local.Timeline.Frames.Count == 0 || evidence.Higher.Timeline.Frames.Count == 0
                || evidence.Local.Timeline.Frames[0].Bar.Bar.OpenTime != window.LocalVisibleStart
                || evidence.Higher.Timeline.Frames[0].Bar.Bar.OpenTime != window.HigherVisibleStart)
                throw new ArgumentException("Visible evidence window does not match its saved Core frames.");
        }
        FormatVersion = formatVersion;
        DecisionId = decisionId;
        Evidence = evidence;
        ContentHash = contentHash;
    }

    public static SignalQualityDecision Create(SignalQualityDecisionMaterial evidence) =>
        new(1, Identity(evidence.Variant, evidence.Baseline.Identity), evidence,
            SignalContractHash.Compute(evidence));

    private static string Identity(SignalQualityVariant variant, SignalIdentity baseline) =>
        SignalContractHash.Compute(new { variant, BaselineOpportunity = baseline.SignalId });
}

public static class SignalQualityEvaluator
{
    public static SignalQualityDecision Evaluate(SignalQualityVariant variant,
        SignalRecord baseline, SignalEvidenceRecord baselineEvidence,
        MarketStructureEvidence local, MarketStructureEvidence higher,
        MarketRegimeSnapshot localRegime, MarketRegimeSnapshot higherRegime,
        ImmutableValueList<SignalIndicatorPoint> indicatorTrace,
        SignalEconomicsPolicy economics, ResearchVenueRules venue,
        ImmutableValueList<string> inputQualityReasons, bool isNewOpportunity,
        SignalSetupDetection? setupDetection = null, RevisedSetupCandidate? revisedSetup = null,
        SignalMarketQualityObservation? marketQuality = null, SignalEvidenceWindow? visibleWindow = null)
    {
        ArgumentNullException.ThrowIfNull(variant);
        ContractGuard.RequireText(variant.Version, nameof(variant));
        ContractGuard.RequireDefined(variant.Hypothesis, nameof(variant));
        Direction direction = baseline.Identity.Direction;
        bool flow = baseline.Identity.Family is SetupType.FlowAtrRecovery
            or SetupType.FlowStochasticRecovery or SetupType.FlowRsiRecovery;
        ScreenerBar? current = local.Timeline.Frames.Count == 0 ? null : local.Timeline.Frames[^1].Bar;
        bool referenceMatchesClose = current is not null
            && baseline.ReferencePrice.EventId == current.Bar.EventId
            && baseline.ReferencePrice.Price == current.Close
            && baseline.ReferencePrice.ObservedAt == current.EventTime
            && baseline.ReferencePrice.SourceId == current.SourceId;
        bool knownData = inputQualityReasons.Count == 0 && baselineEvidence.State == SignalEvidenceState.Complete
            && baseline.AssessmentState == SignalAssessmentState.ConfirmedOnClosedBar
            && referenceMatchesClose && higher.Timeline.Frames.Count != 0
            && local.Timeline.State == PriceContextFeatureState.Ready
            && higher.Timeline.State == PriceContextFeatureState.Ready;
        string confirmation = "baseline-confirmed-event";
        TradePlanState entryState = TradePlanState.Ready;
        if (!knownData) Reject(TradePlanState.Unknown, current is not null && !referenceMatchesClose
            ? "entry-reference-does-not-match-current-closed-bar" : "candidate-or-closed-htf-unavailable");
        else if (variant.Hypothesis == SignalQualityHypothesis.RevisedStructure)
        {
            if (revisedSetup is null || revisedSetup.Family != baseline.Identity.Family
                || revisedSetup.Direction != direction || revisedSetup.AlgorithmVersion != baseline.Identity.FamilyAlgorithmVersion
                || revisedSetup.SignalBar != current || revisedSetup.DetectedBar.ClosedValueAvailableAt.Value > current!.ClosedValueAvailableAt.Value
                || !StructuralTradePlanEvaluator.IsZoneEligible(revisedSetup.OpportunityAnchor, local.Timeline.Cursor)
                || !StructuralTradePlanEvaluator.IsZoneEligible(revisedSetup.Invalidation, local.Timeline.Cursor))
                Reject(TradePlanState.Unknown, "independent-core-pattern-evidence-unavailable");
            else confirmation = revisedSetup.Reason;
        }
        else if (variant.Hypothesis is SignalQualityHypothesis.FlowTrendPullback or SignalQualityHypothesis.FlowCounterTrendReversal)
        {
            if (!flow) Reject(TradePlanState.Rejected, "hypothesis-not-applicable-to-family");
            else
            {
                bool reaction = Reacted(direction, local);
                StructuralDirection expected = direction == Direction.Long ? StructuralDirection.Up : StructuralDirection.Down;
                if (!reaction) Reject(TradePlanState.Rejected, "no-confirmed-structural-price-reaction");
                else if (variant.Hypothesis == SignalQualityHypothesis.FlowTrendPullback
                    && (higher.Direction != expected || !ContextHolds(direction, baseline.ReferencePrice.Price.Value, higher)))
                    Reject(higher.Direction == StructuralDirection.Unknown ? TradePlanState.Unknown : TradePlanState.Rejected,
                        "trend-pullback-requires-intact-matching-htf-structure");
                else if (variant.Hypothesis == SignalQualityHypothesis.FlowCounterTrendReversal)
                {
                    StructuralDirection opposing = direction == Direction.Long ? StructuralDirection.Down : StructuralDirection.Up;
                    StructuralEvent? change = local.Events.LastOrDefault(item => item.Kind == StructureEventKind.Choch
                        && item.Direction == direction && item.SourceEventId == baseline.ReferencePrice.EventId);
                    if (higher.Direction != opposing || change is null)
                        Reject(higher.Direction == StructuralDirection.Unknown ? TradePlanState.Unknown : TradePlanState.Rejected,
                            "countertrend-requires-opposing-htf-and-confirmed-local-choch");
                    else confirmation = "structural-reaction-and-local-choch-against-htf";
                }
                else confirmation = "structural-reaction-in-htf-trend";
            }
        }
        else if (variant.Hypothesis == SignalQualityHypothesis.DonchianCloseConfirmation)
        {
            if (baseline.Identity.Family != SetupType.DonchianFlowBreakout)
                Reject(TradePlanState.Rejected, "hypothesis-not-applicable-to-family");
            else
            {
                DonchianChannelEvidence channel = local.Donchian.Single(item => item.Period == 55);
                if (channel.Lower is null || channel.Upper is null) Reject(TradePlanState.Unknown, "prior-donchian-55-unavailable");
                else if (direction == Direction.Long ? baseline.ReferencePrice.Price.Value <= channel.Upper
                    : baseline.ReferencePrice.Price.Value >= channel.Lower)
                    Reject(TradePlanState.Rejected, "wick-break-without-closed-price-confirmation");
                else confirmation = "donchian-prior-55-closed-price-confirmation";
            }
        }
        StructuralTradePlan plan = StructuralTradePlanEvaluator.Evaluate(direction,
            baseline.ReferencePrice.Price.Value, local, higher, economics, venue, revisedSetup?.Invalidation,
            revisedSetup?.Family == SetupType.DonchianFlowBreakout
                ? StructuralTradePlanEvaluator.DonchianTargetObstacles(local, direction) : null);
        TradePlanState state = entryState == TradePlanState.Ready ? plan.State : entryState;
        SignalMarketQualityResult marketAdmission = SignalMarketQualityEvaluator.Evaluate(marketQuality,
            baseline.Identity.InstrumentId, venue, local.Timeline.Cursor, economics);
        if (state == TradePlanState.Ready) state = marketAdmission.State;
        if (!isNewOpportunity) state = TradePlanState.Rejected;
        List<SignalStageResult> stages =
        [
            new(SignalDecisionStage.MarketData, knownData ? TradePlanState.Ready : TradePlanState.Unknown, "saved-causal-closed-inputs"),
            new(SignalDecisionStage.DataQuality, knownData ? TradePlanState.Ready : TradePlanState.Unknown, "baseline-quality-and-independent-structure-quality"),
            new(SignalDecisionStage.MarketStructure, local.Timeline.State == PriceContextFeatureState.Ready ? TradePlanState.Ready : TradePlanState.Unknown, local.FormulaVersion),
            new(SignalDecisionStage.HigherTimeframeContext, higher.Timeline.State == PriceContextFeatureState.Ready ? TradePlanState.Ready : TradePlanState.Unknown, higher.Timeline.Timeframe),
            new(SignalDecisionStage.MarketRegime, TradePlanState.Ready, "shadow-only-not-an-admission-filter"),
            new(SignalDecisionStage.StrategySetup, TradePlanState.Ready, baseline.Identity.FamilyAlgorithmVersion),
            new(SignalDecisionStage.EntryConfirmation, entryState, confirmation),
            new(SignalDecisionStage.TradePlan, plan.State, plan.Reasons.Count == 0 ? plan.FormulaVersion : plan.Reasons[0]),
            new(SignalDecisionStage.RiskValidation, plan.State == TradePlanState.Ready ? marketAdmission.State : plan.State,
                marketAdmission.Reason + ";no-account-budget-or-order-authority"),
            new(SignalDecisionStage.SignalLifecycle, isNewOpportunity ? TradePlanState.Ready : TradePlanState.Rejected, isNewOpportunity ? "existing-baseline-alert-created" : "same-opportunity-already-observed"),
            new(SignalDecisionStage.Publication, state, "detached-research-artifact-no-transport")
        ];
        string cancel = plan.InvalidationLevel is { } level
            ? $"{level.Timeframe}:{level.InvalidationRule}:{level.LevelId}"
            : "unknown-structural-invalidation-no-publication";
        return SignalQualityDecision.Create(new(variant, baseline, baselineEvidence, local, higher,
            localRegime, higherRegime, indicatorTrace, inputQualityReasons, plan, new(stages), state, confirmation, cancel, setupDetection,
            SignalEntryGeometryEvaluator.Evaluate(baseline, local, plan), revisedSetup, marketQuality, visibleWindow));

        void Reject(TradePlanState reasonState, string reason) { entryState = reasonState; confirmation = reason; }
    }

    private static bool ContextHolds(Direction direction, decimal entry, MarketStructureEvidence higher)
    {
        PriceContextLevelRole role = direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance;
        decimal close = higher.Timeline.Frames[^1].Bar.Close.Value;
        foreach (StructuralZone zone in higher.ActiveZones)
        {
            if (zone.Active && zone.Role == role
                && StructuralTradePlanEvaluator.IsZoneEligible(zone, higher.Timeline.Cursor)
                && (direction == Direction.Long ? entry >= zone.Lower && close >= zone.Lower
                    : entry <= zone.Upper && close <= zone.Upper)) return true;
        }
        return false;
    }

    private static bool Reacted(Direction direction, MarketStructureEvidence evidence)
    {
        PriceContextStructureFrame current = evidence.Timeline.Frames[^1];
        PriceContextStructuralLevel? level = direction == Direction.Long ? current.SupportBefore : current.ResistanceBefore;
        if (!current.CertainBefore || level is null) return false;
        return direction == Direction.Long
            ? current.Bar.Bar.Low.Value <= level.Anchor + level.FrozenBuffer
                && current.Bar.Close.Value > level.Anchor && current.Bar.Close.Value > current.Bar.Bar.Open.Value
            : current.Bar.Bar.High.Value >= level.Anchor - level.FrozenBuffer
                && current.Bar.Close.Value < level.Anchor && current.Bar.Close.Value < current.Bar.Bar.Open.Value;
    }
}
