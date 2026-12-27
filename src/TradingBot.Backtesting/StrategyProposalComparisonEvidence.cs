using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ProposalEvidenceDisposition { KnownAbstention, Unavailable, Pending, Open, Unknown, Ambiguous, Rejected, Closed }

public sealed record ProposalOpportunityEvidence(string OpportunityId, ProposalEvidenceDisposition Disposition,
    string Reason, decimal? ModeledNet);

public sealed record ProposalArmEvidence(string Id, IReadOnlyList<ProposalOpportunityEvidence> Decisions,
    decimal ClosedKnownModeledNetSubtotal, decimal? ModeledNetPerCommonOpportunity, decimal? DeltaPerOpportunityVsBaseline);

public sealed record ProposalComparisonReceipt(string DatasetId, string PolicyId, string PolicyVersion, string BaselineArmId,
    int CommonOpportunityCount, string Currency, IReadOnlyList<ProposalArmEvidence> Arms, string DecisionSummarySha256);

/// <summary>Evidence for a single-instrument, Market-only modeled comparison, never proof of real fills or alpha.</summary>
public static class StrategyProposalComparisonEvidence
{
    public static ProposalComparisonReceipt Compare(EconomicReplayPolicy policy, IReadOnlyList<ProposalOpportunity> opportunities,
        IReadOnlyList<ProposalArm> arms, IReadOnlyList<EconomicReplayObservation> observations, string baselineArmId,
        IReadOnlyCollection<string> knownAbstentionReasons, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baselineArmId);
        ArgumentNullException.ThrowIfNull(knownAbstentionReasons);
        if (knownAbstentionReasons.Count > 128)
            throw new ArgumentOutOfRangeException(nameof(knownAbstentionReasons));
        var abstentions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string reason in knownAbstentionReasons)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            if (!abstentions.Add(reason) || reason == "cash-benchmark")
                throw new ArgumentException("Abstention reason codes must be distinct; cash-benchmark is reserved.",
                    nameof(knownAbstentionReasons));
        }
        ProposalArmEvidence[] summaries = StrategyProposalComparison.Compare(policy, opportunities, arms, observations, cancellationToken)
            .Select(arm => Summarize(arm, abstentions)).ToArray();
        ProposalArmEvidence baseline = summaries.SingleOrDefault(arm => arm.Id == baselineArmId)
            ?? throw new ArgumentException("Comparison is missing the named baseline.", nameof(baselineArmId));
        for (int i = 0; i < summaries.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProposalArmEvidence arm = summaries[i];
            if (arm.ModeledNetPerCommonOpportunity.HasValue && baseline.ModeledNetPerCommonOpportunity.HasValue)
                summaries[i] = arm with
                {
                    DeltaPerOpportunityVsBaseline = (arm.ClosedKnownModeledNetSubtotal - baseline.ClosedKnownModeledNetSubtotal)
                        / opportunities.Count
                };
        }
        // A versioned digest of the canonical decision summary, not a hash of raw market inputs or fills.
        var canonical = new
        {
            Schema = "strategy-proposal-decision-summary-v1",
            Model = ModeledEconomicReplayContract.CurrentModelVersion,
            policy.DatasetId,
            policy.PolicyId,
            policy.Version,
            policy.InitialCash.Currency,
            Baseline = baselineArmId,
            KnownAbstentionReasons = abstentions,
            Opportunities = opportunities.OrderBy(o => o.Id, StringComparer.Ordinal)
                .Select(o => new { o.Id, Instrument = o.Instrument.Value, KnownTicks = o.KnownAt.Value.UtcTicks }),
            Arms = summaries.Select(a => new
            {
                a.Id,
                Decisions = a.Decisions.Select(d => new
                {
                    d.OpportunityId,
                    Disposition = d.Disposition.ToString(),
                    d.Reason,
                    ModeledNet = d.ModeledNet?.ToString("G29", CultureInfo.InvariantCulture)
                })
            })
        };
        string digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
        return new(policy.DatasetId, policy.PolicyId, policy.Version, baselineArmId, opportunities.Count, policy.InitialCash.Currency,
            Array.AsReadOnly(summaries), digest);
    }

    private static ProposalArmEvidence Summarize(ProposalComparisonArm arm, IReadOnlySet<string> abstentions)
    {
        ProposalOpportunityEvidence[] rows = arm.Decisions.Select(d => Classify(arm.Id, d, abstentions)).ToArray();
        decimal subtotal = rows.Where(row => row.Disposition == ProposalEvidenceDisposition.Closed).Sum(row => row.ModeledNet ?? 0m);
        decimal? net = rows.All(row => row.ModeledNet.HasValue) ? subtotal / rows.Length : null;
        return new(arm.Id, Array.AsReadOnly(rows), subtotal, net, null);
    }

    private static ProposalOpportunityEvidence Classify(string armId, ProposalComparedDecision row, IReadOnlySet<string> abstentions)
    {
        if (row.Position is not { } position)
        {
            string reason = row.NonEntryReason!;
            bool known = armId == StrategyProposalComparison.CashArmId || abstentions.Contains(reason);
            return new(row.OpportunityId, known ? ProposalEvidenceDisposition.KnownAbstention
                : ProposalEvidenceDisposition.Unavailable, reason, known ? 0m : null);
        }
        var disposition = position.State switch
        {
            EconomicPositionState.Pending => ProposalEvidenceDisposition.Pending,
            EconomicPositionState.Open => ProposalEvidenceDisposition.Open,
            EconomicPositionState.Unknown => ProposalEvidenceDisposition.Unknown,
            EconomicPositionState.Ambiguous => ProposalEvidenceDisposition.Ambiguous,
            EconomicPositionState.Rejected => ProposalEvidenceDisposition.Rejected,
            EconomicPositionState.Closed => ProposalEvidenceDisposition.Closed,
            _ => throw new InvalidOperationException("Unrecognized modeled position state.")
        };
        bool exact = disposition == ProposalEvidenceDisposition.Closed && position.OpenQuantity.Value == 0m
            && position.ModeledQuantity.Value == position.RequestedQuantity.Value
            && position.ModeledNet.State == EconomicValueState.Known;
        return new(row.OpportunityId, disposition, exact ? position.Reason : position.ModeledNet.Reason,
            exact ? position.ModeledNet.Amount : null);
    }
}
