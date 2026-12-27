using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Offline fixed-calendar-cut comparison: observations carry the original per-arm decision time.
    // No notification, fill engine, synthetic order routing, live state, balance or network access.
    internal sealed record ComparisonInput(string Strategy, string Variant, string Timeframe,
        UtcTimestamp Close, IReadOnlyList<ProposalHit> Hits, bool InputsReady);

    // A single common confirmation is eligible once in each *independent* arm.
    internal static bool ArmIncludesVariant(string strategy, string requested, string emitted) =>
        requested == emitted || (strategy is "Prizrak" or "Prizrak-Startup-v1" or "Prizrak-DecisionTicks-v1") && emitted == "confirmed-level-and-ema34"
            && requested is "confirmed-level-retest" or "confirmed-ema34-pullback";

    internal static IReadOnlyList<ProposalQuoteMarkout> CompareClosedCut(ProposalOpportunity opportunity,
        IReadOnlyList<ComparisonInput> inputs, IReadOnlyList<ProposalEntryQuote> quotes,
        ProposalQuoteCoverage coverage, TimeSpan latency, TimeSpan entryLifetime,
        TimeSpan holdingTime, TimeSpan exitWait, EconomicCostPolicy costs, CancellationToken cancellationToken)
    {
        if (inputs.Count is < 1 or > 32 || latency <= TimeSpan.Zero || entryLifetime <= latency
            || coverage.Instrument != opportunity.Instrument)
            throw new ArgumentException("Invalid fixed-cut experiment.");
        var arms = new List<ProposalEntryArm>(inputs.Count);
        foreach (var arm in inputs)
        {
            // The opportunity is an ex ante calendar close, not a selected winning setup.
            if (arm.Close != opportunity.KnownAt || arm.Hits.Count > 32)
                throw new ArgumentException("Every arm must use the same eligible close.");
            bool market = (arm.Strategy, arm.Variant, arm.Timeframe) switch
            {
                ("Donchian", "accepted-close-breakout" or "failed-breakout-reversal-candidate", "1H" or "4H") => true,
                ("Compression", "fixed-box-breakout" or "fixed-box-first-retest" or "fixed-box-price-volume-retest", "1H") => true,
                ("Prizrak" or "Prizrak-Startup-v1" or "Prizrak-DecisionTicks-v1", "confirmed-level-retest" or "confirmed-ema34-pullback" or "confirmed-level-and-ema34", "4H") => true,
                ("Retest" or "Retest-Startup-v1", "Confirm First / Market Confirmation", "4H") => true,
                ("Retest" or "Retest-Startup-v1", "Confirm First / Limit", "4H") => false,
                _ => throw new ArgumentException("Unsupported proposal arm.")
            };
            if ((arm.Strategy is "Retest" or "Retest-Startup-v1") && entryLifetime != TimeSpan.FromHours(1))
                throw new ArgumentException("Confirmed Retest orders have a one-hour TTL.");
            var matching = arm.Hits.Where(h => h.Strategy == arm.Strategy && ArmIncludesVariant(arm.Strategy, arm.Variant, h.Variant)).ToArray();
            if (matching.Length > 1 || matching.Any(h => h.Timeframe != arm.Timeframe
                || h.Symbol != opportunity.Instrument.Value || h.CloseUtc != arm.Close.Value || h.AnchorUtc > h.CloseUtc
                || h.AvailableUtc < h.CloseUtc || !Enum.IsDefined(h.Side) || !market && h.Reference is not > 0m)
                || !arm.InputsReady && matching.Length > 0)
                throw new ArgumentException("Ambiguous, backdated or mismatched candidate.");
            ProposalEntryDecision decision = matching.Length == 0
                ? new(opportunity.Id, null, arm.InputsReady ? ProposalNonEntryKind.PolicyAbstention : ProposalNonEntryKind.MissingEvidence,
                    arm.InputsReady ? "no-confirmation-at-cut" : "strategy-inputs-unavailable")
                : new(opportunity.Id, new(matching[0].Side, market ? ProposalEntryKind.Market : ProposalEntryKind.Limit,
                    new(matching[0].AvailableUtc), latency, entryLifetime, market ? null : matching[0].Reference));
            arms.Add(new($"{arm.Strategy}/{arm.Variant}/{arm.Timeframe}", [decision]));
        }
        return StrategyProposalQuoteMarkout.Compare([opportunity], arms, quotes, [coverage], holdingTime, exitWait, costs, cancellationToken);
    }
}
