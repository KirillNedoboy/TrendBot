using System.Globalization;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Independent read-only validation and audit engine for the three frozen candidate strategies:
///   1) accepted-close-breakout-v2-core-be1.5 (BE @ 1.5% price MFE, NOT 1.5R)
///   2) v4-fixed-box-breakout-boxstop
///   3) v4-fixed-box-price-volume-retest
/// Explicitly excludes failed-breakout-reversal-* strategies.
/// Pure and deterministic; no I/O, network calls, or live mutations.
/// </summary>
public static class StrategyValidationAudit
{
    public const string AuditVersion = "strategy-validation-audit-v1";
    public const string Strategy1Id = "accepted-close-breakout-v2-core-be1.5";
    public const string Strategy2Id = "v4-fixed-box-breakout-boxstop";
    public const string Strategy3Id = "v4-fixed-box-price-volume-retest";
    public const int BootstrapSeed = 20261229;
    public const int BootstrapResamples = 2000;
    public const decimal InitialEquity = 10000m;
    public const decimal RiskPerRFraction = 0.005m;
    private static readonly int[] TopRemovalCounts = [1, 3, 5];
    private static readonly decimal[] CostMultipliers = [1.0m, 1.5m, 2.0m];

    public static AcceptedBreakoutV2Policy Strategy1Policy { get; } = new(
        Strategy1Id,
        AcceptedBreakoutHtfFilter.Own4hCoreConfirmed,
        BreakevenTriggerPercent: 1.5m,
        BreakevenCostBufferPercent: 0.16m,
        TrailingChannelBars: 21);

    public static CompressionV4Policy Strategy2Policy { get; } = new(
        Strategy2Id,
        PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
        new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral),
        BreakevenTriggerPercent: null,
        UseBoxExtremeStopFloor: true,
        MinimumStopAtr: 2m,
        TrailingChannelBars: 21);

    public static CompressionV4Policy Strategy3Policy { get; } = new(
        Strategy3Id,
        PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
        new(3, 6, ResearchCompressionEntry.PriceVolumeRetest, ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: 1m),
        BreakevenTriggerPercent: null,
        UseBoxExtremeStopFloor: false,
        MinimumStopAtr: 2m,
        TrailingChannelBars: 21);

    public static StrategyValidationAuditReport RunAudit(
        string datasetLabel,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        IReadOnlyDictionary<string, IReadOnlyList<ResearchFundingRateObservation>>? fundingBySymbol,
        bool isUntouchedOos,
        string sampleClassificationNote,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetLabel);
        ArgumentNullException.ThrowIfNull(barsBySymbol);
        if (barsBySymbol.Count == 0)
            throw new ArgumentException("At least one symbol is required.", nameof(barsBySymbol));

        string[] symbols = barsBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
        DateTimeOffset dataStart = DateTimeOffset.MaxValue;
        DateTimeOffset dataEnd = DateTimeOffset.MinValue;
        int totalBars = 0;
        var symbolBarCounts = new List<SymbolBarCoverage>(symbols.Length);

        foreach (string symbol in symbols)
        {
            IReadOnlyList<ScreenerBar> bars = barsBySymbol[symbol];
            if (bars.Count == 0)
                throw new ArgumentException($"Symbol {symbol} has no bars.", nameof(barsBySymbol));
            totalBars += bars.Count;
            DateTimeOffset sStart = bars[0].Bar.OpenTime.Value;
            DateTimeOffset sEnd = bars[^1].CloseTime.Value;
            if (bars[0].CloseTime.Value < dataStart) dataStart = bars[0].CloseTime.Value;
            if (bars[^1].CloseTime.Value > dataEnd) dataEnd = bars[^1].CloseTime.Value;
            int expected = (int)Math.Round((sEnd - sStart).TotalHours);
            symbolBarCounts.Add(new(symbol, bars.Count, expected, sStart, sEnd));
        }

        int totalSpanHours = (int)Math.Round((dataEnd - dataStart).TotalHours) + 1;
        DateTimeOffset midpoint = dataStart + TimeSpan.FromTicks((dataEnd - dataStart).Ticks / 2);

        // Precompute price-context-v4 observations, HTF regimes, and ATR once per symbol.
        var v4Cache = new Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)>(StringComparer.Ordinal);
        var coreHtfBySymbol = new Dictionary<string, ResearchCompressionHtf[]?>(StringComparer.Ordinal);
        foreach (string symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = CompressionV4Replay.BuildObservations(
                barsBySymbol[symbol], PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion, cancellationToken);
            v4Cache[symbol] = entry;
            coreHtfBySymbol[symbol] = entry.Obs.Length == barsBySymbol[symbol].Count
                ? entry.Obs.Select(static o => o.Htf).ToArray()
                : null;
        }

        // Precompute causal BTC regimes from the cached v4 observations (if BTCUSDT exists in dataset).
        Dictionary<DateTimeOffset, BtcRegimePoint>? btcRegimes = barsBySymbol.TryGetValue("BTCUSDT", out var btcBars)
            ? BuildCausalBtcRegimes(btcBars, v4Cache["BTCUSDT"].Obs, v4Cache["BTCUSDT"].Atr, cancellationToken)
            : null;

        // Evaluate the 3 frozen strategies using the shared per-symbol cache.
        var s1Trades = EvaluateStrategy1(symbols, barsBySymbol, Strategy1Policy, v4Cache, coreHtfBySymbol, cancellationToken);
        var (s2Trades, s2Diag) = EvaluateCompressionFromCache(symbols, barsBySymbol, v4Cache, Strategy2Policy, cancellationToken);
        var (s3Trades, _) = EvaluateCompressionFromCache(symbols, barsBySymbol, v4Cache, Strategy3Policy, cancellationToken);

        // Compute price-context-v2 baseline HTF diagnostics for comparison (not traded).
        int v2TotalH = 0, v2ReadyH = 0, v2BullH = 0, v2BearH = 0, v2NeutralH = 0, v2UnkH = 0;
        foreach (string symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (_, d2, _) = CompressionV4Replay.BuildObservations(
                barsBySymbol[symbol], PriceContextFeatureCalculator.CurrentAlgorithmVersion, cancellationToken);
            v2TotalH += d2.TotalHourlyBars;
            v2ReadyH += d2.ReadyHtfHours;
            v2BullH += d2.BullHours;
            v2BearH += d2.BearHours;
            v2NeutralH += d2.NeutralHours;
            v2UnkH += d2.UnknownHours;
        }
        var v2Diag = new CompressionHtfDiagnostics(v2TotalH, v2ReadyH, v2BullH, v2BearH, v2NeutralH, v2UnkH, 0, 0, 0);

        // Build per-strategy detailed audits.
        StrategyAuditResult[] strategyResults =
        [
            BuildStrategyAudit(
                Strategy1Id, "Donchian", "BE@1.5% price MFE (not 1.5R); own 4H Core price-context-v4; trail 21",
                s1Trades, symbols, dataStart, dataEnd, midpoint, btcRegimes, fundingBySymbol,
                RunStrategy1Perturbations(symbols, barsBySymbol, v4Cache, coreHtfBySymbol, cancellationToken), cancellationToken),
            BuildStrategyAudit(
                Strategy2Id, "Compression", "price-context-v4; direct; wait=3 retest=6; box-extreme stop floor; minStop=2.0*ATR; trail=21",
                s2Trades, symbols, dataStart, dataEnd, midpoint, btcRegimes, fundingBySymbol,
                RunStrategy2Perturbations(symbols, barsBySymbol, v4Cache, cancellationToken), cancellationToken),
            BuildStrategyAudit(
                Strategy3Id, "Compression", "price-context-v4; price-volume-retest; wait=3 retest=6; vol=1.0x; minStop=2.0*ATR; trail=21",
                s3Trades, symbols, dataStart, dataEnd, midpoint, btcRegimes, fundingBySymbol,
                RunStrategy3Perturbations(symbols, barsBySymbol, v4Cache, cancellationToken), cancellationToken),
        ];

        // Combined multi-strategy portfolios (keep total risk budget constant at 1x across K strategies).
        var byId = new Dictionary<string, IReadOnlyList<AuditTradeRecord>>(StringComparer.Ordinal)
        {
            [Strategy1Id] = s1Trades,
            [Strategy2Id] = s2Trades,
            [Strategy3Id] = s3Trades,
        };

        string[][] combos =
        [
            [Strategy1Id],
            [Strategy1Id, Strategy2Id],
            [Strategy1Id, Strategy3Id],
            [Strategy2Id, Strategy3Id],
            [Strategy1Id, Strategy2Id, Strategy3Id],
        ];

        CombinedPortfolioAudit[] combinedPortfolios = combos
            .Select(combo => BuildCombinedPortfolio(combo, byId, fundingBySymbol))
            .ToArray();

        // Check negative net% anomalies for transparency.
        var anomalies = new List<string>();
        foreach (StrategyAuditResult sr in strategyResults)
        {
            if (sr.EqualWeight.SumNetPercent < -100m)
            {
                anomalies.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{sr.StrategyId}: additive EQ SumNetPercent={sr.EqualWeight.SumNetPercent:0.00}% (< -100%) vs compounded equity return={sr.EqualWeight.CompoundedReturnPercent:0.00}% (at 0.5% risk/R)."));
            }
            if ((sr.EqualWeight.SumNetPercent > 0m && sr.EqualWeight.SumR < 0m)
                || (sr.EqualWeight.SumNetPercent < 0m && sr.EqualWeight.SumR > 0m))
            {
                anomalies.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{sr.StrategyId}: sign divergence between EQ SumNetPercent={sr.EqualWeight.SumNetPercent:0.00}% and EQ SumR={sr.EqualWeight.SumR:0.00}R (driven by heterogeneous stop-distance % across trades)."));
            }
            if (sr.WorstSingleTradeNetPercent < -100m)
            {
                anomalies.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{sr.StrategyId}: single trade below -100% ({sr.WorstSingleTradeNetPercent:0.00}%)."));
            }
        }

        // Also check baseline v1 accepted-close-breakout divergence as context (read-only).
        var baselineTrades = EvaluateStrategy1(symbols, barsBySymbol,
            new(AcceptedBreakoutV2Replay.BaselineVariant, AcceptedBreakoutHtfFilter.None, null),
            v4Cache, coreHtfBySymbol, cancellationToken);
        var baselineSummaries = AssignClusters(baselineTrades).Select(ToSummary).ToArray();
        PortfolioMetrics baselineEq = AcceptedBreakoutV2Replay.ComputeMetricsCore(baselineSummaries, clusterNormalized: false);
        PortfolioMetrics baselineCn = AcceptedBreakoutV2Replay.ComputeMetricsCore(baselineSummaries, clusterNormalized: true);

        return new(
            AuditVersion,
            datasetLabel,
            isUntouchedOos,
            sampleClassificationNote,
            dataStart,
            dataEnd,
            midpoint,
            symbols.Length,
            totalBars,
            totalSpanHours,
            symbolBarCounts,
            v2Diag,
            s2Diag,
            fundingBySymbol is not null && fundingBySymbol.Count > 0,
            new(AcceptedBreakoutV2Replay.BaselineVariant, baselineEq, baselineCn),
            strategyResults,
            combinedPortfolios,
            anomalies);
    }

    private static List<AuditTradeRecord> EvaluateStrategy1(
        string[] symbols,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        AcceptedBreakoutV2Policy policy,
        Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)> v4Cache,
        Dictionary<string, ResearchCompressionHtf[]?> coreHtfBySymbol,
        CancellationToken cancellationToken)
    {
        var list = new List<AuditTradeRecord>();
        foreach (string symbol in symbols)
        {
            ResearchCompressionHtf[]? coreHtf = policy.HtfFilter == AcceptedBreakoutHtfFilter.Own4hCoreConfirmed
                ? coreHtfBySymbol[symbol]
                : null;
            foreach (AcceptedBreakoutV2Trade t in AcceptedBreakoutV2Replay.EvaluateSymbolWithCache(
                symbol, barsBySymbol[symbol], policy, v4Cache[symbol].Atr, coreHtf, cancellationToken))
            {
                decimal? riskPct = t.EntryPrice is > 0m
                    ? Math.Abs(t.EntryPrice.Value - t.InitialStop) / t.EntryPrice.Value * 100m
                    : null;
                list.Add(new(t.SignalId, Strategy1Id, symbol, t.Side, t.DecisionUtc, t.EntryUtc, t.ExitUtc,
                    t.EntryPrice, t.InitialStop, t.ExitPrice, t.GrossPercent, t.NetPercent, t.NetR, riskPct,
                    t.MfePercent, t.MaePercent, t.State, t.Reason, t.BreakevenTriggered, 1, 1m));
            }
        }
        return list;
    }

    private static (List<AuditTradeRecord> Trades, CompressionHtfDiagnostics Diagnostics) EvaluateCompressionFromCache(
        string[] symbols,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)> v4Cache,
        CompressionV4Policy policy,
        CancellationToken cancellationToken)
    {
        var list = new List<AuditTradeRecord>();
        int totalH = 0, readyH = 0, bullH = 0, bearH = 0, neutralH = 0, unkH = 0;
        int compT = 0, brkT = 0, confT = 0;

        foreach (string symbol in symbols)
        {
            var (obs, diag, atr) = v4Cache[symbol];
            var (trades, cCount, bCount, cfCount) = CompressionV4Replay.EvaluateSymbolFromObservations(
                symbol, barsBySymbol[symbol], obs, atr, policy, cancellationToken);
            totalH += diag.TotalHourlyBars;
            readyH += diag.ReadyHtfHours;
            bullH += diag.BullHours;
            bearH += diag.BearHours;
            neutralH += diag.NeutralHours;
            unkH += diag.UnknownHours;
            compT += cCount;
            brkT += bCount;
            confT += cfCount;

            foreach (CompressionTrade t in trades)
            {
                decimal? riskPct = t.EntryPrice is > 0m
                    ? Math.Abs(t.EntryPrice.Value - t.InitialStop) / t.EntryPrice.Value * 100m
                    : null;
                list.Add(new(t.SignalId, policy.ArmName, symbol, t.Side, t.DecisionUtc, t.EntryUtc, t.ExitUtc,
                    t.EntryPrice, t.InitialStop, t.ExitPrice, t.GrossPercent, t.NetPercent, t.NetR, riskPct,
                    t.MfePercent, t.MaePercent, t.State, t.Reason, t.BreakevenTriggered, 1, 1m));
            }
        }

        return (list, new(totalH, readyH, bullH, bearH, neutralH, unkH, compT, brkT, confT));
    }

    private static StrategyAuditResult BuildStrategyAudit(
        string strategyId,
        string family,
        string semanticsNote,
        IReadOnlyList<AuditTradeRecord> rawTrades,
        string[] symbols,
        DateTimeOffset dataStart,
        DateTimeOffset dataEnd,
        DateTimeOffset midpoint,
        Dictionary<DateTimeOffset, BtcRegimePoint>? btcRegimes,
        IReadOnlyDictionary<string, IReadOnlyList<ResearchFundingRateObservation>>? fundingBySymbol,
        IReadOnlyList<PerturbationPoint> perturbations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        AuditTradeRecord[] clustered = AssignClusters(rawTrades);
        ReplayTradeSummary[] summaries = clustered.Select(ToSummary).ToArray();
        AggregatedStudyMetrics agg = AcceptedBreakoutV2Replay.AggregateSummaries(summaries, symbols, dataStart, dataEnd, midpoint);

        decimal avgClusterWeight = agg.ClusterNormalized.ClosedTrades > 0
            ? agg.ClusterNormalized.EffectiveClusters / agg.ClusterNormalized.ClosedTrades
            : 1m;
        PortfolioMetrics exposureMatchedEq = AcceptedBreakoutV2Replay.ComputeMetricsCore(
            summaries, clusterNormalized: false, weightOverride: avgClusterWeight,
            initialEquity: InitialEquity, riskPerRFraction: RiskPerRFraction);

        // Monthly slices with exact UTC bounds.
        PeriodSliceMetrics[] months = summaries
            .GroupBy(static t => MonthBounds(t.DecisionUtc))
            .OrderBy(static g => g.Key.StartUtc)
            .Select(g => AcceptedBreakoutV2Replay.BuildPeriodSlice(g.Key.Label, g.Key.StartUtc, g.Key.EndUtc, g.ToArray()))
            .ToArray();

        // Direction split.
        SliceMetrics[] byDirection =
        [
            AcceptedBreakoutV2Replay.BuildSummarySlice("Long", summaries.Where(static t => t.Side == "Long").ToArray()),
            AcceptedBreakoutV2Replay.BuildSummarySlice("Short", summaries.Where(static t => t.Side == "Short").ToArray()),
        ];

        // Leave-One-Symbol-Out (recompute clusters from scratch!).
        var loso = new List<ExclusionAudit>(symbols.Length);
        foreach (string excluded in symbols)
        {
            AuditTradeRecord[] kept = AssignClusters(rawTrades.Where(t => t.Symbol != excluded).ToArray());
            ReplayTradeSummary[] ks = kept.Select(ToSummary).ToArray();
            loso.Add(new(excluded,
                AcceptedBreakoutV2Replay.ComputeMetricsCore(ks, clusterNormalized: false),
                AcceptedBreakoutV2Replay.ComputeMetricsCore(ks, clusterNormalized: true)));
        }

        // Leave-Two-Symbols-Out: all pairs if <=8 symbols, else all pairs among top-5 symbols by |SumR|.
        string[] ltsoPool = symbols.Length <= 8
            ? symbols
            : agg.BySymbol
                .OrderByDescending(static s => Math.Abs(s.EqualWeight.SumR))
                .ThenBy(static s => s.Label, StringComparer.Ordinal)
                .Take(5)
                .Select(static s => s.Label)
                .Order(StringComparer.Ordinal)
                .ToArray();

        var ltso = new List<ExclusionAudit>();
        for (int i = 0; i < ltsoPool.Length; i++)
        {
            for (int j = i + 1; j < ltsoPool.Length; j++)
            {
                string sA = ltsoPool[i];
                string sB = ltsoPool[j];
                AuditTradeRecord[] kept = AssignClusters(rawTrades.Where(t => t.Symbol != sA && t.Symbol != sB).ToArray());
                ReplayTradeSummary[] ks = kept.Select(ToSummary).ToArray();
                ltso.Add(new($"{sA}+{sB}",
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(ks, clusterNormalized: false),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(ks, clusterNormalized: true)));
            }
        }

        // Top-K trade removal (K = 1, 3, 5) by NetR.
        var topWinners = summaries
            .Where(static t => t.State == "Closed" && t.NetR.HasValue)
            .OrderByDescending(static t => t.NetR!.Value)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();

        TopTradeRemovalAudit[] topRemovals = TopRemovalCounts
            .Select(k =>
            {
                var removedIds = topWinners.Take(k).Select(static t => t.SignalId).ToHashSet(StringComparer.Ordinal);
                var kept = summaries.Where(t => !removedIds.Contains(t.SignalId)).ToArray();
                return new TopTradeRemovalAudit(k,
                    topWinners.Take(k).Sum(static t => t.NetR!.Value),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(kept, clusterNormalized: false),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(kept, clusterNormalized: true));
            })
            .ToArray();

        // BTC causal regime slices.
        SliceMetrics[] btcRegimeSlices = btcRegimes is null
            ? []
            : BuildBtcRegimeSlices(summaries, btcRegimes);

        // Cost sensitivity: 1.0x / 1.5x / 2.0x.
        CostSensitivityAudit[] costSensitivity = CostMultipliers
            .Select(mult => BuildCostSensitivity(mult, summaries))
            .ToArray();

        // Funding rate modeling.
        FundingAudit? fundingAudit = fundingBySymbol is not null && fundingBySymbol.Count > 0
            ? BuildFundingAudit(clustered, fundingBySymbol)
            : null;

        // 7-day calendar block bootstrap (2,000 resamples, fixed seed).
        BootstrapAudit bootstrap = RunBlockBootstrap(summaries, dataStart, dataEnd, BootstrapSeed, BootstrapResamples);

        decimal worstNet = summaries.Where(static t => t.State == "Closed" && t.NetPercent.HasValue)
            .Select(static t => t.NetPercent!.Value).DefaultIfEmpty(0m).Min();

        return new(
            strategyId,
            family,
            semanticsNote,
            agg.EqualWeight,
            agg.ClusterNormalized,
            exposureMatchedEq,
            avgClusterWeight,
            agg.ClusterBuckets,
            agg.EqualHalves,
            agg.CalendarHalfYears,
            agg.CalendarYears,
            agg.Quarters,
            months,
            byDirection,
            agg.BySymbol,
            loso,
            ltso,
            topRemovals,
            btcRegimeSlices,
            costSensitivity,
            fundingAudit,
            bootstrap,
            perturbations,
            worstNet,
            clustered);
    }

    private static CombinedPortfolioAudit BuildCombinedPortfolio(
        string[] strategyIds,
        Dictionary<string, IReadOnlyList<AuditTradeRecord>> tradesByStrategy,
        IReadOnlyDictionary<string, IReadOnlyList<ResearchFundingRateObservation>>? fundingBySymbol)
    {
        int k = strategyIds.Length;
        decimal stratWeight = 1m / k;

        var combinedRaw = new List<AuditTradeRecord>();
        var perStrategyClustered = new List<(AuditTradeRecord Trade, decimal StratClusterWeight)>();

        foreach (string sid in strategyIds)
        {
            AuditTradeRecord[] clusteredStrat = AssignClusters(tradesByStrategy[sid]);
            combinedRaw.AddRange(clusteredStrat);
            foreach (AuditTradeRecord t in clusteredStrat)
            {
                perStrategyClustered.Add((t, stratWeight * t.ClusterWeight));
            }
        }

        // Cross-strategy clustering by (DecisionUtc, Side).
        AuditTradeRecord[] crossClustered = AssignClusters(combinedRaw);
        ReplayTradeSummary[] crossSummaries = crossClustered.Select(ToSummary).ToArray();

        PortfolioMetrics eq = AcceptedBreakoutV2Replay.ComputeMetricsCore(crossSummaries, clusterNormalized: false);
        PortfolioMetrics crossCn = AcceptedBreakoutV2Replay.ComputeMetricsCore(crossSummaries, clusterNormalized: true);

        // Risk-budget normalized (1/K per strategy * 1/N within strategy) so total risk budget stays constant at 1x.
        var rbOrdered = perStrategyClustered
            .Where(static x => x.Trade.State == "Closed" && x.Trade.NetPercent.HasValue && x.Trade.NetR.HasValue)
            .OrderBy(static x => x.Trade.ExitUtc ?? x.Trade.DecisionUtc)
            .ThenBy(static x => x.Trade.DecisionUtc)
            .ThenBy(static x => x.Trade.Symbol, StringComparer.Ordinal)
            .ThenBy(static x => x.Trade.SignalId, StringComparer.Ordinal)
            .ToArray();

        PortfolioMetrics riskBudget = ComputeWeightedPortfolio(rbOrdered, combinedRaw.Count);

        PortfolioMetrics? riskBudgetWithFunding = null;
        if (fundingBySymbol is not null && fundingBySymbol.Count > 0)
        {
            var funded = rbOrdered
                .Select(x => (ApplyFunding(x.Trade, fundingBySymbol, out _, out _), x.StratClusterWeight))
                .ToArray();
            riskBudgetWithFunding = ComputeWeightedPortfolio(funded, combinedRaw.Count);
        }

        // Concurrency & conflict telemetry over closed/active trades with valid EntryUtc & ExitUtc.
        var intervals = combinedRaw
            .Where(static t => t.EntryUtc.HasValue && t.ExitUtc.HasValue && t.ExitUtc > t.EntryUtc)
            .OrderBy(static t => t.EntryUtc!.Value)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ToArray();

        var events = new List<(DateTimeOffset Time, int Delta, decimal RiskDelta)>(intervals.Length * 2);
        foreach (AuditTradeRecord t in intervals)
        {
            decimal w = t.ClusterWeight * stratWeight;
            events.Add((t.EntryUtc!.Value, +1, +w));
            events.Add((t.ExitUtc!.Value, -1, -w));
        }

        // Process exits before entries at exact same timestamp.
        int currPos = 0, maxPos = 0;
        decimal currRisk = 0m, maxRisk = 0m;
        foreach (var ev in events.OrderBy(static e => e.Time).ThenBy(static e => e.Delta))
        {
            currPos += ev.Delta;
            currRisk += ev.RiskDelta;
            if (currPos > maxPos) maxPos = currPos;
            if (currRisk > maxRisk) maxRisk = currRisk;
        }

        int sameSideOverlaps = 0;
        int oppositeConflicts = 0;
        for (int i = 0; i < intervals.Length; i++)
        {
            AuditTradeRecord a = intervals[i];
            for (int j = i + 1; j < intervals.Length; j++)
            {
                AuditTradeRecord b = intervals[j];
                if (b.EntryUtc!.Value >= a.ExitUtc!.Value)
                    break;
                if (a.Symbol != b.Symbol)
                    continue;
                if (a.Side == b.Side) sameSideOverlaps++;
                else oppositeConflicts++;
            }
        }

        int multiClusterEvents = crossClustered
            .GroupBy(static t => (t.DecisionUtc, t.Side))
            .Count(static g => g.Count() >= 2);

        return new(
            string.Join("+", strategyIds),
            strategyIds,
            eq,
            crossCn,
            riskBudget,
            riskBudgetWithFunding,
            maxPos,
            maxRisk,
            sameSideOverlaps,
            oppositeConflicts,
            multiClusterEvents);
    }

    private static PortfolioMetrics ComputeWeightedPortfolio(
        IReadOnlyList<(AuditTradeRecord Trade, decimal Weight)> orderedClosed,
        int totalTrades)
    {
        if (orderedClosed.Count == 0)
            return new(totalTrades, 0, 0, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m, 0m,
                0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, InitialEquity, RiskPerRFraction, InitialEquity, 0m, 0m, 0m);

        decimal sumW = 0m, sumNet = 0m, gProfPct = 0m, gLossPct = 0m, winPctW = 0m, lossPctW = 0m;
        decimal sumR = 0m, posR = 0m, negR = 0m, winRW = 0m, lossRW = 0m, dragPct = 0m, dragR = 0m;
        int wins = 0, losses = 0;
        decimal rCurve = 0m, rPeak = 0m, maxDdR = 0m;
        decimal compEq = InitialEquity, compPeak = InitialEquity, maxEqDdPct = 0m;

        foreach (var (t, w) in orderedClosed)
        {
            decimal netP = t.NetPercent!.Value;
            decimal r = t.NetR!.Value;
            sumW += w;
            decimal wNet = netP * w;
            sumNet += wNet;
            if (netP > 0m) { wins++; gProfPct += wNet; winPctW += w; }
            else if (netP < 0m) { losses++; gLossPct += -wNet; lossPctW += w; }

            decimal wr = r * w;
            sumR += wr;
            if (wr > 0m) { posR += wr; winRW += w; }
            else if (wr < 0m) { negR += -wr; lossRW += w; }

            if (t.GrossPercent is decimal gp)
            {
                decimal d = gp - netP;
                dragPct += d * w;
                if (t.RiskPercent is > 0m) dragR += (d / t.RiskPercent.Value) * w;
            }

            rCurve += wr;
            if (rCurve > rPeak) rPeak = rCurve;
            decimal ddR = rPeak - rCurve;
            if (ddR > maxDdR) maxDdR = ddR;

            decimal nextEq = compEq * (1m + RiskPerRFraction * wr);
            compEq = nextEq > 0m ? nextEq : 0m;
            if (compEq > compPeak) compPeak = compEq;
            decimal ddPct = compPeak > 0m ? (compPeak - compEq) / compPeak * 100m : 0m;
            if (ddPct > maxEqDdPct) maxEqDdPct = ddPct;
        }

        decimal winRate = (decimal)wins / orderedClosed.Count * 100m;
        decimal avgNet = sumW > 0m ? sumNet / sumW : 0m;
        decimal avgWinPct = winPctW > 0m ? gProfPct / winPctW : 0m;
        decimal avgLossPct = lossPctW > 0m ? -gLossPct / lossPctW : 0m;
        decimal avgR = sumW > 0m ? sumR / sumW : 0m;
        decimal avgWinR = winRW > 0m ? posR / winRW : 0m;
        decimal avgLossR = lossRW > 0m ? -negR / lossRW : 0m;
        decimal pfR = negR > 0m ? posR / negR : (posR > 0m ? 999m : 0m);
        decimal compRetPct = (compEq - InitialEquity) / InitialEquity * 100m;

        return new(totalTrades, orderedClosed.Count, 0, 0, wins, losses,
            winRate, sumNet, avgNet, gProfPct, gLossPct, avgWinPct, avgLossPct,
            sumR, avgR, posR, negR, avgWinR, avgLossR, pfR, maxDdR,
            dragPct, dragR, InitialEquity, RiskPerRFraction, compEq, compRetPct, maxEqDdPct, sumW);
    }

    private static List<PerturbationPoint> RunStrategy1Perturbations(
        string[] symbols,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)> v4Cache,
        Dictionary<string, ResearchCompressionHtf[]?> coreHtfBySymbol,
        CancellationToken cancellationToken)
    {
        var results = new List<PerturbationPoint>();
        foreach (decimal be in new[] { 1.25m, 1.50m, 1.75m })
        {
            foreach (int trail in new[] { 18, 21, 24 })
            {
                var policy = new AcceptedBreakoutV2Policy(
                    $"s1-be{be:0.00}-tr{trail}",
                    AcceptedBreakoutHtfFilter.Own4hCoreConfirmed,
                    be, 0.16m, trail);
                var trades = AssignClusters(EvaluateStrategy1(symbols, barsBySymbol, policy, v4Cache, coreHtfBySymbol, cancellationToken));
                var summaries = trades.Select(ToSummary).ToArray();
                results.Add(new(
                    string.Create(CultureInfo.InvariantCulture, $"bePct={be:0.00},trail={trail}"),
                    be == 1.50m && trail == 21,
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: false),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: true)));
            }
        }
        return results;
    }

    private static List<PerturbationPoint> RunStrategy2Perturbations(
        string[] symbols,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)> v4Cache,
        CancellationToken cancellationToken)
    {
        var results = new List<PerturbationPoint>();
        foreach (decimal minAtr in new[] { 1.8m, 2.0m, 2.2m })
        {
            foreach (int trail in new[] { 18, 21, 24 })
            {
                var policy = new CompressionV4Policy(
                    $"s2-minatr{minAtr:0.0}-tr{trail}",
                    PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
                    new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral),
                    null, true, minAtr, trail);
                var (trades, _) = EvaluateCompressionFromCache(symbols, barsBySymbol, v4Cache, policy, cancellationToken);
                var summaries = AssignClusters(trades).Select(ToSummary).ToArray();
                results.Add(new(
                    string.Create(CultureInfo.InvariantCulture, $"minStopAtr={minAtr:0.0},trail={trail}"),
                    minAtr == 2.0m && trail == 21,
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: false),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: true)));
            }
        }
        return results;
    }

    private static List<PerturbationPoint> RunStrategy3Perturbations(
        string[] symbols,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)> v4Cache,
        CancellationToken cancellationToken)
    {
        var results = new List<PerturbationPoint>();
        foreach (decimal vol in new[] { 0.8m, 1.0m, 1.2m })
        {
            foreach (int retest in new[] { 5, 6, 7 })
            {
                var policy = new CompressionV4Policy(
                    $"s3-vol{vol:0.0}-ret{retest}",
                    PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
                    new(3, retest, ResearchCompressionEntry.PriceVolumeRetest, ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: vol),
                    null, false, 2.0m, 21);
                var (trades, _) = EvaluateCompressionFromCache(symbols, barsBySymbol, v4Cache, policy, cancellationToken);
                var summaries = AssignClusters(trades).Select(ToSummary).ToArray();
                results.Add(new(
                    string.Create(CultureInfo.InvariantCulture, $"vol={vol:0.0},retest={retest}"),
                    vol == 1.0m && retest == 6,
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: false),
                    AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: true)));
            }
        }
        return results;
    }

    private static Dictionary<DateTimeOffset, BtcRegimePoint> BuildCausalBtcRegimes(
        IReadOnlyList<ScreenerBar> btcHourly,
        ResearchCompressionBar[] btcObs,
        decimal?[] atr,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<DateTimeOffset, BtcRegimePoint>(btcHourly.Count);
        bool hasObs = btcObs.Length == btcHourly.Count;

        // Rolling 720h causal ATR/Close median window (no future data).
        const int volWindow = 720;
        var volHistory = new Queue<decimal>(volWindow);

        for (int i = 0; i < btcHourly.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar bar = btcHourly[i];

            string trendLabel = !hasObs
                ? "4H-Unknown"
                : btcObs[i].Htf switch
                {
                    ResearchCompressionHtf.Bull or ResearchCompressionHtf.Bear => "4H-Trend",
                    ResearchCompressionHtf.Neutral => "4H-NonTrend",
                    _ => "4H-Unknown"
                };
            string volLabel = "Vol-Unknown";
            if (atr[i] is decimal a && bar.Close.Value > 0m)
            {
                decimal ratio = a / bar.Close.Value;
                if (volHistory.Count >= 168)
                {
                    decimal[] sorted = volHistory.Order().ToArray();
                    decimal median = sorted[sorted.Length / 2];
                    volLabel = ratio >= median ? "HighVol" : "LowVol";
                }
                if (volHistory.Count == volWindow)
                    volHistory.Dequeue();
                volHistory.Enqueue(ratio);
            }

            result[bar.CloseTime.Value] = new(trendLabel, volLabel);
        }

        return result;
    }

    private static SliceMetrics[] BuildBtcRegimeSlices(
        IReadOnlyList<ReplayTradeSummary> summaries,
        Dictionary<DateTimeOffset, BtcRegimePoint> btcRegimes)
    {
        string[] labels = ["4H-Trend", "4H-NonTrend", "4H-Unknown", "HighVol", "LowVol", "Vol-Unknown"];
        var slices = new List<SliceMetrics>(labels.Length);
        foreach (string label in labels)
        {
            var matched = summaries.Where(s =>
            {
                if (!btcRegimes.TryGetValue(s.DecisionUtc, out var pt))
                    return label is "4H-Unknown" or "Vol-Unknown";
                return pt.TrendLabel == label || pt.VolLabel == label;
            }).ToArray();
            slices.Add(AcceptedBreakoutV2Replay.BuildSummarySlice(label, matched));
        }
        return slices.ToArray();
    }

    private static CostSensitivityAudit BuildCostSensitivity(decimal multiplier, IReadOnlyList<ReplayTradeSummary> summaries)
    {
        ReplayTradeSummary[] adjusted = summaries.Select(t =>
        {
            if (t.State != "Closed" || !t.GrossPercent.HasValue || !t.NetPercent.HasValue || t.RiskPercent is not > 0m)
                return t;
            decimal drag = t.GrossPercent.Value - t.NetPercent.Value;
            decimal adjNet = t.GrossPercent.Value - drag * multiplier;
            decimal adjR = adjNet / t.RiskPercent.Value;
            return t with { NetPercent = adjNet, NetR = adjR };
        }).ToArray();

        return new(multiplier,
            AcceptedBreakoutV2Replay.ComputeMetricsCore(adjusted, clusterNormalized: false),
            AcceptedBreakoutV2Replay.ComputeMetricsCore(adjusted, clusterNormalized: true));
    }

    private static FundingAudit BuildFundingAudit(
        AuditTradeRecord[] clustered,
        IReadOnlyDictionary<string, IReadOnlyList<ResearchFundingRateObservation>> fundingBySymbol)
    {
        int tradesWithFunding = 0;
        int totalEvents = 0;
        decimal totalEffectPct = 0m;
        decimal totalEffectR = 0m;

        var adjusted = new List<ReplayTradeSummary>(clustered.Length);
        foreach (AuditTradeRecord t in clustered)
        {
            AuditTradeRecord ft = ApplyFunding(t, fundingBySymbol, out int evCount, out decimal effPct);
            if (evCount > 0)
            {
                tradesWithFunding++;
                totalEvents += evCount;
                totalEffectPct += effPct;
                if (t.RiskPercent is > 0m)
                    totalEffectR += effPct / t.RiskPercent.Value;
            }
            adjusted.Add(ToSummary(ft));
        }

        return new(
            tradesWithFunding,
            totalEvents,
            totalEffectPct,
            totalEffectR,
            AcceptedBreakoutV2Replay.ComputeMetricsCore(adjusted, clusterNormalized: false),
            AcceptedBreakoutV2Replay.ComputeMetricsCore(adjusted, clusterNormalized: true));
    }

    private static AuditTradeRecord ApplyFunding(
        AuditTradeRecord t,
        IReadOnlyDictionary<string, IReadOnlyList<ResearchFundingRateObservation>> fundingBySymbol,
        out int eventsCount,
        out decimal effectPct)
    {
        eventsCount = 0;
        effectPct = 0m;
        if (t.State != "Closed" || !t.EntryUtc.HasValue || !t.ExitUtc.HasValue
            || !t.NetPercent.HasValue || t.RiskPercent is not > 0m)
            return t;
        if (!fundingBySymbol.TryGetValue(t.Symbol, out var rows) || rows.Count == 0)
            return t;

        bool isLong = t.Side == "Long";
        decimal entryMs = t.EntryUtc.Value.ToUnixTimeMilliseconds();
        decimal exitMs = t.ExitUtc.Value.ToUnixTimeMilliseconds();
        decimal sumRate = 0m;

        foreach (ResearchFundingRateObservation obs in rows)
        {
            long setMs = obs.SettlementTime.Value.ToUnixTimeMilliseconds();
            if (setMs <= entryMs)
                continue;
            if (setMs > exitMs)
                break;
            sumRate += obs.FundingRate;
            eventsCount++;
        }

        if (eventsCount == 0)
            return t;

        // Positive funding rate => longs pay shorts.
        effectPct = (isLong ? -sumRate : sumRate) * 100m;
        decimal adjNet = t.NetPercent.Value + effectPct;
        decimal adjR = adjNet / t.RiskPercent.Value;
        return t with { NetPercent = adjNet, NetR = adjR };
    }

    private static BootstrapAudit RunBlockBootstrap(
        IReadOnlyList<ReplayTradeSummary> summaries,
        DateTimeOffset dataStart,
        DateTimeOffset dataEnd,
        int seed,
        int resamples)
    {
        int numBlocks = Math.Max(1, (int)Math.Ceiling((dataEnd - dataStart).TotalDays / 7.0));
        double[] eqBlockSums = new double[numBlocks];
        double[] cnBlockSums = new double[numBlocks];

        foreach (ReplayTradeSummary t in summaries)
        {
            if (t.State != "Closed" || !t.NetR.HasValue)
                continue;
            int idx = (int)Math.Floor((t.DecisionUtc - dataStart).TotalDays / 7.0);
            if (idx < 0) idx = 0;
            if (idx >= numBlocks) idx = numBlocks - 1;
            double r = (double)t.NetR.Value;
            eqBlockSums[idx] += r;
            cnBlockSums[idx] += r * (double)t.ClusterWeight;
        }

        var rng = new Random(seed);
        double[] eqSamples = new double[resamples];
        double[] cnSamples = new double[resamples];
        int eqPos = 0, cnPos = 0;

        for (int b = 0; b < resamples; b++)
        {
            double eSum = 0.0, cSum = 0.0;
            for (int i = 0; i < numBlocks; i++)
            {
                int pick = rng.Next(numBlocks);
                eSum += eqBlockSums[pick];
                cSum += cnBlockSums[pick];
            }
            eqSamples[b] = eSum;
            cnSamples[b] = cSum;
            if (eSum > 0.0) eqPos++;
            if (cSum > 0.0) cnPos++;
        }

        Array.Sort(eqSamples);
        Array.Sort(cnSamples);

        return new(
            numBlocks, resamples, seed,
            SummarizeBootstrap(eqSamples, eqPos),
            SummarizeBootstrap(cnSamples, cnPos));
    }

    private static BootstrapDistribution SummarizeBootstrap(double[] sorted, int positiveCount)
    {
        int n = sorted.Length;
        double Q(double p) => sorted[Math.Clamp((int)Math.Round(p * (n - 1)), 0, n - 1)];
        return new(
            (decimal)sorted.Average(),
            (decimal)Q(0.05),
            (decimal)Q(0.25),
            (decimal)Q(0.50),
            (decimal)Q(0.75),
            (decimal)Q(0.95),
            (decimal)positiveCount / n * 100m);
    }

    private static AuditTradeRecord[] AssignClusters(IReadOnlyList<AuditTradeRecord> rawTrades)
    {
        var counts = new Dictionary<(DateTimeOffset DecisionUtc, string Side), int>();
        foreach (AuditTradeRecord t in rawTrades)
        {
            var key = (t.DecisionUtc, t.Side);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return rawTrades
            .Select(t =>
            {
                int sz = counts[(t.DecisionUtc, t.Side)];
                return t with { ClusterSize = sz, ClusterWeight = 1m / sz };
            })
            .OrderBy(static t => t.DecisionUtc)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();
    }

    private static ReplayTradeSummary ToSummary(AuditTradeRecord t) =>
        new(t.SignalId, t.Symbol, t.Side, t.DecisionUtc, t.EntryUtc, t.ExitUtc,
            t.GrossPercent, t.NetPercent, t.NetR, t.RiskPercent, t.State, t.ClusterSize, t.ClusterWeight);

    private static (string Label, DateTimeOffset StartUtc, DateTimeOffset EndUtc) MonthBounds(DateTimeOffset utc)
    {
        int y = utc.UtcDateTime.Year;
        int m = utc.UtcDateTime.Month;
        DateTimeOffset start = new(y, m, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset end = start.AddMonths(1);
        return (string.Create(CultureInfo.InvariantCulture, $"{y:D4}-{m:D2}"), start, end);
    }

    private sealed record BtcRegimePoint(string TrendLabel, string VolLabel);
}

public sealed record AuditTradeRecord(
    string SignalId,
    string StrategyId,
    string Symbol,
    string Side,
    DateTimeOffset DecisionUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? EntryPrice,
    decimal InitialStop,
    decimal? ExitPrice,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal? RiskPercent,
    decimal MfePercent,
    decimal MaePercent,
    string State,
    string Reason,
    bool BreakevenTriggered,
    int ClusterSize,
    decimal ClusterWeight);

public sealed record SymbolBarCoverage(
    string Symbol,
    int ActualBars,
    int ExpectedBarsInSpan,
    DateTimeOffset FirstOpenUtc,
    DateTimeOffset LastCloseUtc);

public sealed record BaselineReferenceSummary(
    string Variant,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record ExclusionAudit(
    string ExcludedLabel,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record TopTradeRemovalAudit(
    int RemovedCount,
    decimal RemovedSumR,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record CostSensitivityAudit(
    decimal CostMultiplier,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record FundingAudit(
    int TradesWithFunding,
    int TotalFundingEvents,
    decimal TotalFundingEffectPercent,
    decimal TotalFundingEffectR,
    PortfolioMetrics EqualWeightWithFunding,
    PortfolioMetrics ClusterNormalizedWithFunding);

public sealed record BootstrapDistribution(
    decimal MeanR,
    decimal P05R,
    decimal P25R,
    decimal P50R,
    decimal P75R,
    decimal P95R,
    decimal ProbPositivePercent);

public sealed record BootstrapAudit(
    int BlockCount7Day,
    int Resamples,
    int Seed,
    BootstrapDistribution EqualWeight,
    BootstrapDistribution ClusterNormalized);

public sealed record PerturbationPoint(
    string ParametersLabel,
    bool IsFrozenBaseline,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized);

public sealed record StrategyAuditResult(
    string StrategyId,
    string Family,
    string SemanticsNote,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized,
    PortfolioMetrics ExposureMatchedEqualWeight,
    decimal ExposureMatchUniformWeight,
    IReadOnlyList<SliceMetrics> ClusterBuckets,
    IReadOnlyList<PeriodSliceMetrics> EqualHalves,
    IReadOnlyList<PeriodSliceMetrics> CalendarHalfYears,
    IReadOnlyList<PeriodSliceMetrics> CalendarYears,
    IReadOnlyList<SliceMetrics> Quarters,
    IReadOnlyList<PeriodSliceMetrics> Months,
    IReadOnlyList<SliceMetrics> ByDirection,
    IReadOnlyList<SliceMetrics> BySymbol,
    IReadOnlyList<ExclusionAudit> LeaveOneSymbolOut,
    IReadOnlyList<ExclusionAudit> LeaveTwoSymbolsOut,
    IReadOnlyList<TopTradeRemovalAudit> TopTradeRemovals,
    IReadOnlyList<SliceMetrics> BtcRegimes,
    IReadOnlyList<CostSensitivityAudit> CostSensitivity,
    FundingAudit? Funding,
    BootstrapAudit Bootstrap,
    IReadOnlyList<PerturbationPoint> Perturbations,
    decimal WorstSingleTradeNetPercent,
    IReadOnlyList<AuditTradeRecord> Trades);

public sealed record CombinedPortfolioAudit(
    string PortfolioLabel,
    IReadOnlyList<string> StrategyIds,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics CrossStrategyClusterNormalized,
    PortfolioMetrics RiskBudgetNormalized,
    PortfolioMetrics? RiskBudgetNormalizedWithFunding,
    int MaxConcurrentPositions,
    decimal MaxConcurrentRiskUnits,
    int SameSymbolSameSideOverlaps,
    int SameSymbolOppositeConflicts,
    int MultiClusterEvents);

public sealed record StrategyValidationAuditReport(
    string AuditVersion,
    string DatasetLabel,
    bool IsUntouchedOos,
    string SampleClassificationNote,
    DateTimeOffset DataStartUtc,
    DateTimeOffset DataEndUtc,
    DateTimeOffset EqualHalfMidpointUtc,
    int SymbolCount,
    int TotalHourlyBars,
    int SpanHours,
    IReadOnlyList<SymbolBarCoverage> SymbolCoverage,
    CompressionHtfDiagnostics CompressionV2Diagnostics,
    CompressionHtfDiagnostics CompressionV4Diagnostics,
    bool FundingDataApplied,
    BaselineReferenceSummary BaselineAcceptedBreakoutV1,
    IReadOnlyList<StrategyAuditResult> Strategies,
    IReadOnlyList<CombinedPortfolioAudit> CombinedPortfolios,
    IReadOnlyList<string> MetricAnomalies);
