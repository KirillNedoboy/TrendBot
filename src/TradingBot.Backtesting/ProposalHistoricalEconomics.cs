using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record ProposalHistoricalOrder(string OpportunityId, string Variant, InstrumentId Instrument,
    Direction Direction, UtcTimestamp DecisionTime, decimal ReferenceEntry, decimal Stop, decimal? Target,
    EconomicExitManagement Exit, decimal? LimitPrice, TimeSpan EntryTtl)
{
    public IReadOnlyDictionary<DateTimeOffset, ProposalHistoricalExitFrame>? AdaptiveFrames { get; init; }
    public TimeSpan? MaximumHold { get; init; }
    public decimal? PartialFraction { get; init; }
}

public sealed record ProposalHistoricalExitFrame(UtcTimestamp KnownAt, decimal Close, PrizrakCFrame Frame);

public sealed record ProposalHistoricalResult(string Disposition, string Reason, ModeledEconomicPositionResult? Position,
    decimal? NetR, decimal? MaeR, decimal? MfeR, decimal? MaximumMarkToMarketDrawdown,
    IReadOnlyList<EconomicPortfolioSample> Marks)
{
    public decimal? InitialPriceRisk { get; init; }
    public decimal? BudgetR { get; init; }
}

/// <summary>Offline only. Disjoint closed-bar cohorts, one instrument and one opportunity. Public
/// OHLC is not a tape. Market entry uses the first strictly later opening print. Passive limits are
/// strict-through, all-or-none, no price improvement, no queue evidence. The fill time on an
/// intrabar limit is an upper bound, not a fabricated exchange trade timestamp.</summary>
public static class ProposalHistoricalEconomics
{
    public static ProposalHistoricalResult Evaluate(ProposalHistoricalOrder order, IReadOnlyList<EconomicBarObservation> bars,
        EconomicReplayPolicy policy, decimal riskBudget, IReadOnlyList<EconomicFundingObservation>? funding = null)
    {
        for (int size = 64; ; size = Math.Min(1_000_000, size * 2))
        {
            var result = EvaluateBounded(order, bars, policy, riskBudget, funding, size);
            if (result.Reason != "extend-contiguous-followup") return result;
        }
    }

    private static ProposalHistoricalResult EvaluateBounded(ProposalHistoricalOrder order, IReadOnlyList<EconomicBarObservation> bars,
        EconomicReplayPolicy policy, decimal riskBudget, IReadOnlyList<EconomicFundingObservation>? funding, int followup)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(policy);
        if (riskBudget <= 0m || order.EntryTtl <= TimeSpan.Zero || order.MaximumHold <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(riskBudget));
        if (string.IsNullOrWhiteSpace(order.OpportunityId) || string.IsNullOrWhiteSpace(order.Variant) || !Enum.IsDefined(order.Direction))
            throw new ArgumentException("An identified directed opportunity is required.", nameof(order));
        bool buy = order.Direction == Direction.Long;
        var rules = policy.InstrumentRules;
        if (order.Stop <= 0m || order.ReferenceEntry <= 0m || order.Target <= 0m || order.LimitPrice <= 0m)
            return Empty("Rejected", "invalid-price");
        if (policy.Costs.SpreadSource != EconomicSpreadSource.ScenarioAssumption
            || policy.Costs.ScenarioBidAskSpread is not { } spread || policy.Costs.AdverseSlippagePerUnit is not { } slippage
            || policy.Costs.TakerFeeRate is not { } taker || (order.LimitPrice.HasValue && !policy.Costs.MakerFeeRate.HasValue))
            return Empty("Unknown", "missing-declared-OHLC-cost-policy");
        decimal reference = order.LimitPrice ?? order.ReferenceEntry;
        if (!Geometry(reference, order.Stop, order.Target)) return Empty("Rejected", "invalid-decision-geometry");
        decimal stop, costEntry, adverseStop;
        try
        {
            stop = EconomicQuantizer.ConservativePrice(order.Direction, EconomicFillRole.Stop, order.Stop, rules);
            var adjustment = spread / 2m + slippage;
            costEntry = EconomicQuantizer.ConservativePrice(order.Direction, EconomicFillRole.Entry,
                order.LimitPrice ?? (reference + (buy ? adjustment : -adjustment)), rules);
            adverseStop = EconomicQuantizer.ConservativePrice(order.Direction, EconomicFillRole.Stop,
                stop + (buy ? -adjustment : adjustment), rules);
        }
        catch (Exception ex) when (ex is ArithmeticException or ArgumentOutOfRangeException)
        { return Empty("Rejected", "non-executable-cost-adjusted-geometry"); }
        if (!Geometry(costEntry, stop, order.Target) || order.LimitPrice.HasValue && costEntry != order.LimitPrice)
            return Empty("Rejected", "invalid-tick-geometry-or-off-tick-limit");
        decimal plannedRisk = Math.Abs(costEntry - adverseStop) +
            costEntry * (order.LimitPrice.HasValue ? policy.Costs.MakerFeeRate!.Value : taker) + adverseStop * taker;
        decimal cappedQuantity = Math.Min(riskBudget / plannedRisk, policy.MaximumGrossNotional.Amount / costEntry);
        decimal entryFee = costEntry * (order.LimitPrice.HasValue ? policy.Costs.MakerFeeRate!.Value : taker);
        decimal initialCashPerUnit = costEntry + entryFee + Math.Abs(costEntry - reference);
        decimal qty = EconomicQuantizer.FloorQuantity(Math.Min(cappedQuantity, policy.InitialCash.Amount / initialCashPerUnit), rules);
        if (qty < rules.MinimumQuantity.Value || qty * costEntry < rules.MinimumNotional.Amount)
            return Empty("Rejected", "risk-sized-order-below-minimum");
        if (bars.Count == 0) return Empty("Unknown", "no-price-path");
        DateTimeOffset decision = order.DecisionTime.Value;
        DateTimeOffset expiry = decision + order.EntryTtl;
        int start = FirstEndingAfter(bars, decision);
        if (start >= bars.Count) return Empty("Unknown", "no-post-decision-bars");
        var first = bars[start];
        var interval = first.EventTime.Value - first.OpenTime.Value;
        if (order.AdaptiveFrames is null && order.Exit != EconomicExitManagement.Fixed && interval != TimeSpan.FromHours(1))
            return Empty("Unknown", "native-management-clock-requires-hourly-bars");
        if (first.OpenTime.Value > decision || interval <= TimeSpan.Zero)
            return Empty("Unknown", "gap-at-decision");
        // A bar spanning a late decision cannot establish a subsequent maker fill. A limit
        // known exactly at its open may fill only on a subsequent strict excursion from a
        // nonmarketable open. Orders at an intra-bar cut need finer evidence.
        if (order.LimitPrice.HasValue && first.OpenTime.Value != decision)
            return Empty("Unknown", "intrabar-limit-activation-order-unknown");
        int index = start;
        EconomicBarObservation? filledBar = null;
        bool passive = order.LimitPrice is not null;
        while (index < bars.Count)
        {
            var bar = bars[index];
            if (bar.InstrumentId != order.Instrument || bar.EventTime.Value - bar.OpenTime.Value != interval
                || index > start && bar.OpenTime != bars[index - 1].EventTime)
                return Empty("Unknown", "entry-gap-or-partition-change");
            if (bar.OpenTime.Value >= expiry) break;
            if (passive)
            {
                if (bar.EventTime.Value > expiry) return Empty("Unknown", "expiry-inside-bar");
                var limit = order.LimitPrice!.Value;
                if (index == start && (buy ? bar.Open.Value <= limit : bar.Open.Value >= limit))
                    return Empty("Rejected", "limit-marketable-at-submission");
                if (buy ? bar.Low.Value < limit : bar.High.Value > limit) { filledBar = bar; break; }
            }
            else if (bar.OpenTime.Value > decision) { filledBar = bar; break; }
            index++;
        }
        if (filledBar is null)
        {
            if (index == bars.Count && bars[^1].EventTime.Value < expiry)
                return Empty("Unknown", "right-censored-before-entry-expiry");
            return passive ? Empty("NoFill", "expired-without-strict-through")
                : Empty("Unknown", "no-strictly-later-opening-print-before-expiry");
        }
        UtcTimestamp entryAt = passive ? filledBar.EventTime : filledBar.OpenTime;
        if (entryAt.Value <= decision) return Empty("Unknown", "no-causal-entry-print");
        if (passive && filledBar.AvailableAt != filledBar.EventTime)
            return Empty("Unknown", "intrabar-fill-evidence-late");
        decimal entryRef = order.LimitPrice ?? filledBar.Open.Value;
        if (!Geometry(entryRef, stop, order.Target)) return Empty("Rejected", "fill-invalidates-protection");
        // A marketable/touched tagged print is synthesized solely from the declared OHLC
        // assumption. For maker limits the book is not observed: admission is established by
        // the resting open and strict excursion above. No synthetic depth/book/queue is emitted.
        UtcTimestamp? latest = null;
        int warm = Math.Max(0, index - 55);
        while (warm < index && (bars[warm].InstrumentId != order.Instrument || bars[warm].AvailableAt.Value > entryAt.Value)) warm++;
        var observations = new List<EconomicReplayObservation>();
        long sequence = 0;
        for (int i = warm; i < index; i++)
        {
            var b = bars[i];
            if (b.InstrumentId != order.Instrument || b.AvailableAt.Value > entryAt.Value
                || b.EventTime.Value - b.OpenTime.Value != interval || i > warm && b.OpenTime != bars[i - 1].EventTime)
                return Empty("Unknown", "invalid-trailing-warmup-path");
            observations.Add(Copy(b, sequence++, true)); latest = b.AvailableAt;
        }
        string prefix = "proposal:" + order.OpportunityId + ":";
        // Recognized historical entry only; the coordinator must still size/check/publish the
        // fill with its true Maker/Limit or Taker/Market attribution.
        var print = new EconomicTradeObservation(prefix + "ohlc-entry-proxy", order.Instrument,
            entryAt, entryAt, sequence++, new(entryRef), new(qty));
        observations.Add(print);
        bool crossedStopInFillBar = passive && (buy ? filledBar.Low.Value <= stop : filledBar.High.Value >= stop);
        if (crossedStopInFillBar)
        {
            decimal adverse = buy ? Math.Min(filledBar.Open.Value, stop) : Math.Max(filledBar.Open.Value, stop);
            observations.Add(new EconomicTradeObservation(prefix + "entry-bar-adverse-stop-proxy", order.Instrument,
                entryAt, entryAt, sequence++, new(adverse), new(qty)));
        }
        latest = entryAt;
        bool gap = false;
        int horizon = index;
        bool extend = false;
        while (horizon < bars.Count)
        {
            var b = bars[horizon];
            if (b.InstrumentId != order.Instrument || b.EventTime.Value - b.OpenTime.Value != interval
                || horizon > index && b.OpenTime != bars[horizon - 1].EventTime || b.AvailableAt.Value < latest.Value)
            { gap = true; break; }
            if (horizon > index)
            {
                if (b.OpenTime.Value < latest.Value) { gap = true; break; }
                // Opening print is a stated OHLC proxy, not a tape trade. It lets timed exits and
                // gap protection settle at the opening cut before funding later inside this bar.
                observations.Add(new EconomicTradeObservation(prefix + "ohlc-open:" + horizon, order.Instrument,
                    b.OpenTime, b.OpenTime, sequence++, b.Open, new(qty)));
            }
            observations.Add(Copy(b, sequence++, passive && horizon == index));
            latest = b.AvailableAt; horizon++;
            if (order.MaximumHold.HasValue && b.OpenTime.Value >= entryAt.Value + order.MaximumHold.Value)
                break;
            if (horizon - index >= followup && horizon < bars.Count && followup < policy.Limits.MaximumObservations - 58)
            { extend = true; break; }
            if (observations.Count >= policy.Limits.MaximumObservations - 2 && horizon < bars.Count)
            { gap = true; break; }
        }
        if (funding is not null)
        {
            foreach (var f in funding)
                if (f.InstrumentId == order.Instrument && f.EventTime.Value > entryAt.Value && f.AvailableAt.Value <= latest.Value)
                    observations.Add(new EconomicFundingObservation(f.ObservationId, f.InstrumentId, f.EventTime,
                        f.AvailableAt, sequence++, f.Rate, f.FundingMarkPrice));
        }
        if (observations.Count > policy.Limits.MaximumObservations) return Empty("Unknown", "candidate-replay-budget");
        var market = new EconomicExecutionPolicy(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.Zero);
        var entry = new EconomicExecutionPolicy(passive ? EconomicOrderType.Limit : EconomicOrderType.Market,
            passive ? EconomicLiquidity.Maker : EconomicLiquidity.Taker, passive ? new(entryRef) : null,
            // Eligibility is fixed before replay, not inferred from the future fill delay.
            // The preceding prehistory bars are management-only; the first eligible synthetic
            // entry print is produced by the causal open/strict-through rule above.
            1m, TimeSpan.FromTicks(1));
        var request = new EconomicPositionRequest(order.OpportunityId, order.Instrument, order.Direction, order.DecisionTime,
            0, new(qty), new(reference), new(stop), order.Target.HasValue ? new(order.Target.Value) : null, entry, market,
            market, new("proposal-historical-v1", order.Exit, order.PartialFraction));
        var replay = ModeledEconomicReplayCoordinator.ReplayCore(policy, [request], observations, order, default);
        var pos = replay.Positions.Single();
        if (pos.State == EconomicPositionState.Open && extend) return Empty("Open", "extend-contiguous-followup");
        if (pos.EnteredAt is null)
            return new(pos.State == EconomicPositionState.Rejected ? "Rejected" : "Unknown", pos.Reason,
                pos, null, null, null, null, []);
        if (policy.Funding.Mode == EconomicFundingMode.RequireObserved && pos.ExitedAt is { } exit)
        {
            var lastFill = pos.Fills[^1];
            var terminal = bars[FirstEndingAt(exit.Value, bars, index, horizon)];
            bool intrabarExit = lastFill.SourceObservationId == terminal.ObservationId;
            bool uncertain = funding is null || passive && (policy.Funding.CoverageStart is null ||
                policy.Funding.CoverageStart.Value > filledBar.OpenTime.Value) || funding.Any(f => f.InstrumentId == order.Instrument &&
                (passive && f.EventTime.Value > filledBar.OpenTime.Value && f.EventTime.Value <= entryAt.Value
                    || f.EventTime.Value > entryAt.Value && f.EventTime.Value < exit.Value && f.AvailableAt.Value > latest.Value
                    || intrabarExit && f.EventTime.Value > terminal.OpenTime.Value && f.EventTime.Value < exit.Value));
            if (uncertain)
                pos = new(pos.PositionId, pos.State, pos.RequestedQuantity.Value, pos.ModeledQuantity.Value, pos.OpenQuantity.Value,
                    pos.Fills, pos.GrossPnl, pos.Costs, EconomicNetValue.Unknown("funding-order-or-coverage-unknown"),
                    pos.Reason, pos.EnteredAt, pos.ExitedAt, pos.StopAmendments);
        }
        decimal unitRisk = Math.Abs(pos.Fills[0].ExecutionPrice.Value - stop);
        decimal realizedRisk = pos.ModeledQuantity.Value * unitRisk;
        decimal? r = realizedRisk > 0m && pos.ModeledNet.Amount.HasValue ? pos.ModeledNet.Amount.Value / realizedRisk : null;
        var settledIds = replay.Ledger.Where(l => l.Kind == EconomicLedgerEntryKind.Funding)
            .Select(l => l.SourceObservationId).ToHashSet(StringComparer.Ordinal);
        var marks = replay.PortfolioSamples.Where(s => s.At.Value >= entryAt.Value &&
            (pos.ExitedAt is null || s.At.Value <= pos.ExitedAt.Value || s.ObservationId == pos.Fills[^1].SourceObservationId || settledIds.Contains(s.ObservationId))).ToArray();
        decimal adverseMove = 0m, favorableMove = 0m;
        for (int i = index; i < horizon; i++)
        {
            var b = bars[i];
            if (passive && i == index || pos.ExitedAt is not null && b.EventTime.Value >= pos.ExitedAt.Value) continue;
            Include(b.Low.Value); Include(b.High.Value);
        }
        foreach (var fill in pos.Fills) Include(fill.ExecutionPrice.Value);
        string reason = pos.Reason == "modeled-position-closed" ? pos.Fills[^1].Role.ToString() : pos.Reason;
        if (pos.State == EconomicPositionState.Open && gap) reason = "follow-up-gap-or-replay-cap";
        var status = pos.State == EconomicPositionState.Open && gap ? "Unknown" : pos.State.ToString();
        return new(status, reason, pos, r, unitRisk > 0m ? adverseMove / unitRisk : null,
            unitRisk > 0m ? favorableMove / unitRisk : null,
            pos.ModeledNet.Amount is null ? null : replay.MaximumDrawdown.Amount, marks)
        { InitialPriceRisk = realizedRisk, BudgetR = pos.ModeledNet.Amount / riskBudget };

        bool Geometry(decimal e, decimal s, decimal? t) => buy ? e > s && (t is null || t > e) : e < s && (t is null || t < e);
        void Include(decimal price)
        {
            decimal pnl = (buy ? 1m : -1m) * (price - pos.Fills[0].ExecutionPrice.Value);
            adverseMove = Math.Min(adverseMove, pnl); favorableMove = Math.Max(favorableMove, pnl);
        }
    }

    private static int FirstEndingAt(DateTimeOffset at, IReadOnlyList<EconomicBarObservation> bars, int lo, int hi)
    {
        int last = hi - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (bars[mid].EventTime.Value < at) lo = mid + 1; else hi = mid;
        }
        return Math.Min(lo, last);
    }

    private static int FirstEndingAfter(IReadOnlyList<EconomicBarObservation> bars, DateTimeOffset at)
    {
        int lo = 0, hi = bars.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (bars[mid].EventTime.Value <= at) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static EconomicBarObservation Copy(EconomicBarObservation b, long seq, bool suppressEntryAndExit) =>
        new(b.ObservationId, b.InstrumentId, b.OpenTime, b.EventTime, b.AvailableAt, seq,
            b.Open, b.High, b.Low, b.Close, b.Bid, b.Ask, suppressEntryAndExit);
    private static ProposalHistoricalResult Empty(string disposition, string reason) =>
        new(disposition, reason, null, null, null, null, null, []);
}

