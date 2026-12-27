using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed partial class SignalOnlyInstrumentConsumer
{
    private Dictionary<(SetupType Family, Direction Direction), EntryAttempt>? _entryAttempts;
    private string _processingStage = "restore-pending-inputs";
    private string? _processingInputEventId;
    private long? _processingIntakeSequence;
    private string? _processingSignalId;

    internal SignalOnlyProcessingContext ProcessingContext => new(Symbol, _feed.SetupTimeframe,
        _processingStage, _processingInputEventId, _processingIntakeSequence, _processingSignalId);

    private void ProcessExperimentalDecision(NativePublicKlineEvaluation evaluation,
        string inputEventId, string inputHash, UtcTimestamp eventTime,
        UtcTimestamp availabilityTime, long intakeSequence, bool isRecovery)
    {
        UtcTimestamp sourceAvailabilityTime = availabilityTime;
        if (availabilityTime.Value < eventTime.Value)
            availabilityTime = eventTime;
        if (_currentState.Checkpoint is { } checkpoint
            && availabilityTime.Value < checkpoint.AvailabilityTime.Value)
            availabilityTime = checkpoint.AvailabilityTime;
        _processingInputEventId = inputEventId;
        _processingIntakeSequence = intakeSequence;
        _processingSignalId = null;
        _entryAttempts = [];
        if (_donchianFlowPolicy is not null) AddFamily(SetupType.DonchianFlowBreakout);
        if (_researchStrategies?.FailedReclaimTimeframes.Contains(_feed.SetupTimeframe) == true)
            AddFamily(SetupType.FailedBreakoutReclaim);
        if (_researchStrategies?.CompressionTimeframes.Contains(_feed.SetupTimeframe) == true)
            AddFamily(SetupType.VolatilityCompressionExpansion);
        try
        {
            _processingStage = "bober-diagnostic-evidence";
            PrepareExperimentalEvidence(evaluation, inputEventId);
            _processingStage = "donchian-evaluation";
            if (_donchianFlowPolicy is not null)
                ProcessDonchianFlow(evaluation, inputEventId, inputHash, availabilityTime, intakeSequence, isRecovery);
            if (evaluation.IsReady && _researchStrategies is not null)
            {
                _processingStage = "research-confirmation";
                SignalResearchStrategyEvaluation research = SignalResearchStrategyEvaluator.Evaluate(
                    evaluation.LaneA.PriceContext, _researchStrategies, RecordResearchObservation);
                foreach (EntryAttempt attempt in _entryAttempts.Values.Where(static item =>
                    item.Family is SetupType.FailedBreakoutReclaim or SetupType.VolatilityCompressionExpansion))
                {
                    if (research.UnknownReasons.Count != 0 && attempt.Status == "NotEvaluated")
                    {
                        attempt.Status = "Unknown";
                        attempt.Set("confirmation", "Unknown", research.UnknownReasons);
                    }
                }
                foreach (SetupCandidate candidate in ConfirmedCandidates(evaluation, research, _researchStrategies, _researchStrategyHash))
                    CommitCandidate(evaluation, candidate, inputEventId, inputHash, availabilityTime, intakeSequence, isRecovery);
            }
            SignalEntryEvaluation[] rows = _entryAttempts.Values.OrderBy(static item => item.Family)
                .ThenBy(static item => item.Direction).Select(static item => item.Build()).ToArray();
            _processingStage = "entry-audit-commit";
            CommitDiagnostic(inputEventId, inputHash, eventTime, availabilityTime, intakeSequence,
                "entry-evaluation", rows.SelectMany(static row => row.Stages.SelectMany(static stage => stage.ReasonCodes)), rows);
            // Entry persistence precedes alternative-exit observation; exits cannot roll back an admitted entry.
            _processingStage = "alternative-exit-observation";
            _processingSignalId = null;
            ProcessExperimentalInput(evaluation, inputEventId, inputHash, eventTime, sourceAvailabilityTime, intakeSequence, isRecovery);
            _processingStage = "closed-input-committed";
        }
        catch (Exception exception)
        {
            SignalOnlyRuntimeDiagnostics.Attach(exception, ProcessingContext);
            throw;
        }
        finally { _entryAttempts = null; }

        void AddFamily(SetupType family)
        {
            foreach (Direction direction in new[] { Direction.Long, Direction.Short })
            {
                EntryAttempt attempt = new(family, direction, isRecovery);
                attempt.Set("readiness", evaluation.IsReady ? "Passed" : "Unknown",
                    evaluation.IsReady ? ["native-closed-input-ready"] : evaluation.ReadinessReasons);
                bool htfReady = evaluation.HtfCutEventId is not null
                    && !evaluation.ReadinessReasons.Any(static reason => reason.Contains("context", StringComparison.Ordinal));
                attempt.Set("htf", htfReady ? "Passed" : "Unknown", htfReady
                    ? ["closed-causal-htf-available", "htf-direction-is-context-not-an-added-veto"]
                    : ["closed-causal-htf-unavailable"]);
                if (!evaluation.IsReady) attempt.Status = "Unknown";
                _entryAttempts.Add((family, direction), attempt);
            }
        }
    }

    private void PrepareExperimentalEvidence(NativePublicKlineEvaluation evaluation, string sourceEventId)
    {
        ScreenerBar[] bars = evaluation.Input.SetupBars.Where(bar => bar.IsEligible(evaluation.LaneA.PriceContext.Cursor)).ToArray();
        ImmutableValueList<BoberResearchPoint> features = BoberResearchAccumulator.CalculateSeries(bars, _feed.SetupTimeframe);
        ImmutableValueList<BoberExitResearchPoint> exits = BoberExitResearch.CalculateSegments(bars, evaluation.LaneA.PriceContext.ConfirmedPivots.Pivots);
        _experimentalCurrentSourceEventId = sourceEventId;
        _experimentalCurrentFeatures = features.Count == 0 ? null : features[^1];
        _experimentalCurrentExitFeatures = exits.Count == 0 ? null : exits[^1];
        _experimentalFeatures = features;
        _experimentalExitFeatures = exits;
    }

    private void RecordDonchianAssessment(NativePublicKlineEvaluation evaluation, DonchianFlowSignalResult result)
    {
        if (_entryAttempts is null) return;
        foreach (Direction direction in new[] { Direction.Long, Direction.Short })
        {
            EntryAttempt attempt = _entryAttempts[(SetupType.DonchianFlowBreakout, direction)];
            if (result.State != DonchianFlowSignalState.Ready)
            {
                attempt.Status = "Unknown";
                attempt.Set("readiness", "Unknown", [result.UnknownReason ?? "donchian-input-unavailable"]);
                continue;
            }
            List<string> reasons = [];
            bool longSide = direction == Direction.Long;
            if (result.UnknownReason is { } unknown) reasons.Add(unknown);
            if (result.SignalBar!.Bar.Volume.Value <= 1.5m * result.VolumeMean!.Value)
                reasons.Add("volume-not-above-1.5x-20-bar-mean");
            if (longSide ? result.FastWma <= result.SlowWma : result.FastWma >= result.SlowWma)
                reasons.Add(longSide ? "flow-fast-not-above-slow" : "flow-fast-not-below-slow");
            if (longSide ? result.SignalBar.Bar.High.Value <= result.Upper55 : result.SignalBar.Bar.Low.Value >= result.Lower55)
                reasons.Add(longSide ? "prior-upper55-not-broken" : "prior-lower55-not-broken");
            bool confirmed = result.Direction == direction;
            attempt.Status = confirmed ? "ConfirmedCandidate" : "NoSetup";
            attempt.Set("confirmation", confirmed ? "Passed" : "Failed", confirmed ? ["donchian-existing-conditions-confirmed"] : reasons);
            decimal? stop = _donchianFlowPolicy!.StopChannelBars == 13
                ? longSide ? result.Lower13 : result.Upper13
                : longSide ? result.Lower21 : result.Upper21;
            bool validStop = stop is > 0m && (longSide ? stop < result.SignalBar.Close.Value : stop > result.SignalBar.Close.Value);
            attempt.Set("geometry", validStop ? "Passed" : "Unknown", validStop
                ? ["initial-protective-channel-stop-valid"] : ["initial-protective-channel-stop-unavailable-or-wrong-side"]);
        }
    }

    private void RecordResearchObservation(SignalResearchEntryObservation observation)
    {
        if (_entryAttempts is null || !_entryAttempts.TryGetValue((observation.Family, observation.Direction), out EntryAttempt? attempt)) return;
        attempt.Status = observation.State;
        attempt.Set("confirmation", observation.State == "ConfirmedCandidate" ? "Passed"
            : observation.State == "Unknown" ? "Unknown" : observation.State == "AwaitingReclaim" ? "Pending" : "Failed",
            observation.ReasonCodes);
    }

    private IEnumerable<SignalEntryEvaluation> UnavailableEntryEvaluations(string reason, bool isRecovery)
    {
        List<SetupType> families = [];
        if (_donchianFlowPolicy is not null) families.Add(SetupType.DonchianFlowBreakout);
        if (_researchStrategies?.FailedReclaimTimeframes.Contains(_feed.SetupTimeframe) == true)
            families.Add(SetupType.FailedBreakoutReclaim);
        if (_researchStrategies?.CompressionTimeframes.Contains(_feed.SetupTimeframe) == true)
            families.Add(SetupType.VolatilityCompressionExpansion);
        foreach (SetupType family in families)
        {
            foreach (Direction direction in new[] { Direction.Long, Direction.Short })
            {
                EntryAttempt attempt = new(family, direction, isRecovery) { Status = "Unknown" };
                attempt.Set("readiness", "Unknown", [reason]);
                yield return attempt.Build();
            }
        }
    }

    private void SetEntryStage(SetupCandidate candidate, string stage, string state, IEnumerable<string> reasons, string? status = null)
    {
        if (_entryAttempts is null || !_entryAttempts.TryGetValue((candidate.Family, candidate.Direction), out EntryAttempt? attempt)) return;
        attempt.Set(stage, state, reasons);
        if (status is not null) attempt.Status = status;
    }

    private void SetEntryDiagnosticContext(SetupCandidate candidate, SignalMultiLaneInput? diagnosticContext)
    {
        if (_entryAttempts is null || !_entryAttempts.TryGetValue((candidate.Family, candidate.Direction), out EntryAttempt? attempt)) return;
        attempt.DiagnosticContext = diagnosticContext;
    }

    private void SetEntryIdentity(SetupCandidate candidate, string signalId, SignalMultiLaneInput? diagnosticContext)
    {
        _processingSignalId = signalId;
        if (_entryAttempts is null || !_entryAttempts.TryGetValue((candidate.Family, candidate.Direction), out EntryAttempt? attempt)) return;
        attempt.SignalId = signalId;
        attempt.DiagnosticContext = diagnosticContext;
    }

    private sealed class EntryAttempt(SetupType family, Direction direction, bool isRecovery)
    {
        private static readonly string[] StageNames = ["readiness", "htf", "geometry", "confirmation", "qualification"];
        private readonly Dictionary<string, SignalEntryStage> _stages = [];
        public SetupType Family { get; } = family;
        public Direction Direction { get; } = direction;
        public string Status { get; set; } = "NotEvaluated";
        public string? SignalId { get; set; }
        public SignalMultiLaneInput? DiagnosticContext { get; set; }
        public void Set(string stage, string state, IEnumerable<string> reasons) => _stages[stage] = new(stage, state,
            new(reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
        public SignalEntryEvaluation Build() => new(Family, Direction, Status, SignalId, isRecovery,
            new(StageNames.Select(stage => _stages.TryGetValue(stage, out SignalEntryStage? value) ? value
                : new SignalEntryStage(stage, "NotEvaluated", new(["no-confirmed-candidate-for-this-stage"])))), DiagnosticContext);
    }
}
