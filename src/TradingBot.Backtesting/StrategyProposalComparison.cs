using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>A preregistered common opportunity; identity is independent of the policy decision.</summary>
public sealed record ProposalOpportunity(string Id, InstrumentId Instrument, UtcTimestamp KnownAt);

/// <summary>A decision for one opportunity, including explicit abstention or unavailable evidence.</summary>
public sealed record ProposalDecision(string OpportunityId, EconomicPositionRequest? Request, string? NonEntryReason);

public sealed record ProposalArm(string Id, IReadOnlyList<ProposalDecision> Decisions);

public sealed record ProposalComparedDecision(string OpportunityId, string? NonEntryReason, ModeledEconomicPositionResult? Position);

public sealed record ProposalComparisonArm(string Id, IReadOnlyList<ProposalComparedDecision> Decisions, ModeledEconomicReplayResult Replay);

/// <summary>Offline policy comparison, not an experiment admission gate or execution route.</summary>
public static class StrategyProposalComparison
{
    public const string CashArmId = "no-trade";

    public static IReadOnlyList<ProposalComparisonArm> Compare(
        EconomicReplayPolicy policy,
        IReadOnlyList<ProposalOpportunity> opportunities,
        IReadOnlyList<ProposalArm> arms,
        IReadOnlyList<EconomicReplayObservation> observations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(opportunities);
        ArgumentNullException.ThrowIfNull(arms);
        ArgumentNullException.ThrowIfNull(observations);
        if (arms.Count is < 1 or > 32 || opportunities.Count is < 1 || opportunities.Count > policy.Limits.MaximumCandidates
            || observations.Count > policy.Limits.MaximumObservations)
            throw new ArgumentOutOfRangeException(nameof(arms), "Provide a bounded non-empty comparison.");

        Dictionary<string, ProposalOpportunity> index = new(StringComparer.Ordinal);
        foreach (ProposalOpportunity item in opportunities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Id);
            ArgumentNullException.ThrowIfNull(item.Instrument);
            if (item.Instrument != opportunities[0].Instrument)
                throw new ArgumentException("The shared replay applies one instrument ruleset; compare each instrument separately.", nameof(opportunities));
            if (!index.TryAdd(item.Id, item))
                throw new ArgumentException("Opportunity IDs must be unique.", nameof(opportunities));
        }

        // Materialize once: arms use identical evidence and compare independent portfolios.
        EconomicReplayObservation[] evidence = observations.ToArray();
        HashSet<string> armIds = new(StringComparer.Ordinal) { CashArmId };
        List<ProposalComparisonArm> output = new(arms.Count + 1);
        foreach (ProposalArm arm in arms.OrderBy(static arm => arm.Id, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(arm.Id);
            if (!armIds.Add(arm.Id) || arm.Decisions.Count != index.Count)
                throw new ArgumentException("Require distinct arms and one disposition per common opportunity.", nameof(arms));
            HashSet<string> seen = new(StringComparer.Ordinal);
            List<EconomicPositionRequest> requests = [];
            foreach (ProposalDecision decision in arm.Decisions)
            {
                if (!index.TryGetValue(decision.OpportunityId, out ProposalOpportunity? opportunity)
                    || !seen.Add(decision.OpportunityId)
                    || (decision.Request is null) == string.IsNullOrWhiteSpace(decision.NonEntryReason))
                    throw new ArgumentException("Provide exactly one request or non-entry reason per opportunity.", nameof(arms));
                if (decision.Request is not { } request) continue;
                if (request.InstrumentId != opportunity.Instrument || request.DecisionTime.Value < opportunity.KnownAt.Value || request.Entry.EventTimeLatency <= TimeSpan.Zero
                    || request.Entry.OrderType != EconomicOrderType.Market
                    || !string.Equals(request.PositionId, opportunity.Id, StringComparison.Ordinal))
                    throw new ArgumentException("Request must bind to its opportunity with positive latency, Market entry, and without backdating or relabeling.", nameof(arms));
                requests.Add(request);
            }

            ModeledEconomicReplayResult result = ModeledEconomicReplayCoordinator.Replay(policy, requests, evidence, cancellationToken);
            var positions = result.Positions.ToDictionary(static position => position.PositionId, StringComparer.Ordinal);
            var decisions = arm.Decisions.OrderBy(static d => d.OpportunityId, StringComparer.Ordinal)
                .Select(d => new ProposalComparedDecision(d.OpportunityId, d.NonEntryReason,
                    d.Request is null ? null : positions[d.OpportunityId])).ToArray();
            output.Add(new(arm.Id, decisions, result));
        }

        // A zero-exposure reference, not an inferred skip/expiry for either policy.
        output.Add(new(CashArmId,
            index.Keys.Order(StringComparer.Ordinal).Select(static id => new ProposalComparedDecision(id, "cash-benchmark", null)).ToArray(),
            ModeledEconomicReplayCoordinator.Replay(policy, [], evidence, cancellationToken)));
        return output;
    }
}
