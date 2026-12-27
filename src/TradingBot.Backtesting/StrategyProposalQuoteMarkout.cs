using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ProposalMarkoutState { Observed, NoEntry, EntryUnknown, ExitCensored, CostsUnknown }

public sealed record ProposalQuoteMarkout(ProposalEntryResult Entry, ProposalMarkoutState State, string? ExitQuoteId = null,
    decimal? ExitSidePrice = null, decimal? GrossPerBaseUnit = null, decimal? FeePerBaseUnit = null,
    decimal? SlippagePerBaseUnit = null, decimal? AfterFeeAndSlippagePerBaseUnit = null);

/// <summary>Fixed holding-time quote markout for linear instruments per base unit, not a position, portfolio,
/// or strategy exit. Costs are modeled as all-taker with a separate per-leg slippage charge; no funding,
/// passive queue, contract multiplier, size, or market impact is inferred. Executable sides include spread.</summary>
public static class StrategyProposalQuoteMarkout
{
    /// <summary>Bind a confirmed Retest order to a preregistered opportunity. Only post-confirmation
    /// variants are eligible; earlier orders require their own setup revocation path. This binds source
    /// labels, not source authentication, lot admissibility or the opening-stop geometry of real positions.</summary>
    public static ProposalEntryDecision BindConfirmedRetest(ProposalOpportunity opportunity, RetestStudyFrame frame,
        IReadOnlyList<ScreenerBar> setupSeries, string expectedSourceId, TimeSpan entryLatency)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(setupSeries);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSourceId);
        if (frame is not { State: "confirmed", SetupIndex: >= 0, Order: { } order }
            || frame.SetupIndex.Value >= setupSeries.Count
            || setupSeries[frame.SetupIndex.Value].InstrumentId != opportunity.Instrument
            || setupSeries[frame.SetupIndex.Value].ClosedValueAvailableAt.Value != opportunity.KnownAt.Value
            || setupSeries[frame.SetupIndex.Value].SourceId != expectedSourceId
            || frame.Side != order.Side || frame.DecisionAt != order.DecisionAt
            || order.DecisionAt.Offset != TimeSpan.Zero || order.ExpiresAt.Offset != TimeSpan.Zero
            || order.Instrument != opportunity.Instrument || opportunity.KnownAt.Value > order.DecisionAt
            || order.SourceId != expectedSourceId || order.InitialStop <= 0 || !Enum.IsDefined(order.Side)
            || order.Entry is not (RetestEntry.Current or RetestEntry.MarketConfirmation)
            || (order.Entry == RetestEntry.Current ? order.Price is null or <= 0 : order.Price is not null)
            || entryLatency <= TimeSpan.Zero || order.ExpiresAt - order.DecisionAt <= entryLatency)
            throw new ArgumentException("Expected a matching confirmed order with a usable lifetime.", nameof(frame));
        return new(opportunity.Id, new(order.Side, order.Entry == RetestEntry.Current ? ProposalEntryKind.Limit : ProposalEntryKind.Market,
            new(order.DecisionAt), entryLatency, order.ExpiresAt - order.DecisionAt, order.Price));
    }

    public static IReadOnlyList<ProposalQuoteMarkout> Compare(
        IReadOnlyList<ProposalOpportunity> opportunities, IReadOnlyList<ProposalEntryArm> arms,
        IReadOnlyList<ProposalEntryQuote> quotes, IReadOnlyList<ProposalQuoteCoverage> coverage,
        TimeSpan holdingTime, TimeSpan maximumExitWait, EconomicCostPolicy costs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(costs);
        if (holdingTime <= TimeSpan.Zero || maximumExitWait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(holdingTime));
        if (costs.SpreadSource != EconomicSpreadSource.ObservedBook)
            throw new ArgumentException("Quotes already include the spread.", nameof(costs));

        var entries = StrategyProposalEntryReplay.Compare(opportunities, arms, quotes, coverage, cancellationToken);
        var index = quotes.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var paths = quotes.OrderBy(q => q.AvailableAt.Value).ThenBy(q => q.StableSequence).ToLookup(q => q.Instrument);
        var intents = arms.SelectMany(a => a.Decisions.Select(d => (a.Id, Decision: d)))
            .ToDictionary(x => (x.Id, x.Decision.OpportunityId), x => x.Decision.Intent);
        var end = coverage.ToDictionary(c => c.Instrument, c => c.CompleteThrough);
        var results = new List<ProposalQuoteMarkout>(entries.Count);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Outcome != ProposalEntryOutcome.ModeledFill)
            {
                results.Add(new(entry, entry.Outcome is ProposalEntryOutcome.Unavailable or ProposalEntryOutcome.RightCensored
                    ? ProposalMarkoutState.EntryUnknown : ProposalMarkoutState.NoEntry));
                continue;
            }

            var fill = index[entry.FillQuoteId!];
            if (holdingTime > DateTimeOffset.MaxValue - fill.AvailableAt.Value
                || maximumExitWait > DateTimeOffset.MaxValue - fill.AvailableAt.Value - holdingTime)
                throw new ArgumentOutOfRangeException(nameof(maximumExitWait), "Markout horizon exceeds supported UTC time.");
            var target = fill.AvailableAt.Value.Add(holdingTime);
            var expiry = target.Add(maximumExitWait);
            ProposalEntryQuote? exit = null;
            foreach (var q in paths[fill.Instrument])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (q.AvailableAt.Value >= expiry || q.AvailableAt.Value > end[fill.Instrument]!.Value) break;
                if (q.EventTime.Value >= target) { exit = q; break; }
            }
            if (exit is null)
            {
                results.Add(new(entry, ProposalMarkoutState.ExitCensored));
                continue;
            }
            var isLong = intents[(entry.ArmId, entry.OpportunityId)]!.Direction == Direction.Long;
            var open = entry.ModeledFillPrice!.Value;
            var close = isLong ? exit.Bid : exit.Ask;
            var gross = isLong ? close - open : open - close;
            decimal? fee = (open + close) * costs.TakerFeeRate;
            decimal? slip = 2 * costs.AdverseSlippagePerUnit;
            results.Add(new(entry, fee.HasValue && slip.HasValue ? ProposalMarkoutState.Observed : ProposalMarkoutState.CostsUnknown,
                exit.Id, close, gross, fee, slip, gross - fee - slip));
        }
        return results.AsReadOnly();
    }
}
