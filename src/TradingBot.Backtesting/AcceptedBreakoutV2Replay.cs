using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Versioned causal replay engine for accepted-close-breakout vs accepted-close-breakout-v2
/// (own 4H trend alignment, bar-close breakeven stop protection, trailing21, and portfolio Cluster 1/N).
/// Pure and deterministic; no I/O, orders, or funding.
/// </summary>
public static class AcceptedBreakoutV2Replay
{
    public const string BaselineVariant = "accepted-close-breakout";
    public const string CandidateVariant = "accepted-close-breakout-v2";
    public const string AlgorithmVersion = "accepted-close-breakout-v2-own4h-be-cluster-v1";

    private const int InitialStopChannelBars = 13;

    private static readonly PriceContextFeatureConfiguration CoreHtfContext = new(
        "1h", "4h",
        new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
        2, 2, 14, PriceContextAtrMode.Rma,
        PriceContextChannelCenterKind.Ema, 20, null,
        PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
        PriceContextMovingAverageKind.Ema, 2, null, null, null);

    public static IReadOnlyList<AcceptedBreakoutV2Policy> DefaultArms { get; } =
    [
        new(BaselineVariant, AcceptedBreakoutHtfFilter.None, null),
        new("accepted-close-breakout-v2-own4h-ema", AcceptedBreakoutHtfFilter.Own4hEma921Deadband, null),
        new("accepted-close-breakout-v2-own4h-core", AcceptedBreakoutHtfFilter.Own4hCoreConfirmed, null),
        new(CandidateVariant, AcceptedBreakoutHtfFilter.Own4hEma921Deadband, 1.5m),
        new("accepted-close-breakout-v2-core-be1.5", AcceptedBreakoutHtfFilter.Own4hCoreConfirmed, 1.5m),
        new("accepted-close-breakout-v2-be1.0", AcceptedBreakoutHtfFilter.Own4hEma921Deadband, 1.0m),
        new("accepted-close-breakout-v2-be2.0", AcceptedBreakoutHtfFilter.Own4hEma921Deadband, 2.0m),
    ];

    public static AcceptedBreakoutV2StudyReport RunStudy(
        string datasetLabel,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        IReadOnlyList<AcceptedBreakoutV2Policy> arms,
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
        var armReports = new List<ArmReport>(arms.Count);

        foreach (AcceptedBreakoutV2Policy policy in arms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawTrades = new List<AcceptedBreakoutV2Trade>();
            foreach (string symbol in symbols)
            {
                rawTrades.AddRange(EvaluateSymbol(symbol, barsBySymbol[symbol], policy, cancellationToken));
            }

            // Assign simultaneous cross-symbol same-side cluster size/weight causally at DecisionUtc.
            var clusterCounts = new Dictionary<(DateTimeOffset DecisionUtc, string Side), int>();
            foreach (AcceptedBreakoutV2Trade trade in rawTrades)
            {
                var key = (trade.DecisionUtc, trade.Side);
                clusterCounts[key] = clusterCounts.GetValueOrDefault(key) + 1;
            }

            var trades = rawTrades
                .Select(t =>
                {
                    int size = clusterCounts[(t.DecisionUtc, t.Side)];
                    return t with { ClusterSize = size, ClusterWeight = 1m / size };
                })
                .OrderBy(static t => t.DecisionUtc)
                .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
                .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
                .ToArray();

            ReplayTradeSummary[] summaries = trades.Select(ToSummary).ToArray();
            AggregatedStudyMetrics agg = AggregateSummaries(summaries, symbols, dataStart, dataEnd, midpoint);
            armReports.Add(new(policy, agg.EqualWeight, agg.ClusterNormalized, agg.ClusterBuckets,
                agg.EqualHalves, agg.CalendarHalfYears, agg.CalendarYears, agg.Quarters, agg.BySymbol));
        }

        return new(AlgorithmVersion, datasetLabel, dataStart, dataEnd, symbols.Length, totalBars, armReports);
    }

    public static IReadOnlyList<AcceptedBreakoutV2Trade> EvaluateSymbol(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        AcceptedBreakoutV2Policy policy,
        CancellationToken cancellationToken) =>
        EvaluateSymbolCore(symbol, hourly, policy, precomputedAtr: null, precomputedCoreHtf: null, cancellationToken);

    internal static IReadOnlyList<AcceptedBreakoutV2Trade> EvaluateSymbolWithCache(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        AcceptedBreakoutV2Policy policy,
        decimal?[]? precomputedAtr,
        ResearchCompressionHtf[]? precomputedCoreHtf,
        CancellationToken cancellationToken) =>
        EvaluateSymbolCore(symbol, hourly, policy, precomputedAtr, precomputedCoreHtf, cancellationToken);

    private static List<AcceptedBreakoutV2Trade> EvaluateSymbolCore(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        AcceptedBreakoutV2Policy policy,
        decimal?[]? precomputedAtr,
        ResearchCompressionHtf[]? precomputedCoreHtf,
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
        decimal?[] atr = precomputedAtr ?? SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        bool usePrecomputedCore = policy.HtfFilter == AcceptedBreakoutHtfFilter.Own4hCoreConfirmed
            && precomputedCoreHtf is not null
            && precomputedCoreHtf.Length == hourly.Count;

        ScreenerBar[] fourHour = [];
        decimal?[] ema9 = [];
        decimal?[] ema21 = [];
        if (policy.HtfFilter != AcceptedBreakoutHtfFilter.None && !usePrecomputedCore)
        {
            ScreenerBar first = hourly[0];
            fourHour = ConfirmedBreakoutStrategy.AggregateFourHour(hourly)
                .Select(b => new ScreenerBar(first.SourceId, b.Bar, b.QuoteVolume, b.ReceiveTime, b.AvailabilityTime, b.StableSequence))
                .ToArray();
            if (policy.HtfFilter == AcceptedBreakoutHtfFilter.Own4hEma921Deadband && fourHour.Length > 0)
            {
                decimal[] closes = fourHour.Select(static b => b.Close.Value).ToArray();
                ema9 = ComputeEmaSeries(closes, 9);
                ema21 = ComputeEmaSeries(closes, 21);
            }
        }

        int higherCount = 0;
        int computedHigher = 0;
        PriceContextHtfRegime? coreRegime = null;
        bool coreReady = false;
        var results = new List<AcceptedBreakoutV2Trade>();
        DateTimeOffset? occupiedUntil = null;

        for (int i = ResearchDonchian.Lookback; i < hourly.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar bar = hourly[i];
            var cut = new CausalEventCursor(bar.ClosedValueAvailableAt, bar.StableSequence);

            // Advance causal 4H pointer on every hourly bar so Core HTF state stays strictly aligned.
            if (policy.HtfFilter != AcceptedBreakoutHtfFilter.None && !usePrecomputedCore && fourHour.Length > 0)
            {
                while (higherCount < fourHour.Length
                    && fourHour[higherCount].CloseTime.Value <= bar.CloseTime.Value
                    && fourHour[higherCount].IsEligible(cut))
                {
                    higherCount++;
                }

                if (policy.HtfFilter == AcceptedBreakoutHtfFilter.Own4hCoreConfirmed && higherCount != computedHigher)
                {
                    ScreenerBar first = hourly[0];
                    var htfInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h",
                        first.Bar.OpenTime, [], "4h", fourHour[0].Bar.OpenTime,
                        new ArraySegment<ScreenerBar>(fourHour, 0, higherCount), []);
                    var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(htfInput, cut, CoreHtfContext);
                    if (ctx.IsReady && ctx.CurrentBar == fourHour[higherCount - 1] && ctx.ConfirmedRegime is { } confirmed)
                    {
                        coreRegime = confirmed;
                        coreReady = true;
                    }
                    else
                    {
                        coreRegime = null;
                        coreReady = false;
                    }
                    computedHigher = higherCount;
                }
            }

            DonchianResearchCut detected = ResearchDonchian.Detect(hourly, cut, i);
            if (detected.Status != DonchianResearchStatus.Ready || detected.Events.Count != 1)
                continue;
            DonchianResearchEvent ev = detected.Events[0];
            if (ev.IsOutsideBar || ev.Kind != DonchianBreakoutKind.Accepted)
                continue;

            if (policy.HtfFilter != AcceptedBreakoutHtfFilter.None)
            {
                bool aligned;
                if (usePrecomputedCore)
                {
                    ResearchCompressionHtf htf = precomputedCoreHtf![i];
                    aligned = ev.Direction == Direction.Long
                        ? htf == ResearchCompressionHtf.Bull
                        : htf == ResearchCompressionHtf.Bear;
                }
                else
                {
                    bool fresh = higherCount > 0
                        && bar.CloseTime.Value - fourHour[higherCount - 1].CloseTime.Value < TimeSpan.FromHours(4);
                    if (!fresh)
                        continue;

                    if (policy.HtfFilter == AcceptedBreakoutHtfFilter.Own4hEma921Deadband)
                    {
                        int hIdx = higherCount - 1;
                        if (ema9[hIdx] is not decimal f || ema21[hIdx] is not decimal s || s <= 0m)
                            continue;
                        decimal diffPct = (f - s) / s * 100m;
                        aligned = ev.Direction == Direction.Long
                            ? diffPct > policy.EmaDeadbandPercent
                            : diffPct < -policy.EmaDeadbandPercent;
                    }
                    else
                    {
                        aligned = coreReady && (ev.Direction == Direction.Long
                            ? coreRegime == PriceContextHtfRegime.Bull
                            : coreRegime == PriceContextHtfRegime.Bear);
                    }
                }

                if (!aligned)
                    continue;
            }

            if (occupiedUntil.HasValue && bar.CloseTime.Value <= occupiedUntil.Value)
                continue;

            (decimal? lower13, decimal? upper13) = DonchianFlowSignalEvaluator.PriorChannel(hourly, i, InitialStopChannelBars, cut);
            decimal? rawStop = ev.Direction == Direction.Long ? lower13 : upper13;
            if (rawStop is not > 0m)
                continue;

            AcceptedBreakoutV2Trade trade = FollowMarketHourly(
                symbol, policy, ev.Direction, i, rawStop.Value, hourly, atr, filters);
            results.Add(trade);

            if (trade.State == "Closed" && trade.ExitUtc.HasValue)
                occupiedUntil = trade.ExitUtc.Value;
            else if (trade.State is "Active" or "Pending" or "Ambiguous")
                occupiedUntil = DateTimeOffset.MaxValue;
        }

        return results;
    }

    private static AcceptedBreakoutV2Trade FollowMarketHourly(
        string symbol,
        AcceptedBreakoutV2Policy policy,
        Direction side,
        int signalIndex,
        decimal rawStop,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;

        DateTimeOffset decisionUtc = hourly[signalIndex].CloseTime.Value;
        DateTimeOffset availableUtc = hourly[signalIndex].ClosedValueAvailableAt.Value;
        string id = ComputeSignalId(symbol, "Donchian", policy.VariantName, decisionUtc, side);
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);

        if (signalIndex + 1 >= hourly.Count)
        {
            return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
                null, null, null, stop, stop, null, null, null, null, 0m, 0m,
                "Pending", "awaiting-next-open", 1, 1m, false);
        }

        int first = signalIndex + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        DateTimeOffset entryUtc = hourly[first].Bar.OpenTime.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m)
        {
            return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
                null, null, entry, stop, stop, null, null, null, null, 0m, 0m,
                "Rejected", "invalid-risk", 1, 1m, false);
        }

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
            decimal riskPct = Math.Abs(entry - stop) / entry * 100m;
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

            decimal adverse = buy ? b.Low.Value : b.High.Value;
            decimal favorable = buy ? b.High.Value : b.Low.Value;
            if (Sign(adverse - currentStop) <= 0m)
            {
                UpdateExcursions(entry, currentStop);
                CloseAt(i, b.CloseTime.Value, currentStop, ResearchFillRole.Stop, "intrabar-stop");
                break;
            }

            UpdateExcursions(favorable, adverse);

            // Strictly causal bar-close breakeven activation: applies starting bar i + 1 only.
            if (policy.BreakevenTriggerPercent is decimal beTrigger && !beTriggered && mfe >= beTrigger)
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

            if (i >= policy.TrailingChannelBars)
            {
                var cut = new CausalEventCursor(hourly[i].ClosedValueAvailableAt, hourly[i].StableSequence);
                (decimal? lo, decimal? hi) = DonchianFlowSignalEvaluator.PriorChannel(hourly, i, policy.TrailingChannelBars, cut);
                decimal? trailRaw = buy ? lo : hi;
                if (trailRaw is > 0m)
                {
                    decimal candidate = filters.ConservativePrice(side, ResearchFillRole.Stop, trailRaw.Value);
                    if (buy ? candidate > currentStop && candidate < b.Close.Value
                        : candidate < currentStop && candidate > b.Close.Value)
                    {
                        currentStop = candidate;
                    }
                }
            }
        }

        return new(id, symbol, policy.VariantName, side.ToString(), decisionUtc, availableUtc,
            entryUtc, exitUtc, entry, stop, currentStop, exitPrice,
            gross, net, netR, mfe, mae, state, reason, 1, 1m, beTriggered);
    }

    private static ReplayTradeSummary ToSummary(AcceptedBreakoutV2Trade t)
    {
        decimal? riskPct = t.EntryPrice is > 0m
            ? Math.Abs(t.EntryPrice.Value - t.InitialStop) / t.EntryPrice.Value * 100m
            : null;
        return new(t.SignalId, t.Symbol, t.Side, t.DecisionUtc, t.EntryUtc, t.ExitUtc,
            t.GrossPercent, t.NetPercent, t.NetR, riskPct, t.State, t.ClusterSize, t.ClusterWeight);
    }

    internal static AggregatedStudyMetrics AggregateSummaries(
        IReadOnlyList<ReplayTradeSummary> trades,
        IReadOnlyList<string> symbols,
        DateTimeOffset dataStart,
        DateTimeOffset dataEnd,
        DateTimeOffset midpoint)
    {
        PortfolioMetrics eq = ComputeMetricsCore(trades, clusterNormalized: false);
        PortfolioMetrics cn = ComputeMetricsCore(trades, clusterNormalized: true);

        SliceMetrics[] clusterBuckets =
        [
            BuildSummarySlice("Isolated (1)", trades.Where(static t => t.ClusterSize == 1).ToArray()),
            BuildSummarySlice("Small (2-3)", trades.Where(static t => t.ClusterSize is >= 2 and <= 3).ToArray()),
            BuildSummarySlice("Large (4+)", trades.Where(static t => t.ClusterSize >= 4).ToArray()),
        ];

        PeriodSliceMetrics[] equalHalves =
        [
            BuildPeriodSlice("Period-H1", dataStart, midpoint,
                trades.Where(t => t.DecisionUtc >= dataStart && t.DecisionUtc < midpoint).ToArray()),
            BuildPeriodSlice("Period-H2", midpoint, dataEnd,
                trades.Where(t => t.DecisionUtc >= midpoint && t.DecisionUtc <= dataEnd).ToArray()),
        ];

        PeriodSliceMetrics[] calendarHalfYears = trades
            .GroupBy(static t => CalendarHalfYearBounds(t.DecisionUtc))
            .OrderBy(static g => g.Key.StartUtc)
            .Select(g => BuildPeriodSlice(g.Key.Label, g.Key.StartUtc, g.Key.EndUtc, g.ToArray()))
            .ToArray();

        PeriodSliceMetrics[] calendarYears = trades
            .GroupBy(static t => CalendarYearBounds(t.DecisionUtc))
            .OrderBy(static g => g.Key.StartUtc)
            .Select(g => BuildPeriodSlice(g.Key.Label, g.Key.StartUtc, g.Key.EndUtc, g.ToArray()))
            .ToArray();

        SliceMetrics[] quarters = trades
            .GroupBy(static t => QuarterLabel(t.DecisionUtc), StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(g => BuildSummarySlice(g.Key, g.ToArray()))
            .ToArray();

        SliceMetrics[] bySymbol = symbols
            .Select(sym => BuildSummarySlice(sym, trades.Where(t => t.Symbol == sym).ToArray()))
            .ToArray();

        return new(eq, cn, clusterBuckets, equalHalves, calendarHalfYears, calendarYears, quarters, bySymbol);
    }

    internal static PeriodSliceMetrics BuildPeriodSlice(
        string label,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        IReadOnlyList<ReplayTradeSummary> trades) =>
        new(label, startUtc, endUtc,
            ComputeMetricsCore(trades, clusterNormalized: false),
            ComputeMetricsCore(trades, clusterNormalized: true));

    internal static SliceMetrics BuildSummarySlice(string label, IReadOnlyList<ReplayTradeSummary> trades) =>
        new(label, ComputeMetricsCore(trades, clusterNormalized: false), ComputeMetricsCore(trades, clusterNormalized: true));

    internal static PortfolioMetrics ComputeMetricsCore(
        IReadOnlyList<ReplayTradeSummary> trades,
        bool clusterNormalized,
        decimal? weightOverride = null,
        decimal initialEquity = 10000m,
        decimal riskPerRFraction = 0.005m)
    {
        int active = trades.Count(static t => t.State == "Active");
        int ambiguous = trades.Count(static t => t.State == "Ambiguous");
        ReplayTradeSummary[] closed = trades
            .Where(static t => t.State == "Closed" && t.NetPercent.HasValue && t.NetR.HasValue)
            .OrderBy(static t => t.ExitUtc ?? t.DecisionUtc)
            .ThenBy(static t => t.DecisionUtc)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();

        if (closed.Length == 0)
        {
            return new(trades.Count, 0, active, ambiguous, 0, 0,
                0m, 0m, 0m, 0m, 0m, 0m, 0m,
                0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m,
                0m, 0m, initialEquity, riskPerRFraction, initialEquity, 0m, 0m, 0m);
        }

        decimal sumW = 0m;
        decimal sumNet = 0m;
        decimal grossProfitPct = 0m;
        decimal grossLossPct = 0m;
        decimal winPctW = 0m;
        decimal lossPctW = 0m;
        decimal sumR = 0m;
        decimal posR = 0m;
        decimal negR = 0m;
        decimal winRW = 0m;
        decimal lossRW = 0m;
        decimal costDragPct = 0m;
        decimal costDragR = 0m;
        int wins = 0;
        int losses = 0;
        decimal rCurve = 0m;
        decimal rPeak = 0m;
        decimal maxDdR = 0m;
        decimal compEquity = initialEquity;
        decimal compPeak = initialEquity;
        decimal maxEqDdPct = 0m;

        foreach (ReplayTradeSummary t in closed)
        {
            decimal w = weightOverride ?? (clusterNormalized ? t.ClusterWeight : 1m);
            decimal netP = t.NetPercent!.Value;
            decimal r = t.NetR!.Value;
            sumW += w;

            decimal wNet = netP * w;
            sumNet += wNet;
            if (netP > 0m)
            {
                wins++;
                grossProfitPct += wNet;
                winPctW += w;
            }
            else if (netP < 0m)
            {
                losses++;
                grossLossPct += -wNet;
                lossPctW += w;
            }

            decimal wr = r * w;
            sumR += wr;
            if (wr > 0m)
            {
                posR += wr;
                winRW += w;
            }
            else if (wr < 0m)
            {
                negR += -wr;
                lossRW += w;
            }

            if (t.GrossPercent is decimal grossP)
            {
                decimal dragP = grossP - netP;
                costDragPct += dragP * w;
                if (t.RiskPercent is > 0m)
                    costDragR += (dragP / t.RiskPercent.Value) * w;
            }

            rCurve += wr;
            if (rCurve > rPeak) rPeak = rCurve;
            decimal ddR = rPeak - rCurve;
            if (ddR > maxDdR) maxDdR = ddR;

            decimal nextEquity = compEquity * (1m + riskPerRFraction * wr);
            compEquity = nextEquity > 0m ? nextEquity : 0m;
            if (compEquity > compPeak) compPeak = compEquity;
            decimal ddPct = compPeak > 0m ? (compPeak - compEquity) / compPeak * 100m : 0m;
            if (ddPct > maxEqDdPct) maxEqDdPct = ddPct;
        }

        // Keep full decimal precision internally; round only at final presentation.
        decimal winRate = (decimal)wins / closed.Length * 100m;
        decimal avgNet = sumW > 0m ? sumNet / sumW : 0m;
        decimal avgWinPct = winPctW > 0m ? grossProfitPct / winPctW : 0m;
        decimal avgLossPct = lossPctW > 0m ? -grossLossPct / lossPctW : 0m;
        decimal avgR = sumW > 0m ? sumR / sumW : 0m;
        decimal avgWinR = winRW > 0m ? posR / winRW : 0m;
        decimal avgLossR = lossRW > 0m ? -negR / lossRW : 0m;
        decimal pfR = negR > 0m ? posR / negR : (posR > 0m ? 999m : 0m);
        decimal compoundedReturnPct = initialEquity > 0m ? (compEquity - initialEquity) / initialEquity * 100m : 0m;

        return new(trades.Count, closed.Length, active, ambiguous, wins, losses,
            winRate, sumNet, avgNet, grossProfitPct, grossLossPct, avgWinPct, avgLossPct,
            sumR, avgR, posR, negR, avgWinR, avgLossR, pfR, maxDdR,
            costDragPct, costDragR, initialEquity, riskPerRFraction, compEquity, compoundedReturnPct, maxEqDdPct, sumW);
    }

    private static decimal?[] ComputeEmaSeries(decimal[] closes, int period)
    {
        var result = new decimal?[closes.Length];
        if (closes.Length < period)
            return result;

        decimal sum = 0m;
        for (int i = 0; i < period; i++)
            sum += closes[i];

        decimal ema = sum / period;
        result[period - 1] = ema;
        decimal k = 2m / (period + 1);
        for (int i = period; i < closes.Length; i++)
        {
            ema = closes[i] * k + ema * (1m - k);
            result[i] = ema;
        }

        return result;
    }

    internal static (string Label, DateTimeOffset StartUtc, DateTimeOffset EndUtc) CalendarHalfYearBounds(DateTimeOffset utc)
    {
        int year = utc.UtcDateTime.Year;
        int half = utc.UtcDateTime.Month <= 6 ? 1 : 2;
        DateTimeOffset start = new(year, half == 1 ? 1 : 7, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset end = half == 1
            ? new(year, 7, 1, 0, 0, 0, TimeSpan.Zero)
            : new(year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string label = string.Create(CultureInfo.InvariantCulture, $"{year:D4}-H{half}");
        return (label, start, end);
    }

    internal static (string Label, DateTimeOffset StartUtc, DateTimeOffset EndUtc) CalendarYearBounds(DateTimeOffset utc)
    {
        int year = utc.UtcDateTime.Year;
        DateTimeOffset start = new(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset end = new(year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        string label = string.Create(CultureInfo.InvariantCulture, $"{year:D4}");
        return (label, start, end);
    }

    internal static string QuarterLabel(DateTimeOffset utc)
    {
        int q = (utc.UtcDateTime.Month - 1) / 3 + 1;
        return string.Create(CultureInfo.InvariantCulture, $"{utc.UtcDateTime.Year:D4}-Q{q}");
    }

    internal static string ComputeSignalId(string symbol, string family, string variant,
        DateTimeOffset decisionUtc, Direction side)
    {
        string key = FormattableString.Invariant($"variant-v1|{symbol}|{family}|{variant}|{decisionUtc:O}|{side}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}

internal sealed record ReplayTradeSummary(
    string SignalId,
    string Symbol,
    string Side,
    DateTimeOffset DecisionUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal? RiskPercent,
    string State,
    int ClusterSize,
    decimal ClusterWeight);

internal sealed record AggregatedStudyMetrics(
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized,
    IReadOnlyList<SliceMetrics> ClusterBuckets,
    IReadOnlyList<PeriodSliceMetrics> EqualHalves,
    IReadOnlyList<PeriodSliceMetrics> CalendarHalfYears,
    IReadOnlyList<PeriodSliceMetrics> CalendarYears,
    IReadOnlyList<SliceMetrics> Quarters,
    IReadOnlyList<SliceMetrics> BySymbol);

public enum AcceptedBreakoutHtfFilter
{
    None,
    Own4hEma921Deadband,
    Own4hCoreConfirmed
}

public sealed record AcceptedBreakoutV2Policy(
    string VariantName,
    AcceptedBreakoutHtfFilter HtfFilter,
    decimal? BreakevenTriggerPercent,
    decimal BreakevenCostBufferPercent = 0.16m,
    int TrailingChannelBars = 21,
    decimal EmaDeadbandPercent = 0.15m);

public sealed record AcceptedBreakoutV2Trade(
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

public sealed record PortfolioMetrics(
    int TotalTrades,
    int ClosedTrades,
    int ActiveTrades,
    int AmbiguousTrades,
    int Wins,
    int Losses,
    decimal WinRatePercent,
    decimal SumNetPercent,
    decimal AvgNetPercent,
    decimal GrossProfitPercent,
    decimal GrossLossPercent,
    decimal AvgWinPercent,
    decimal AvgLossPercent,
    decimal SumR,
    decimal AvgR,
    decimal GrossProfitR,
    decimal GrossLossR,
    decimal AvgWinR,
    decimal AvgLossR,
    decimal ProfitFactorR,
    decimal MaxDrawdownR,
    decimal TotalCostDragPercent,
    decimal TotalCostDragR,
    decimal InitialEquity,
    decimal RiskPerRFraction,
    decimal FinalEquity,
    decimal CompoundedReturnPercent,
    decimal MaxEquityDrawdownPercent,
    decimal EffectiveClusters);

public sealed record SliceMetrics(
    string Label,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record PeriodSliceMetrics(
    string Label,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record ArmReport(
    AcceptedBreakoutV2Policy Policy,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized,
    IReadOnlyList<SliceMetrics> ClusterBuckets,
    IReadOnlyList<PeriodSliceMetrics> EqualHalves,
    IReadOnlyList<PeriodSliceMetrics> CalendarHalfYears,
    IReadOnlyList<PeriodSliceMetrics> CalendarYears,
    IReadOnlyList<SliceMetrics> Quarters,
    IReadOnlyList<SliceMetrics> BySymbol);

public sealed record AcceptedBreakoutV2StudyReport(
    string AlgorithmVersion,
    string DatasetLabel,
    DateTimeOffset DataStartUtc,
    DateTimeOffset DataEndUtc,
    int SymbolCount,
    int TotalHourlyBars,
    IReadOnlyList<ArmReport> Arms);
