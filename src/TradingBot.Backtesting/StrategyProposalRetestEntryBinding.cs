using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Binds actual Retest setup decisions to the shared quote-side replay, retaining cancellation and TTL.</summary>
public static class StrategyProposalRetestEntryBinding
{
    public static ProposalEntryDecision Bind(ProposalOpportunity opportunity, int orderIndex,
        IReadOnlyList<RetestStudyFrame> frames, IReadOnlyList<ScreenerBar> bars,
        string source, TimeSpan entryLatency, TimeSpan stopLatency = default)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (frames.Count != bars.Count || (uint)orderIndex >= (uint)frames.Count)
            throw new ArgumentException("Need the aligned original decision and bar series.");
        var frame = frames[orderIndex];
        if (frame is not { Order: { } order, SetupIndex: int setup } || setup < 0 || setup > orderIndex
            || bars[setup].ClosedValueAvailableAt != opportunity.KnownAt || frame.Side != order.Side
            || order.SourceId != source || order.Instrument != opportunity.Instrument
            || frame.DecisionAt != order.DecisionAt || order.DecisionAt.Offset != TimeSpan.Zero
            || order.ExpiresAt.Offset != TimeSpan.Zero || entryLatency <= TimeSpan.Zero
            || order.ExpiresAt - order.DecisionAt <= entryLatency || !Enum.IsDefined(order.Side)
            || order.InitialStop <= 0m)
            throw new ArgumentException("Order, identity, risk, origin or order interval does not match.");
        var (kind, required) = order.Entry switch
        {
            RetestEntry.Current => (ProposalEntryKind.Limit, "confirmed"),
            RetestEntry.MarketConfirmation => (ProposalEntryKind.Market, "confirmed"),
            RetestEntry.PassiveRetest => (ProposalEntryKind.Limit, "awaiting-retest"),
            RetestEntry.RetestClose => (ProposalEntryKind.Market, "awaiting-confirmation"),
            RetestEntry.StopEntry => (ProposalEntryKind.StopMarket, "awaiting-confirmation"),
            _ => throw new ArgumentException("Unknown Retest entry.")
        };
        if (frame.State != required || (kind == ProposalEntryKind.Market ? order.Price.HasValue : order.Price is not > 0m)
            || (kind == ProposalEntryKind.StopMarket ? stopLatency <= TimeSpan.Zero : stopLatency != default))
            throw new ArgumentException("Decision state, entry price or stop latency is inconsistent.");
        DateTimeOffset? revoked = null;
        bool resolved = required == "confirmed";
        for (int i = setup; i < frames.Count; i++)
        {
            var bar = bars[i];
            var f = frames[i];
            if (bar.InstrumentId != opportunity.Instrument || bar.SourceId != source
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != TimeSpan.FromHours(4)
                || f.DecisionAt != bar.ClosedValueAvailableAt.Value
                || f.DecisionAt < bar.CloseTime.Value
                || i > setup && (bars[i - 1].CloseTime != bar.Bar.OpenTime || frames[i - 1].DecisionAt >= f.DecisionAt))
                throw new ArgumentException("Require contiguous source-bound four-hour evidence.");
            if (i < orderIndex) continue;
            if (resolved || f.DecisionAt >= order.ExpiresAt) { resolved = true; break; }
            if (i == orderIndex) continue;
            if (f.SetupIndex == setup && f.State == "confirmed") { resolved = true; break; }
            if (f.SetupIndex != setup || f.State is "cancelled" or "expired" or "invalid-risk")
            {
                revoked = f.DecisionAt;
                resolved = true;
                break;
            }
        }
        // There is no proof that an unseen setup transition did not cancel this order.
        // Do not create a fillable order if the reducer's timeline ended too early.
        if (!resolved) return new(opportunity.Id, null, ProposalNonEntryKind.MissingEvidence, "setup-path-right-censored");
        return new(opportunity.Id, new(order.Side, kind, new(order.DecisionAt), entryLatency,
            order.ExpiresAt - order.DecisionAt, order.Price, stopLatency, revoked is { } at ? new(at) : null));
    }
}
