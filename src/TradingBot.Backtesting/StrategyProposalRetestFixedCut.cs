using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Offline same-cut entry dispositions from the original Retest control and the
/// Confirm First / market confirmation variant. Requires synthetic at-close bars and a predeclared shared entry horizon;
/// it does not authenticate provenance or reproduce portfolio execution.</summary>
public static class StrategyProposalRetestFixedCut
{
    // The original observer expires its one-hour limit at the decision close plus one hour.
    private static readonly TimeSpan ControlLimitLifetime = TimeSpan.FromHours(1);

    public static IReadOnlyList<ProposalEntryArm> Bind(ProposalOpportunity opportunity,
        IReadOnlyList<ScreenerBar> bars, string source, TimeSpan latency, TimeSpan entryHorizon)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(opportunity.Id);
        var duration = TimeSpan.FromHours(4);
        if (!source.StartsWith("synthetic-", StringComparison.Ordinal))
            throw new ArgumentException("This binder accepts only explicitly labeled synthetic series.", nameof(source));
        if (latency <= TimeSpan.Zero || latency >= entryHorizon || bars.Count is < 1 or > 4096)
            throw new ArgumentException("Require bounded input and positive sub-horizon latency.");
        var input = bars.ToArray();
        if (input[^1].CloseTime != opportunity.KnownAt)
            throw new ArgumentException("The input must end at the preregistered opportunity cut.", nameof(bars));
        for (int i = 0; i < input.Length; i++)
        {
            var bar = input[i];
            if (bar.InstrumentId != opportunity.Instrument || bar.SourceId != source
                || bar.CloseTime.Value.UtcTicks % duration.Ticks != 0
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != duration
                || bar.ClosedValueAvailableAt != bar.CloseTime
                || i > 0 && (input[i - 1].CloseTime != bar.Bar.OpenTime
                             || input[i - 1].StableSequence >= bar.StableSequence))
                throw new ArgumentException("Require contiguous, source-bound at-close bars.", nameof(bars));
        }

        var control = ResearchRetest.Baseline(input)[^1];
        var variant = ResearchRetest.Run(input, RetestReplacement.ConfirmFirst, RetestEntry.MarketConfirmation, source)[^1];
        if (control is { Signal: not null, Limit: > 0m } && entryHorizon > ControlLimitLifetime)
            throw new ArgumentException("The common model horizon cannot extend the original control limit lifetime.", nameof(entryHorizon));
        if (variant.Order is { } submitted && entryHorizon > submitted.ExpiresAt - submitted.DecisionAt)
            throw new ArgumentException("The common model horizon cannot extend the variant order lifetime.", nameof(entryHorizon));
        return [
            new("retest-original-limit", [control is { Signal: { } side, Limit: > 0m }
                ? new(opportunity.Id, new(side, ProposalEntryKind.Limit, opportunity.KnownAt, latency, entryHorizon, control.Limit))
                : NonEntry(control.State)]),
            new("retest-confirm-first-market", [variant.Order is { } order
                ? new(opportunity.Id, new(order.Side, ProposalEntryKind.Market, new(order.DecisionAt), latency,
                    entryHorizon))
                : NonEntry(variant.State)])
        ];

        ProposalEntryDecision NonEntry(string state) => new(opportunity.Id, null,
            state == "warmup" ? ProposalNonEntryKind.MissingEvidence : ProposalNonEntryKind.PolicyAbstention, state);
    }
}
