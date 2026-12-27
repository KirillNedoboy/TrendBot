using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // An offline projection of a trusted native cut and its actual consumer journal (not a new producer).
    // Native HTF and configured lanes are retained by the control; the observer derives its own HTF
    // from the same hourly prefix. A synthetic market-entry proxy is an explicit treatment, not an order.
    internal sealed record CompressionCutComparison(IReadOnlyList<ProposalEntryArm> Arms,
        string TriggerRevision, string? NativeHigherEventId, SignalMultiLaneAssessment? ControlLanes);

    internal static CompressionCutComparison BindCompressionCut(ProposalOpportunity opportunity,
        NativePublicKlineEvaluation cut, SignalJournalSnapshot snapshot, SignalMultiLanePolicy requiredLanePolicy,
        TimeSpan latency, TimeSpan ttl)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentNullException.ThrowIfNull(cut);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(requiredLanePolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(opportunity.Id);
        if (latency <= TimeSpan.Zero || ttl <= latency)
            throw new ArgumentOutOfRangeException(nameof(latency));

        var trigger = cut.TriggerRevision;
        var cursor = cut.LaneA.PriceContext.Cursor;
        if (opportunity.Id != trigger.Identity.EventId + ":" + trigger.RevisionHash
            || cut.Input != cut.LaneA.PriceContext.Input || cut.IntakeSequence != cursor.MaxStableSequence
            || cut.Input.SetupTimeframe != "1h" || cut.Input.HtfTimeframe != "4h"
            || trigger.CoreBar.InstrumentId != opportunity.Instrument || cut.Input.InstrumentId != opportunity.Instrument
            || cursor.AsOf != opportunity.KnownAt || cursor.AsOf.Value < trigger.EndExclusiveTime.Value)
            throw new ArgumentException("Opportunity is not the native decision cut.", nameof(opportunity));
        var bars = cut.Input.SetupBars.Where(b => b.IsEligible(cursor)).TakeLast(512).ToArray();
        if (bars.Length == 0 || bars[^1].Bar != trigger.CoreBar
            || bars.Any(b => b.InstrumentId != opportunity.Instrument || b.SourceId != cut.Input.SourceId
                || b.CloseTime.Value.UtcTicks % TimeSpan.TicksPerHour != 0
                || b.CloseTime.Value - b.Bar.OpenTime.Value != TimeSpan.FromHours(1)))
            throw new ArgumentException("Invalid shared hourly series.", nameof(cut));
        string stream = SignalOnlyStreamId.For(opportunity.Instrument.Value, "1h");
        var diagnostic = snapshot.Diagnostics.SingleOrDefault(d => d.StreamId == stream
            && d.InputEventId == trigger.Identity.EventId && d.InputHash == trigger.RevisionHash
            && d.Code == "entry-evaluation");
        var attempts = diagnostic?.EntryEvaluations?.Where(a => a.Family == SetupType.VolatilityCompressionExpansion).ToArray();
        SignalMultiLaneAssessment? lanes = null;
        ProposalEntryDecision control = Control();
        List<ProposalEntryArm> arms = [new("compression-original", [control])];
        // Do not convert a gate with unavailable history/HTF into an observed no-trade.
        // In the absence of a positive transition the observer does not expose all rejection reasons.
        Dictionary<string, ResearchCompressionTransition> last = new(StringComparer.Ordinal);
        HashSet<string> complete = new(StringComparer.Ordinal);
        var hits = Compression(bars, (name, step) => last[name] = step, name => complete.Add(name)).ToArray();
        foreach (var arm in CompressionArms)
        {
            var hit = hits.SingleOrDefault(h => h.Variant == arm.Name);
            arms.Add(new(arm.Name, [hit is null ? ObserverNonEntry(arm.Name)
                : Entry(hit.Side, new UtcTimestamp(hit.AvailableUtc < cursor.AsOf.Value ? cursor.AsOf.Value : hit.AvailableUtc))]));
        }
        return new(arms, trigger.RevisionHash, cut.HtfCutEventId, lanes);

        ProposalEntryDecision ObserverNonEntry(string arm)
        {
            if (last.TryGetValue(arm, out var step))
            {
                if (step.Reason == "width-unavailable" || step.Reason == "breakout-htf-treatment"
                    && step.Htf == ResearchCompressionAlignment.Unknown)
                    return Missing(step.Reason);
                return new(opportunity.Id, null, ProposalNonEntryKind.PolicyAbstention, step.Reason);
            }
            return complete.Contains(arm)
                ? new(opportunity.Id, null, ProposalNonEntryKind.PolicyAbstention, "no-confirmation-on-observed-cut")
                : Missing("no-confirmation;gate-coverage-unproven");
        }

        ProposalEntryDecision Control()
        {
            if (attempts is not { Length: 2 } || !cut.IsReady || attempts.Any(a => a.IsRecovery)
                || attempts.Select(a => a.Direction).Distinct().Count() != 2)
                return Missing("native-entry-trace-unavailable-or-recovery");
            var confirmed = attempts.SingleOrDefault(a => a.Status == "Confirmed");
            if (confirmed is not null)
            {
                var item = snapshot.Signals.SingleOrDefault(s => s.Signal.Identity.SignalId == confirmed.SignalId);
                if (item is null || item.Signal.Identity.Family != SetupType.VolatilityCompressionExpansion
                    || item.Signal.Identity.Direction != confirmed.Direction || item.Signal.Identity.SetupTimeframe != "1h"
                    || item.Signal.Identity.InstrumentId != opportunity.Instrument
                    || item.Signal.BarInterval.CloseTime != trigger.EndExclusiveTime
                    || item.Signal.DecisionAt.Value < opportunity.KnownAt.Value
                    || item.Evidence.Provenance.DecisionCut != cursor
                    || cut.HtfCutEventId is null
                    || !item.Evidence.Provenance.InputReferences.Any(r => r.Role == SignalInputRole.HigherTimeframe
                        && r.EventId == cut.HtfCutEventId && r.Timeframe == "4h")
                    || !item.Evidence.Provenance.InputReferences.Any(r => r.EventId == trigger.Identity.EventId
                        && r.Role == SignalInputRole.Setup && r.SourceId == cut.Input.SourceId
                        && r.PayloadHash == trigger.RevisionHash && r.Timeframe == "1h"))
                    return Missing("native-signal-evidence-mismatch");
                item.Signal.ValidateEvidence(item.Evidence);
                if (!CheckLane(item.Evidence.MultiLaneInput, confirmed.Direction) || lanes?.IsAllowed != true)
                    return Missing("configured-lane-decision-unavailable-or-mismatched");
                return Entry(confirmed.Direction, item.Signal.DecisionAt);
            }
            foreach (var a in attempts)
            {
                if (a.Status == "NoSetup") continue;
                if (a.Status == "Rejected" && CheckLane(a.DiagnosticContext, a.Direction) && lanes is { } result)
                {
                    if (result.LaneB == DecisionEvidenceStatus.Veto || result.LaneC == DecisionEvidenceStatus.Veto)
                        continue;
                    return Missing("lane-evidence-unavailable-or-rejection-unattributed");
                }
                return Missing("native-disposition:" + a.Status);
            }
            return new(opportunity.Id, null, ProposalNonEntryKind.PolicyAbstention, "native-no-setup-or-lane-veto");
        }

        bool CheckLane(SignalMultiLaneInput? input, Direction side)
        {
            if (input is null || input.Policy != requiredLanePolicy || input.InstrumentId != opportunity.Instrument
                || input.Direction != side || input.DecisionAt.Value < opportunity.KnownAt.Value) return false;
            lanes = SignalMultiLaneResearchEvaluator.Evaluate(input);
            return true;
        }
        ProposalEntryDecision Missing(string reason) => new(opportunity.Id, null, ProposalNonEntryKind.MissingEvidence, reason);
        ProposalEntryDecision Entry(Direction side, UtcTimestamp at) => new(opportunity.Id, new(side,
            ProposalEntryKind.Market, at, latency, ttl));
    }
}
