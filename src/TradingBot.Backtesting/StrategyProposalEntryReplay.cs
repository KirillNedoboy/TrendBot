using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ProposalEntryKind { Market, Limit, StopMarket }

public enum ProposalEntryOutcome { ModeledFill, Expired, Revoked, RightCensored, Unavailable, Abstained }

public sealed record ProposalEntryIntent(Direction Direction, ProposalEntryKind Kind, UtcTimestamp DecisionTime,
    TimeSpan EntryLatency, TimeSpan TimeToLive, decimal? OrderLevel = null, TimeSpan StopExecutionLatency = default,
    UtcTimestamp? RevocationKnownAt = null);

public enum ProposalNonEntryKind { PolicyAbstention, MissingEvidence }

public sealed record ProposalEntryDecision(string OpportunityId, ProposalEntryIntent? Intent,
    ProposalNonEntryKind? NonEntry = null, string? Reason = null);

public sealed record ProposalEntryArm(string Id, IReadOnlyList<ProposalEntryDecision> Decisions);

public sealed record ProposalEntryQuote(string Id, InstrumentId Instrument, UtcTimestamp EventTime,
    UtcTimestamp AvailableAt, long StableSequence, decimal Bid, decimal Ask);

/// <summary>A declared continuous evidence interval; null CompleteThrough makes the entire interval unavailable.
/// This contract does not infer feed completeness from the last observed quote.</summary>
public sealed record ProposalQuoteCoverage(InstrumentId Instrument, UtcTimestamp Start, UtcTimestamp? CompleteThrough);

public sealed record ProposalEntryResult(string ArmId, string OpportunityId, ProposalEntryOutcome Outcome,
    string? FillQuoteId = null, decimal? ModeledFillPrice = null, UtcTimestamp? TriggerKnownAt = null, string? Reason = null);

/// <summary>Offline fixed-opportunity comparison of executable-side quote proxies. Independent hypothetical
/// entries only: no real fills, resting queue, depth, capital, risk reservation, portfolio, exits or PnL.</summary>
public static class StrategyProposalEntryReplay
{
    public static IReadOnlyList<ProposalEntryResult> Compare(
        IReadOnlyList<ProposalOpportunity> opportunities, IReadOnlyList<ProposalEntryArm> arms,
        IReadOnlyList<ProposalEntryQuote> quotes, IReadOnlyList<ProposalQuoteCoverage> coverage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opportunities);
        ArgumentNullException.ThrowIfNull(arms);
        ArgumentNullException.ThrowIfNull(quotes);
        ArgumentNullException.ThrowIfNull(coverage);
        if (opportunities.Count is < 1 or > 1024 || arms.Count is < 1 or > 32 || quotes.Count > 100_000
            || coverage.Count > 1024 || (long)opportunities.Count * arms.Count * quotes.Count > 20_000_000)
            throw new ArgumentOutOfRangeException(nameof(opportunities), "Comparison exceeds the synthetic replay bounds.");

        var cohort = new Dictionary<string, ProposalOpportunity>(StringComparer.Ordinal);
        foreach (ProposalOpportunity item in opportunities)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Id);
            ArgumentNullException.ThrowIfNull(item.Instrument);
            ArgumentNullException.ThrowIfNull(item.KnownAt);
            if (!cohort.TryAdd(item.Id, item)) throw new ArgumentException("Duplicate opportunity ID.", nameof(opportunities));
        }

        var instruments = cohort.Values.Select(o => o.Instrument).ToHashSet();
        var intervals = new Dictionary<InstrumentId, ProposalQuoteCoverage>();
        foreach (ProposalQuoteCoverage interval in coverage)
        {
            if (!instruments.Contains(interval.Instrument)
                || interval.CompleteThrough?.Value < interval.Start.Value
                || !intervals.TryAdd(interval.Instrument, interval))
                throw new ArgumentException("Invalid or duplicate coverage interval.", nameof(coverage));
        }

        var quoteIds = new HashSet<string>(StringComparer.Ordinal);
        var arrivalKeys = new HashSet<(InstrumentId, DateTimeOffset, long)>();
        foreach (ProposalEntryQuote quote in quotes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(quote.Id) || !instruments.Contains(quote.Instrument)
                || quote.EventTime.Value > quote.AvailableAt.Value || quote.StableSequence < 0
                || quote.Bid <= 0 || quote.Ask <= quote.Bid || !quoteIds.Add(quote.Id)
                || !arrivalKeys.Add((quote.Instrument, quote.AvailableAt.Value, quote.StableSequence)))
                throw new ArgumentException("Invalid, duplicate, or ambiguously ordered quote.", nameof(quotes));
        }

        var byInstrument = quotes.OrderBy(q => q.AvailableAt.Value).ThenBy(q => q.StableSequence).ToLookup(q => q.Instrument);
        foreach (var series in byInstrument)
        {
            DateTimeOffset? previousEventTime = null;
            foreach (ProposalEntryQuote quote in series)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (previousEventTime > quote.EventTime.Value)
                    throw new ArgumentException("Out-of-order exchange quotes do not form a causal executable path.", nameof(quotes));
                previousEventTime = quote.EventTime.Value;
            }
        }

        var armIds = new HashSet<string>(StringComparer.Ordinal) { StrategyProposalComparison.CashArmId };
        var output = new List<ProposalEntryResult>((arms.Count + 1) * opportunities.Count);
        foreach (ProposalEntryArm arm in arms.OrderBy(a => a.Id, StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(arm.Id);
            if (!armIds.Add(arm.Id) || arm.Decisions.Count != cohort.Count)
                throw new ArgumentException("Require distinct arms with one decision per opportunity.", nameof(arms));

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ProposalEntryDecision decision in arm.Decisions.OrderBy(d => d.OpportunityId, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!cohort.TryGetValue(decision.OpportunityId, out ProposalOpportunity? opportunity) || !seen.Add(decision.OpportunityId))
                    throw new ArgumentException("Invalid or duplicate decision opportunity.", nameof(arms));
                if (decision.Intent is null
                    ? decision.NonEntry is null || !Enum.IsDefined(decision.NonEntry.Value) || string.IsNullOrWhiteSpace(decision.Reason)
                    : decision.NonEntry.HasValue || decision.Reason is not null)
                    throw new ArgumentException("Non-entry requires explicit missingness or abstention with a reason.", nameof(arms));
                output.Add(decision.Intent is null ? new(arm.Id, opportunity.Id,
                    decision.NonEntry == ProposalNonEntryKind.PolicyAbstention ? ProposalEntryOutcome.Abstained : ProposalEntryOutcome.Unavailable,
                    Reason: decision.Reason)
                    : Simulate(arm.Id, opportunity, decision.Intent, byInstrument[opportunity.Instrument],
                        intervals.GetValueOrDefault(opportunity.Instrument), cancellationToken));
            }
        }

        output.AddRange(cohort.Keys.Order(StringComparer.Ordinal)
            .Select(id => new ProposalEntryResult(StrategyProposalComparison.CashArmId, id, ProposalEntryOutcome.Abstained, Reason: "cash-benchmark")));
        return output.AsReadOnly();
    }

    private static ProposalEntryResult Simulate(string armId, ProposalOpportunity opportunity, ProposalEntryIntent intent,
        IEnumerable<ProposalEntryQuote> quotes, ProposalQuoteCoverage? coverage, CancellationToken cancellationToken)
    {
        bool needsLevel = intent.Kind is ProposalEntryKind.Limit or ProposalEntryKind.StopMarket;
        if (!Enum.IsDefined(intent.Kind) || !Enum.IsDefined(intent.Direction)
            || intent.DecisionTime.Value < opportunity.KnownAt.Value || intent.EntryLatency <= TimeSpan.Zero
            || intent.TimeToLive <= intent.EntryLatency || intent.RevocationKnownAt?.Value < intent.DecisionTime.Value
            || (needsLevel ? intent.OrderLevel is null or <= 0 : intent.OrderLevel is not null)
            || (intent.Kind == ProposalEntryKind.StopMarket
                ? intent.StopExecutionLatency <= TimeSpan.Zero : intent.StopExecutionLatency != TimeSpan.Zero))
            throw new ArgumentException("Invalid, backdated or noncausal order intent.", nameof(intent));

        DateTimeOffset decision = intent.DecisionTime.Value;
        if (intent.TimeToLive > DateTimeOffset.MaxValue - decision)
            throw new ArgumentException("Order lifetime exceeds the UTC time range.", nameof(intent));
        DateTimeOffset eligibleAt = decision + intent.EntryLatency;
        DateTimeOffset expiresAt = decision + intent.TimeToLive;
        DateTimeOffset? revokedAt = intent.RevocationKnownAt?.Value;
        bool revocationFirst = revokedAt.HasValue && revokedAt.Value < expiresAt;
        DateTimeOffset end = revocationFirst ? revokedAt!.Value : expiresAt;
        ProposalEntryOutcome terminal = revocationFirst ? ProposalEntryOutcome.Revoked : ProposalEntryOutcome.Expired;
        // No executable interval; known terminal event wins without market evidence.
        if (end <= eligibleAt)
            return new(armId, opportunity.Id, terminal);
        if (coverage?.CompleteThrough is not { } complete || coverage.Start.Value > eligibleAt || complete.Value < eligibleAt)
            return new(armId, opportunity.Id, ProposalEntryOutcome.Unavailable);

        UtcTimestamp? triggeredAt = null;
        DateTimeOffset? executionAt = null;
        bool isLong = intent.Direction == Direction.Long;
        foreach (ProposalEntryQuote quote in quotes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // TTL/cancel ties end the order, never allow retrospectively applying a late quote.
            if (quote.AvailableAt.Value >= end || quote.AvailableAt.Value > complete.Value) break;
            if (quote.EventTime.Value < eligibleAt) continue;
            decimal executable = isLong ? quote.Ask : quote.Bid;
            if (intent.Kind == ProposalEntryKind.StopMarket && triggeredAt is null)
            {
                if (isLong ? executable >= intent.OrderLevel : executable <= intent.OrderLevel)
                {
                    triggeredAt = quote.AvailableAt;
                    executionAt = intent.StopExecutionLatency >= end - triggeredAt.Value
                        ? end : triggeredAt.Value + intent.StopExecutionLatency;
                }
                continue; // A trigger observation is never its own fill.
            }
            if (executionAt.HasValue && quote.EventTime.Value < executionAt.Value) continue;
            if (intent.Kind == ProposalEntryKind.Limit && (isLong ? executable > intent.OrderLevel : executable < intent.OrderLevel))
                continue;
            return new(armId, opportunity.Id, ProposalEntryOutcome.ModeledFill, quote.Id, executable, triggeredAt);
        }

        return new(armId, opportunity.Id, complete.Value >= end ? terminal : ProposalEntryOutcome.RightCensored,
            TriggerKnownAt: triggeredAt);
    }
}
