using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Versioned causal replay engine for failed-breakout-reversal-candidate vs failed-breakout-reversal-v2
/// (stop ATR buffer/floor, stop-distance admission filter, directional close location, and bar-close BE@R).
/// Pure and deterministic; no I/O, orders, or funding.
/// </summary>
public static class FailedBreakoutV2Replay
{
    public const string BaselineVariant = "failed-breakout-reversal-candidate";
    public const string CandidateVariant = "failed-breakout-reversal-v2";
    public const string AlgorithmVersion = "failed-breakout-reversal-v2-sl-cloc-be-v1";

    public static IReadOnlyList<FailedBreakoutV2Policy> DefaultArms { get; } =
    [
        new(BaselineVariant, null, null, null, null, null, null),
        new("failed-breakout-v2-sl-buf", 0.25m, 1.0m, null, null, null, null),
        new("failed-breakout-v2-sl-filter", null, null, 0.80m, 0.75m, null, null),
        new("failed-breakout-v2-cloc50", null, null, null, null, 0.50m, null),
        new(CandidateVariant, 0.25m, 1.0m, null, null, 0.50m, 1.5m),
        new("failed-breakout-v2-filter-combo", null, null, 0.80m, 0.75m, 0.50m, 1.5m),
        new("failed-breakout-v2-be2.0", 0.25m, 1.0m, null, null, 0.50m, 2.0m),
    ];

    public static FailedBreakoutV2StudyReport RunStudy(
        string datasetLabel,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        IReadOnlyList<FailedBreakoutV2Policy> arms,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetLabel);
        ArgumentNullException.ThrowIfNull(barsBySymbol);
        ArgumentNullException.ThrowIfNull(arms);
        if (barsBySymbol.Count == 0)
            throw new ArgumentException("At least one symbol series is required.", nameof(barsBySymbol));
        if (arms.Count == 0)
            throw new ArgumentException("At least one arm policy is required.", nameof(arms));

        string[] symbols = barsBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
        DateTimeOffset dataStart = DateTimeOffset.MaxValue;
        DateTimeOffset dataEnd = DateTimeOffset.MinValue;
        int totalBars = 0;

        foreach (string symbol in symbols)
        {
            IReadOnlyList<ScreenerBar> bars = barsBySymbol[symbol];
            if (bars.Count == 0)
                throw new ArgumentException($"Symbol {symbol} has no hourly bars.", nameof(barsBySymbol));
            totalBars += bars.Count;
            if (bars[0].CloseTime.Value < dataStart) dataStart = bars[0].CloseTime.Value;
            if (bars[^1].CloseTime.Value > dataEnd) dataEnd = bars[^1].CloseTime.Value;
        }

        DateTimeOffset midpoint = dataStart + TimeSpan.FromTicks((dataEnd - dataStart).Ticks / 2);
        var armReports = new List<FailedBreakoutArmReport>(arms.Count);

        foreach (FailedBreakoutV2Policy policy in arms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawTrades = new List<FailedBreakoutV2Trade>();
            foreach (string symbol in symbols)
            {
                rawTrades.AddRange(EvaluateSymbol(symbol, barsBySymbol[symbol], policy, cancellationToken));
            }

            var clusterCounts = new Dictionary<(DateTimeOffset DecisionUtc, string Side), int>();
            foreach (FailedBreakoutV2Trade trade in rawTrades)
            {
                var key = (trade.DecisionUtc, trade.Side);
                clusterCounts[key] = clusterCounts.GetValueOrDefault(key) + 1;
            }

            ReplayTradeSummary[] summaries = rawTrades
                .Select(t =>
                {
                    int size = clusterCounts[(t.DecisionUtc, t.Side)];
                    decimal? riskPct = t.EntryPrice is > 0m
                        ? Math.Abs(t.EntryPrice.Value - t.InitialStop) / t.EntryPrice.Value * 100m
                        : null;
                    return new ReplayTradeSummary(t.SignalId, t.Symbol, t.Side, t.DecisionUtc,
                        t.EntryUtc, t.ExitUtc, t.GrossPercent, t.NetPercent, t.NetR, riskPct, t.State, size, 1m / size);
                })
                .OrderBy(static t => t.DecisionUtc)
                .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
                .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
                .ToArray();

            AggregatedStudyMetrics agg =
                AcceptedBreakoutV2Replay.AggregateSummaries(summaries, symbols, dataStart, dataEnd, midpoint);

            armReports.Add(new(policy, agg.EqualWeight, agg.ClusterNormalized, agg.ClusterBuckets,
                agg.EqualHalves, agg.CalendarHalfYears, agg.CalendarYears, agg.Quarters, agg.BySymbol));
        }

        return new(AlgorithmVersion, datasetLabel, dataStart, dataEnd, symbols.Length, totalBars, armReports);
    }

    public static IReadOnlyList<FailedBreakoutV2Trade> EvaluateSymbol(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        FailedBreakoutV2Policy policy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(hourly);
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();

        if (hourly.Count <= ResearchDonchian.Lookback)
            return [];
        if (hourly[0].InstrumentId.Value != symbol)
            throw new ArgumentException("Instrument does not match the requested symbol.", nameof(hourly));

        ResearchSymbolFilters filters = FourHourSignalEngine.GetFilters(symbol);
        decimal tickSize = filters.TickSize;
        decimal?[] atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        var results = new List<FailedBreakoutV2Trade>();
        DateTimeOffset? occupiedUntil = null;

        for (int i = ResearchDonchian.Lookback; i < hourly.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar bar = hourly[i];
            var cut = new CausalEventCursor(bar.ClosedValueAvailableAt, bar.StableSequence);
            DonchianResearchCut detected = ResearchDonchian.Detect(hourly, cut, i);
            if (detected.Status != DonchianResearchStatus.Ready || detected.Events.Count != 1)
                continue;
            DonchianResearchEvent ev = detected.Events[0];
            if (ev.IsOutsideBar || ev.FailedBreakoutReversalSide is not { } reversal)
                continue;

            bool buy = reversal == Direction.Long;
            decimal sgn = buy ? 1m : -1m;

            // Directional close location filter (causal, on closed bar i).
            if (policy.MinDirectionalCloseLocation is decimal minCloc)
            {
                decimal rng = bar.Bar.High.Value - bar.Bar.Low.Value;
                decimal cloc = rng > 0m ? (bar.Close.Value - bar.Bar.Low.Value) / rng : 0.5m;
                decimal dirCloc = buy ? cloc : 1m - cloc;
                if (dirCloc < minCloc)
                    continue;
            }

            if (occupiedUntil.HasValue && bar.CloseTime.Value <= occupiedUntil.Value)
                continue;

            decimal target = ev.Level + (ev.OppositeLevel - ev.Level) / 2m;
            decimal rawStop;
            if (policy.StopBufferAtr is null && policy.MinimumStopAtr is null)
            {
                rawStop = ev.Extreme + (reversal == Direction.Short ? tickSize : -tickSize);
            }
            else
            {
                if (atr[i] is not decimal barAtr || barAtr <= 0m)
                    continue;
                decimal bufStop = ev.Extreme - sgn * ((policy.StopBufferAtr ?? 0m) * barAtr);
                decimal floorStop = policy.MinimumStopAtr is decimal minAtr
                    ? bar.Close.Value - sgn * (minAtr * barAtr)
                    : bufStop;
                rawStop = buy ? Math.Min(bufStop, floorStop) : Math.Max(bufStop, floorStop);
            }

            if (rawStop <= 0m || target <= 0m)
                continue;

            decimal roundedStop = filters.ConservativePrice(reversal, ResearchFillRole.Stop, rawStop);
            if (policy.FilterMinimumStopPercent is decimal minPct)
            {
                decimal slPct = Math.Abs(bar.Close.Value - roundedStop) / bar.Close.Value * 100m;
                if (slPct < minPct)
                    continue;
            }

            if (policy.FilterMinimumStopAtr is decimal minFiltAtr)
            {
                if (atr[i] is not decimal a || a <= 0m || Math.Abs(bar.Close.Value - roundedStop) / a < minFiltAtr)
                    continue;
            }

            FailedBreakoutV2Trade trade = FollowMarketHourlyFixedTarget(
                symbol, policy, reversal, i, roundedStop, target, hourly, atr, filters, out DateTimeOffset? terminalBarCloseUtc);
            results.Add(trade);

            if (trade.State == "Closed" && trade.ExitUtc.HasValue)
                occupiedUntil = trade.ExitUtc.Value;
            else if (trade.State == "Ambiguous" && terminalBarCloseUtc.HasValue)
                occupiedUntil = terminalBarCloseUtc.Value;
            else if (trade.State is "Active" or "Pending" or "Ambiguous")
                occupiedUntil = DateTimeOffset.MaxValue;
        }

        return results;
    }

    private static FailedBreakoutV2Trade FollowMarketHourlyFixedTarget(
        string symbol,
        FailedBreakoutV2Policy policy,
        Direction side,
        int signalIndex,
        decimal stop,
        decimal rawTarget,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        out DateTimeOffset? terminalBarCloseUtc)
    {
        terminalBarCloseUtc = null;
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;

        DateTimeOffset decisionUtc = hourly[signalIndex].CloseTime.Value;
        DateTimeOffset availableUtc = hourly[signalIndex].ClosedValueAvailableAt.Value;
        string id = AcceptedBreakoutV2Replay.ComputeSignalId(symbol, "Donchian", policy.VariantName, decisionUtc, side);
        decimal roundedTarget = filters.ConservativePrice(side, ResearchFillRole.Target, rawTarget);

        if (signalIndex + 1 >= hourly.Count)
        {
            return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
                null, null, null, stop, stop, roundedTarget, null, null, null, null, 0m, 0m,
                "Pending", "awaiting-next-open", 1, 1m, false);
        }

        int first = signalIndex + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        DateTimeOffset entryUtc = hourly[first].Bar.OpenTime.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m
            || roundedTarget <= 0m || Sign(roundedTarget - entry) <= 0m)
        {
            return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
                null, null, entry, stop, stop, roundedTarget, null, null, null, null, 0m, 0m,
                "Rejected", "invalid-risk", 1, 1m, false);
        }

        decimal riskPct = Math.Abs(entry - stop) / entry * 100m;
        decimal mfe = 0m;
        decimal mae = 0m;
        decimal currentStop = stop;
        decimal? exitPrice = null;
        decimal? gross = null;
        decimal? net = null;
        decimal? netR = null;
        DateTimeOffset? exitUtc = null;
        string state = "Active";
        string reason = "open";
        bool beTriggered = false;
        var costs = FourHourSignalEngine.GetCosts;

        void UpdateExcursions(decimal favorable, decimal adverse)
        {
            mfe = Math.Max(mfe, Sign(favorable - entry) / entry * 100m);
            mae = Math.Min(mae, Sign(adverse - entry) / entry * 100m);
        }

        void CloseAt(int idx, DateTimeOffset time, decimal reference, ResearchFillRole role, string closeReason)
        {
            decimal? causalAtr = idx > 0 ? atr[idx - 1] : null;
            decimal adverse = causalAtr.HasValue
                && costs.VariableExecutionRatesFor(role, causalAtr.Value, reference) is { } rates
                ? reference * (rates.HalfSpreadRate + rates.SlippageRate) : 0m;
            decimal execExit = filters.ConservativePrice(side, role, reference - Sign(adverse));
            decimal fees = entry * costs.FeeRateFor(ResearchFillRole.Entry) + execExit * costs.FeeRateFor(role);
            gross = Sign(reference - entry) / entry * 100m;
            net = (Sign(execExit - entry) - fees) / entry * 100m;
            netR = riskPct > 0m ? net / riskPct : null;
            exitPrice = execExit;
            exitUtc = time;
            state = "Closed";
            reason = closeReason;
        }

        for (int i = first; i < hourly.Count; i++)
        {
            Bar b = hourly[i].Bar;
            if (Sign(b.Open.Value - currentStop) <= 0m)
            {
                UpdateExcursions(b.Open.Value, b.Open.Value);
                CloseAt(i, b.OpenTime.Value, b.Open.Value, ResearchFillRole.Stop, "gap-through-stop-open-reference");
                break;
            }
            if (Sign(b.Open.Value - roundedTarget) >= 0m)
            {
                UpdateExcursions(b.Open.Value, b.Open.Value);
                CloseAt(i, b.OpenTime.Value, roundedTarget, ResearchFillRole.Target, "target-open-conservative-reference");
                break;
            }

            decimal adverse = buy ? b.Low.Value : b.High.Value;
            decimal favorable = buy ? b.High.Value : b.Low.Value;
            bool hitStop = Sign(adverse - currentStop) <= 0m;
            bool hitTarget = Sign(favorable - roundedTarget) >= 0m;
            if (hitStop && hitTarget)
            {
                state = "Ambiguous";
                reason = "same-bar-stop-and-target";
                terminalBarCloseUtc = b.CloseTime.Value;
                break;
            }
            if (hitStop)
            {
                UpdateExcursions(entry, currentStop);
                CloseAt(i, b.CloseTime.Value, currentStop, ResearchFillRole.Stop, "intrabar-stop");
                break;
            }
            if (hitTarget)
            {
                UpdateExcursions(roundedTarget, adverse);
                CloseAt(i, b.CloseTime.Value, roundedTarget, ResearchFillRole.Target, "fixed-target-intrabar");
                break;
            }

            UpdateExcursions(favorable, adverse);

            // Strictly causal bar-close breakeven activation: applies starting bar i + 1 only.
            if (policy.BreakevenTriggerR is decimal beR && !beTriggered && riskPct > 0m && mfe >= beR * riskPct)
            {
                decimal rawBe = entry * (1m + Sign(policy.BreakevenCostBufferPercent / 100m));
                decimal beStop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawBe);
                if (buy ? beStop > currentStop && beStop < b.Close.Value
                    : beStop < currentStop && beStop > b.Close.Value)
                {
                    currentStop = beStop;
                    beTriggered = true;
                }
            }

            int elapsed = i + 1 - first;
            if (elapsed >= PrizrakComparison.MaximumHours)
            {
                if (i + 1 < hourly.Count)
                {
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value,
                        ResearchFillRole.Stop, "declared-time-exit-next-open");
                }
                else
                {
                    reason = "declared-time-exit-pending";
                }
                break;
            }
        }

        return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
            entryUtc, exitUtc, entry, stop, currentStop, roundedTarget, exitPrice,
            gross, net, netR, mfe, mae, state, reason, 1, 1m, beTriggered);
    }
}

public sealed record FailedBreakoutV2Policy(
    string VariantName,
    decimal? StopBufferAtr,
    decimal? MinimumStopAtr,
    decimal? FilterMinimumStopPercent,
    decimal? FilterMinimumStopAtr,
    decimal? MinDirectionalCloseLocation,
    decimal? BreakevenTriggerR,
    decimal BreakevenCostBufferPercent = 0.16m);

public sealed record FailedBreakoutV2Trade(
    string SignalId,
    string Symbol,
    string Variant,
    string Side,
    DateTimeOffset DecisionUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? EntryPrice,
    decimal InitialStop,
    decimal CurrentStop,
    decimal Target,
    decimal? ExitPrice,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal MfePercent,
    decimal MaePercent,
    string State,
    string Reason,
    int ClusterSize,
    decimal ClusterWeight,
    bool BreakevenTriggered);

public sealed record FailedBreakoutArmReport(
    FailedBreakoutV2Policy Policy,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized,
    IReadOnlyList<SliceMetrics> ClusterBuckets,
    IReadOnlyList<PeriodSliceMetrics> EqualHalves,
    IReadOnlyList<PeriodSliceMetrics> CalendarHalfYears,
    IReadOnlyList<PeriodSliceMetrics> CalendarYears,
    IReadOnlyList<SliceMetrics> Quarters,
    IReadOnlyList<SliceMetrics> BySymbol);

public sealed record FailedBreakoutV2StudyReport(
    string AlgorithmVersion,
    string DatasetLabel,
    DateTimeOffset DataStartUtc,
    DateTimeOffset DataEndUtc,
    int SymbolCount,
    int TotalHourlyBars,
    IReadOnlyList<FailedBreakoutArmReport> Arms);
