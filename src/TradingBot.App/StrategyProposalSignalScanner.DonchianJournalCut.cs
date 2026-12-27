using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Diagnostic adapter, not a dispatcher. The control is the journal result AFTER the real
    // consumer's episode/geometry/rearm decisions; structural anchors are never execution prices.
    internal static (ProposalOpportunity Cut, IReadOnlyList<ProposalEntryArm> Arms) DonchianJournalCut(
        NativePublicKlineEvaluation evaluation, SignalJournalSnapshot snapshot, TimeSpan latency, TimeSpan lifetime)
    {
        if (latency <= TimeSpan.Zero || lifetime <= latency) throw new ArgumentOutOfRangeException(nameof(latency));
        var revision = evaluation.TriggerRevision;
        var identity = revision.Identity;
        var cursor = evaluation.LaneA.PriceContext.Cursor;
        var bars = evaluation.Input.SetupBars.Where(b => b.IsEligible(cursor)).TakeLast(512).ToArray();
        if (evaluation.Input != evaluation.LaneA.PriceContext.Input || evaluation.IntakeSequence != cursor.MaxStableSequence
            || evaluation.LaneA.SetupObservations.Cursor != cursor || identity.Timeframe != "1h" || bars.Length == 0 || bars[^1].Bar != revision.CoreBar || evaluation.Input.SetupTimeframe != "1h"
            || cursor.AsOf.Value < revision.EndExclusiveTime.Value || bars.Any(b => b.InstrumentId != evaluation.Input.InstrumentId
                || b.SourceId != evaluation.Input.SourceId || b.CloseTime.Value - b.Bar.OpenTime.Value != TimeSpan.FromHours(1)
                || b.CloseTime.Value.UtcTicks % TimeSpan.TicksPerHour != 0))
            throw new ArgumentException("Require the exact native hourly trigger and causal prefix.");
        var last = bars[^1];
        var opportunity = new ProposalOpportunity($"{identity.EventId}:{revision.RevisionHash}", last.InstrumentId, cursor.AsOf);
        var arms = new List<ProposalEntryArm>();
        ProposalEntryDecision Missing(string reason) => new(opportunity.Id, null, ProposalNonEntryKind.MissingEvidence, reason);
        ProposalEntryDecision None(string reason) => new(opportunity.Id, null, ProposalNonEntryKind.PolicyAbstention, reason);
        ProposalEntryDecision Entry(Direction direction, UtcTimestamp at) =>
            new(opportunity.Id, new(direction, ProposalEntryKind.Market, at, latency, lifetime));

        var audits = snapshot.Diagnostics.Where(d => d.StreamId == SignalOnlyStreamId.For(identity.Symbol, "1h")
            && d.InputEventId == identity.EventId && d.InputHash == revision.RevisionHash && d.Code == "entry-evaluation").ToArray();
        var rows = audits.Length == 1 ? audits[0].EntryEvaluations?.Where(r => r.Family == SetupType.DonchianFlowBreakout).ToArray() : null;
        ProposalEntryDecision control = Missing("missing-or-incomplete-control-trace");
        if (rows is { Length: 2 } && rows.Select(r => r.Direction).Distinct().Count() == 2 && rows.All(r => !r.IsRecovery))
        {
            var confirmed = rows.Where(r => r.Status == "Confirmed").ToArray();
            if (confirmed.Length == 1)
            {
                var signals = snapshot.Signals.Where(s => s.Signal.Identity.SignalId == confirmed[0].SignalId
                    && s.Signal.Identity.Family == SetupType.DonchianFlowBreakout && s.Signal.Identity.Direction == confirmed[0].Direction
                    && s.Signal.Identity.FamilyAlgorithmVersion == DonchianFlowSignalPolicy.AlgorithmVersion
                    && s.Signal.Identity.SetupTimeframe == "1h" && s.Signal.Identity.InstrumentId == last.InstrumentId
                    && s.Signal.BarInterval.CloseTime == last.CloseTime && s.Evidence.Provenance.DecisionCut == cursor
                    && s.Evidence.Provenance.InputReferences.Any(r =>
                        r.Role == SignalInputRole.Setup && r.EventId == identity.EventId && r.PayloadHash == revision.RevisionHash
                        && r.SourceId == last.SourceId && r.Timeframe == "1h")
                    && s.Signal.DecisionAt.Value >= cursor.AsOf.Value).ToArray();
                if (signals.Length == 1)
                {
                    signals[0].Signal.ValidateEvidence(signals[0].Evidence);
                    control = Entry(confirmed[0].Direction, signals[0].Signal.DecisionAt);
                }
            }
            else if (rows.All(r => r.Status is "NoSetup" or "Continued" or "AlreadyCommitted"
                || r.Status == "Rejected" && r.Stages.Any(s => s.State == "Failed" && s.Stage == "qualification"
                    && s.ReasonCodes.Contains("active-episode-prevents-rearm"))))
                control = None("no-new-control-entry-at-cut");
        }
        arms.Add(new("Donchian/control/1H", [control]));
        var cut = ResearchDonchian.Detect(bars, cursor, bars.Length - 1);
        var candidates = Donchian(bars).ToArray();
        foreach (string variant in new[] { "accepted-close-breakout", "failed-breakout-reversal-candidate" })
        {
            var hit = candidates.SingleOrDefault(c => c.Variant == variant);
            var decision = cut.Status != DonchianResearchStatus.Ready ? Missing(cut.Status.ToString())
                : hit is null ? None("no-structural-confirmation") : Entry(hit.Side, hit.AvailableUtc > cursor.AsOf.Value ? new(hit.AvailableUtc) : cursor.AsOf);
            arms.Add(new($"Donchian/{variant}/1H", [decision]));
        }
        return (opportunity, arms);
    }
}

public sealed partial class SignalOnlyInstrumentConsumer
{
    // Opt-in, read-only offline projection of this configured consumer's own evidence.
    // This entry point does not evaluate a replacement baseline or call ProcessAsync a second time.
    internal (ProposalOpportunity Cut, IReadOnlyList<ProposalEntryArm> Arms) ReadDonchianComparison(
        NativePublicKlineEvaluation evaluation, TimeSpan latency, TimeSpan lifetime)
    {
        if (_donchianFlowPolicy is null || _experimentalExitSetVersion is null || _feed.SetupTimeframe != "1h"
            || evaluation.TriggerRevision.Identity.Symbol != Symbol)
            throw new InvalidOperationException("A matching, trace-capable hourly Donchian consumer is required.");
        return StrategyProposalSignalScanner.DonchianJournalCut(evaluation, _signalJournal.Read(_streamId), latency, lifetime);
    }
}
