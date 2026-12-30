using System.Globalization;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Comprehensive, strictly causal deterministic research engine for Donchian
/// failed-breakout-reversal-candidate (1H) across OKX 36m, OKX Recent 1m (58d),
/// and Binance 36m cross-exchange data. Reuses ResearchDonchian, FourHourSignalEngine,
/// SignalNetHoldingEvaluator, and price-context-v4 HTF calculations.
/// </summary>
public static class FailedBreakoutDeepResearch
{
    public const string TargetVariant = "failed-breakout-reversal-candidate";
    public const string ResearchVersion = "fb-deep-research-v1";
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long DayMs = 86_400_000L;
    private const long SeventyTwoHoursMs = 72L * HourMs;
    private const int BootstrapSeed = 20261230;
    private const int BootstrapResamples = 2000;
    private const decimal RiskPerRFraction = 0.005m; // 0.5% per R for compounded equity curve

    public static readonly DateTimeOffset DiscoveryStart = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset ValidationStart = new(2025, 7, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset OosStart = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset RecentStart = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset RecentEnd = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);

    private static readonly decimal[] NaturalSlThresholds = [0m, 0.50m, 0.75m, 1.00m, 1.25m, 1.50m, 1.75m, 2.00m, 2.50m];
    private static readonly int[] CooldownHours = [0, 2, 4, 8, 12, 24];

    private static readonly PriceContextFeatureConfiguration HtfV4Policy = new(
        "1h", "4h",
        new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
        2, 2, 14, PriceContextAtrMode.Rma,
        PriceContextChannelCenterKind.Ema, 20, null,
        PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
        PriceContextMovingAverageKind.Ema, 2, null, null, null);

    public static string SplitOf(DateTimeOffset utc)
    {
        if (utc < ValidationStart) return "Discovery";
        if (utc < OosStart) return "Validation";
        if (utc < RecentStart) return "OOS";
        return "Recent";
    }

    public static CandleGeometry ComputeCandleGeometry(
        IReadOnlyList<ScreenerBar> hourly,
        int i,
        Direction side,
        decimal level,
        decimal oppositeLevel,
        decimal extreme,
        decimal entryPrice,
        decimal stopPrice,
        decimal targetPrice,
        decimal? barAtr,
        decimal? volumeRatio)
    {
        Bar b = hourly[i].Bar;
        decimal o = b.Open.Value, h = b.High.Value, l = b.Low.Value, c = b.Close.Value;
        bool buy = side == Direction.Long;
        decimal atr = barAtr is > 0m ? barAtr.Value : 0m;

        decimal upperWick = Math.Max(0m, h - Math.Max(o, c));
        decimal lowerWick = Math.Max(0m, Math.Min(o, c) - l);
        decimal dirWick = buy ? lowerWick : upperWick;
        decimal body = Math.Abs(c - o);
        decimal range = Math.Max(0m, h - l);

        // Strictly separate true candle wick vs channel penetration!
        decimal penetration = buy ? Math.Max(0m, level - extreme) : Math.Max(0m, extreme - level);
        decimal rejection = buy ? Math.Max(0m, c - level) : Math.Max(0m, level - c);
        decimal closeLoc = range > 0m ? (buy ? (c - l) / range : (h - c) / range) : 0.5m;

        decimal wickAtr = atr > 0m ? dirWick / atr : 0m;
        decimal wickToBody = body > 0m ? dirWick / body : (dirWick > 0m ? 10m : 0m);
        decimal wickToRange = range > 0m ? dirWick / range : 0m;
        decimal penAtr = atr > 0m ? penetration / atr : 0m;
        decimal rejAtr = atr > 0m ? rejection / atr : 0m;
        decimal bodyAtr = atr > 0m ? body / atr : 0m;
        decimal rangeAtr = atr > 0m ? range / atr : 0m;

        // Causal level touches & age in prior 55-bar Donchian window [i - Lookback, i - 1].
        int touches = 0;
        int ageBars = 0;
        decimal touchTol = atr > 0m ? 0.15m * atr : level * 0.002m;
        int winStart = Math.Max(0, i - ResearchDonchian.Lookback);
        int lastExtremeIdx = winStart;
        for (int k = winStart; k < i; k++)
        {
            Bar kb = hourly[k].Bar;
            decimal dist = buy ? Math.Abs(kb.Low.Value - level) : Math.Abs(kb.High.Value - level);
            if (dist <= touchTol) touches++;
            bool isLvlBar = buy ? kb.Low.Value <= level + 1e-12m : kb.High.Value >= level - 1e-12m;
            if (isLvlBar) lastExtremeIdx = k;
        }
        ageBars = Math.Max(1, i - lastExtremeIdx);

        // Approach speed (3-bar adverse move into signal bar) & prior impulse (12-bar move) in ATR.
        decimal approachAtr = 0m;
        if (i >= 3 && atr > 0m)
        {
            decimal move3 = buy ? hourly[i - 3].Bar.Close.Value - c : c - hourly[i - 3].Bar.Close.Value;
            approachAtr = move3 / atr;
        }
        decimal impulseAtr = 0m;
        if (i >= 12 && atr > 0m)
        {
            decimal move12 = buy ? hourly[i - 12].Bar.Close.Value - extreme : extreme - hourly[i - 12].Bar.Close.Value;
            impulseAtr = move12 / atr;
        }

        decimal mid = level + (oppositeLevel - level) / 2m;
        decimal midDistAtr = atr > 0m ? Math.Abs(mid - entryPrice) / atr : 0m;
        decimal risk = Math.Abs(entryPrice - stopPrice);
        decimal naturalRr = risk > 0m ? Math.Abs(targetPrice - entryPrice) / risk : 0m;

        return new(
            upperWick, lowerWick, dirWick, wickAtr, wickToBody, wickToRange,
            penAtr, rejAtr, closeLoc, bodyAtr, rangeAtr,
            volumeRatio ?? 0m, touches, ageBars, approachAtr, impulseAtr, midDistAtr, naturalRr);
    }

    public static DeepCostBreakdown ComputeExactCostBreakdown(
        Direction side,
        decimal entryPrice,
        decimal stopPrice,
        decimal refExitPrice,
        ResearchFillRole exitRole,
        decimal? causalAtr,
        ResearchSymbolFilters filters,
        decimal fundingPct)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        var costs = FourHourSignalEngine.GetCosts;
        decimal riskPct = entryPrice > 0m ? Math.Abs(entryPrice - stopPrice) / entryPrice * 100m : 0m;
        if (riskPct <= 0m)
            return new(0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        decimal halfSpreadRate = 0m, slippageRate = 0m;
        if (causalAtr is > 0m && costs.VariableExecutionRatesFor(exitRole, causalAtr.Value, refExitPrice) is { } rates)
        {
            halfSpreadRate = rates.HalfSpreadRate;
            slippageRate = rates.SlippageRate;
        }

        decimal adversePrice = refExitPrice * (halfSpreadRate + slippageRate);
        decimal unroundedExec = refExitPrice - Sign(adversePrice);
        if (unroundedExec <= 0m) unroundedExec = filters.TickSize;
        decimal execExit = filters.ConservativePrice(side, exitRole, unroundedExec);
        decimal roundingCostPrice = Sign(unroundedExec - execExit); // >= 0 adverse rounding

        decimal entryFeePrice = entryPrice * costs.FeeRateFor(ResearchFillRole.Entry);
        decimal exitFeePrice = execExit * costs.FeeRateFor(exitRole);

        decimal grossPct = Sign(refExitPrice - entryPrice) / entryPrice * 100m;
        decimal entryFeePct = entryFeePrice / entryPrice * 100m;
        decimal exitFeePct = exitFeePrice / entryPrice * 100m;
        decimal spreadPct = (refExitPrice * halfSpreadRate) / entryPrice * 100m;
        decimal slipPct = (refExitPrice * slippageRate) / entryPrice * 100m;
        decimal roundPct = roundingCostPrice / entryPrice * 100m;
        decimal netPct = (Sign(execExit - entryPrice) - entryFeePrice - exitFeePrice) / entryPrice * 100m;

        decimal grossR = grossPct / riskPct;
        decimal eFeeR = entryFeePct / riskPct;
        decimal xFeeR = exitFeePct / riskPct;
        decimal sprR = spreadPct / riskPct;
        decimal slpR = slipPct / riskPct;
        decimal rndR = roundPct / riskPct;
        decimal netNoFundR = netPct / riskPct;
        decimal fundR = fundingPct / riskPct;

        return new(grossPct, netPct, fundingPct,
            grossR, eFeeR, xFeeR, sprR, slpR, rndR, fundR,
            netNoFundR, netNoFundR + fundR);
    }

    public static DeepResearchReport RunFullStudy(
        DeepExchangeDataset okx36m,
        DeepExchangeDataset? okxRecent1m,
        DeepExchangeDataset? binance36m,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? aaveSecondBars,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(okx36m);

        // 1. Extract all causal raw failed-breakout signals + context for each dataset.
        var okxRaw = ExtractRawEvents(okx36m, cancellationToken);
        var okxRecentRaw = okxRecent1m is not null ? ExtractRawEvents(okxRecent1m, cancellationToken) : [];
        var binRaw = binance36m is not null ? ExtractRawEvents(binance36m, cancellationToken) : [];

        // 2. Section 2 re-audit on Recent 1m (exact comparison with live Nov–Dec 2026 window).
        var reaudit = okxRecent1m is not null
            ? RunSection2ReAudit(okxRecent1m, okxRecentRaw, cancellationToken)
            : new Section2ReAuditReport(0, 0, 0m, 0m, 0m, 0m, 0, 0, 0, 0, 0, 0, 0, [], [], []);

        // 3. Build baseline closed trade records per dataset (with fixed Ambiguous bar-close unblock!).
        var okxBaseTrades = RunBaselineSequential(okx36m, okxRaw, minSlAtr: 0m, cancellationToken);
        var binBaseTrades = binance36m is not null ? RunBaselineSequential(binance36m, binRaw, minSlAtr: 0m, cancellationToken) : [];
        var recBaseTrades = okxRecent1m is not null ? RunBaselineSequential(okxRecent1m, okxRecentRaw, minSlAtr: 0m, cancellationToken) : [];

        // 4. Section 4 — Natural Structural Stop Sweep across ALL datasets & splits.
        var naturalSweep = new List<NaturalSlSweepRow>();
        foreach (decimal thr in NaturalSlThresholds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (okxRecent1m is not null)
                AddSweepRows(naturalSweep, "OKX-Recent58d", "Recent", thr, RunBaselineSequential(okxRecent1m, okxRecentRaw, thr, cancellationToken));

            var okxT = RunBaselineSequential(okx36m, okxRaw, thr, cancellationToken);
            AddSweepRows(naturalSweep, "OKX-36m", "Full", thr, okxT);
            AddSweepRows(naturalSweep, "OKX-36m", "Discovery", thr, okxT.Where(t => t.Split == "Discovery").ToList());
            AddSweepRows(naturalSweep, "OKX-36m", "Validation", thr, okxT.Where(t => t.Split == "Validation").ToList());
            AddSweepRows(naturalSweep, "OKX-36m", "OOS", thr, okxT.Where(t => t.Split == "OOS").ToList());
            AddSweepRows(naturalSweep, "OKX-36m", "Recent", thr, okxT.Where(t => t.Split == "Recent").ToList());

            if (binance36m is not null)
            {
                var binT = RunBaselineSequential(binance36m, binRaw, thr, cancellationToken);
                AddSweepRows(naturalSweep, "Binance-36m", "Full", thr, binT);
                AddSweepRows(naturalSweep, "Binance-36m", "Discovery", thr, binT.Where(t => t.Split == "Discovery").ToList());
                AddSweepRows(naturalSweep, "Binance-36m", "Validation", thr, binT.Where(t => t.Split == "Validation").ToList());
                AddSweepRows(naturalSweep, "Binance-36m", "OOS", thr, binT.Where(t => t.Split == "OOS").ToList());
                AddSweepRows(naturalSweep, "Binance-36m", "Recent", thr, binT.Where(t => t.Split == "Recent").ToList());
            }
        }

        // 5. Section 5 — 15 Candle & Breakout Quality Factors (separate quartiles/buckets on OKX Discovery, Validation, OOS, Full).
        var factorRows = ComputeCandleFactorAnalysis(okxBaseTrades);

        // 6. Section 6 — Market Context (Long vs Short separately, 1H, 4H v4, 1D, BTC 4H/1D, vol, range pos, cluster size).
        var contextRows = ComputeMarketContextAnalysis(okxBaseTrades);

        // 7. Section 7 — Premature Entry & Sub-Hour 5m/15m/30m Confirmation (Recent 1m->5m/15m/30m + OKX OOS 15m/30m).
        var subHourRows = new List<SubHourEntryRow>();
        if (okxRecent1m is not null)
            subHourRows.AddRange(EvaluateSubHourEntries(okxRecent1m, okxRecentRaw, "OKX-Recent58d", has5m: true, cancellationToken));
        if (okx36m.SubBars15mBySymbol is { Count: > 0 })
        {
            var oosEvents = okxRaw.Where(e => e.Split == "OOS").ToList();
            subHourRows.AddRange(EvaluateSubHourEntries(okx36m, oosEvents, "OKX-OOS-7m", has5m: false, cancellationToken));
        }

        // 8. Section 8 — Repeat Signals & Stop Streaks / Cooldown Controls (OKX Full + OOS + Recent).
        var repeatRows = ComputeRepeatControls(okx36m, okxRaw, cancellationToken);

        // 9. Section 9 — Updated AAVEUSDT 2026-12-29 01:00Z & 03:00Z Control Analysis through 21:00Z+.
        var aaveControl = okxRecent1m is not null
            ? EvaluateAaveUpdatedControl(okxRecent1m, okxRecentRaw, aaveSecondBars)
            : [];

        // 10. Sections 10, 11, 12 — Priority Experiments A–K across all datasets + 4 causal risk models + walk-forward/LOSO/LTSO/Top-N/Cost-stress/Multiple-testing.
        var experiments = new List<ExperimentComparisonRow>();
        var equityCurves = new List<ExperimentEquityCurve>();
        var robustByExp = new Dictionary<string, ExperimentRobustness>(StringComparer.Ordinal);

        string[] expIds = ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K"];
        var baselineTradesOkx = okxBaseTrades;
        decimal baseAvgExposureOkx = ComputeAvgConcurrent(baselineTradesOkx);

        foreach (string expId in expIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (okxRecent1m is not null)
            {
                var trRec = RunPriorityExperiment(expId, okxRecent1m, okxRecentRaw, cancellationToken);
                experiments.Add(SummarizeExperiment(expId, "OKX-Recent58d", "Recent", trRec, null));
            }

            var trOkx = RunPriorityExperiment(expId, okx36m, okxRaw, cancellationToken);
            experiments.Add(SummarizeExperiment(expId, "OKX-36m", "Full", trOkx, baseAvgExposureOkx));
            experiments.Add(SummarizeExperiment(expId, "OKX-36m", "Discovery", trOkx.Where(t => t.Split == "Discovery").ToList(), null));
            experiments.Add(SummarizeExperiment(expId, "OKX-36m", "Validation", trOkx.Where(t => t.Split == "Validation").ToList(), null));
            experiments.Add(SummarizeExperiment(expId, "OKX-36m", "OOS", trOkx.Where(t => t.Split == "OOS").ToList(), null));
            experiments.Add(SummarizeExperiment(expId, "OKX-36m", "Recent", trOkx.Where(t => t.Split == "Recent").ToList(), null));

            equityCurves.Add(BuildEquityCurve(expId, "OKX-36m", trOkx));
            robustByExp[expId] = ComputeRobustness(expId, trOkx, expIds.Length + NaturalSlThresholds.Length);

            if (binance36m is not null)
            {
                var trBin = RunPriorityExperiment(expId, binance36m, binRaw, cancellationToken);
                experiments.Add(SummarizeExperiment(expId, "Binance-36m", "Full", trBin, null));
                experiments.Add(SummarizeExperiment(expId, "Binance-36m", "Discovery", trBin.Where(t => t.Split == "Discovery").ToList(), null));
                experiments.Add(SummarizeExperiment(expId, "Binance-36m", "Validation", trBin.Where(t => t.Split == "Validation").ToList(), null));
                experiments.Add(SummarizeExperiment(expId, "Binance-36m", "OOS", trBin.Where(t => t.Split == "OOS").ToList(), null));
                experiments.Add(SummarizeExperiment(expId, "Binance-36m", "Recent", trBin.Where(t => t.Split == "Recent").ToList(), null));
            }
        }

        // Data coverage report (actual listing / bar dates for OKX & Binance).
        var coverage = BuildCoverage(okx36m, okxRecent1m, binance36m);

        return new(
            ResearchVersion,
            DateTimeOffset.UtcNow,
            coverage,
            reaudit,
            naturalSweep,
            factorRows,
            contextRows,
            subHourRows,
            repeatRows,
            aaveControl,
            experiments,
            equityCurves,
            robustByExp);
    }

    internal static List<RawEventContext> ExtractRawEvents(DeepExchangeDataset ds, CancellationToken ct)
    {
        var events = new List<RawEventContext>();
        string[] symbols = ds.HourlyBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0) return events;

        // Precompute causal BTC 4H & 1D regime lookup (price-context-v4).
        Dictionary<DateTimeOffset, (string Trend4h, string Trend1d, string VolLabel)> btcCtx = [];
        if (ds.HourlyBySymbol.TryGetValue("BTCUSDT", out var btcHourly) && btcHourly.Count > 60)
            btcCtx = BuildBtcContextLookup(btcHourly);

        foreach (string symbol in symbols)
        {
            ct.ThrowIfCancellationRequested();
            var hourly = ds.HourlyBySymbol[symbol];
            if (hourly.Count <= ResearchDonchian.Lookback + 2) continue;
            var filters = FourHourSignalEngine.GetFilters(symbol);
            decimal tick = filters.TickSize;
            var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
            var volR = ComputeCausalVolumeRatio(hourly, 20);
            var ema1h = BuildEmaTrendLookup(hourly, 9, 21);
            var htf4h = BuildOwn4hV4Lookup(hourly);
            var daily1d = BuildOwn1dTrendLookup(hourly);
            var rangePos4h = BuildRangePos4hLookup(hourly, 20);
            var volLabel = BuildInstrumentVolLabel(hourly, atr);

            for (int i = ResearchDonchian.Lookback; i < hourly.Count; i++)
            {
                ScreenerBar bar = hourly[i];
                var cut = new CausalEventCursor(bar.ClosedValueAvailableAt, bar.StableSequence);
                var detected = ResearchDonchian.Detect(hourly, cut, i);
                if (detected.Status != DonchianResearchStatus.Ready || detected.Events.Count != 1) continue;
                var ev = detected.Events[0];
                if (ev.IsOutsideBar || ev.FailedBreakoutReversalSide is not { } side) continue;
                if (i + 1 >= hourly.Count) continue;

                bool buy = side == Direction.Long;
                decimal rawStop = ev.Extreme + (buy ? -tick : tick);
                decimal rawTarget = ev.Level + (ev.OppositeLevel - ev.Level) / 2m;
                if (rawStop <= 0m || rawTarget <= 0m) continue;

                decimal sl = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);
                decimal tp = filters.ConservativePrice(side, ResearchFillRole.Target, rawTarget);
                decimal entry = hourly[i + 1].Bar.Open.Value;
                if (entry <= 0m || sl <= 0m || (buy ? entry - sl : sl - entry) <= 0m
                    || tp <= 0m || (buy ? tp - entry : entry - tp) <= 0m)
                    continue;

                decimal? barAtr = atr[i];
                decimal slDistAtr = barAtr is > 0m ? Math.Abs(entry - sl) / barAtr.Value : 0m;
                var geom = ComputeCandleGeometry(hourly, i, side, ev.Level, ev.OppositeLevel, ev.Extreme,
                    entry, sl, tp, barAtr, volR[i]);

                string sigId = AcceptedBreakoutV2Replay.ComputeSignalId(symbol, "Donchian", TargetVariant, bar.CloseTime.Value, side);
                btcCtx.TryGetValue(bar.CloseTime.Value, out var btc);
                string t1h = ema1h[i];
                string t4h = htf4h[i];
                string t1d = daily1d[i];
                string align1h = Align(t1h, buy);
                string align4h = Align(t4h, buy);
                string align1d = Align(t1d, buy);
                string btc4h = btc.Trend4h ?? "Unknown";
                string btc1d = btc.Trend1d ?? "Unknown";
                string btcVol = btc.VolLabel ?? "Unknown";

                events.Add(new(
                    sigId, symbol, i, side, SplitOf(bar.CloseTime.Value),
                    bar.CloseTime.Value, hourly[i + 1].Bar.OpenTime.Value,
                    entry, sl, tp, ev.Level, ev.OppositeLevel, ev.Extreme,
                    barAtr ?? 0m, slDistAtr, geom,
                    align1h, align4h, align1d, t4h, btc4h, btc1d, btcVol, volLabel[i], rangePos4h[i],
                    filters, tick));
            }
        }

        // Compute causal cluster size at each exact DecisionUtc (known at bar close, NO future peek!).
        var clusterCounts = events
            .GroupBy(static e => (e.DecisionUtc, e.Side))
            .ToDictionary(static g => g.Key, static g => g.Count());
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            events[i] = e with { CausalClusterSize = clusterCounts[(e.DecisionUtc, e.Side)] };
        }

        return events.OrderBy(static e => e.DecisionUtc).ThenBy(static e => e.Symbol, StringComparer.Ordinal).ToList();
    }

    private static string Align(string regime, bool buy) => regime switch
    {
        "Bull" => buy ? "Aligned" : "Counter",
        "Bear" => buy ? "Counter" : "Aligned",
        "Neutral" or "Range" => "Neutral",
        _ => "Unknown"
    };

    internal static List<DeepTradeRecord> RunBaselineSequential(
        DeepExchangeDataset ds,
        List<RawEventContext> rawEvents,
        decimal minSlAtr,
        CancellationToken ct)
    {
        var outTrades = new List<DeepTradeRecord>();
        var occupied = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var atrCache = ds.HourlyBySymbol.ToDictionary(
            static kv => kv.Key,
            static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value),
            StringComparer.Ordinal);

        foreach (var e in rawEvents)
        {
            ct.ThrowIfCancellationRequested();
            if (occupied.TryGetValue(e.Symbol, out var until) && e.DecisionUtc <= until)
                continue;
            if (minSlAtr > 0m && e.SlDistAtr < minSlAtr)
                continue;

            var tr = SimulateOnHourlyOrMinutes(ds, atrCache[e.Symbol], e, e.EntryUtc, e.EntryPrice, e.InitialStop, e.InitialTarget, "baseline");
            outTrades.Add(tr);
            if (tr.State == "Closed" && tr.ExitUtc.HasValue)
                occupied[e.Symbol] = AlignHourClose(tr.ExitUtc.Value, tr.Reason);
            else if (tr.State == "Ambiguous" && tr.TerminalBarCloseUtc.HasValue)
                occupied[e.Symbol] = tr.TerminalBarCloseUtc.Value;
            else if (tr.State == "Active")
                occupied[e.Symbol] = DateTimeOffset.MaxValue;
        }
        return outTrades;
    }

    private static List<DeepTradeRecord> RunPriorityExperiment(
        string expId,
        DeepExchangeDataset ds,
        List<RawEventContext> rawEvents,
        CancellationToken ct)
    {
        var outTrades = new List<DeepTradeRecord>();
        var occupied = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lastDecisionBySym = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lastLevelBySym = new Dictionary<string, (decimal Level, Direction Side, DateTimeOffset At)>(StringComparer.Ordinal);
        var atrCache = ds.HourlyBySymbol.ToDictionary(
            static kv => kv.Key,
            static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value),
            StringComparer.Ordinal);

        // Pre-declared, non-optimized rule definitions A–K (Section 12).
        static bool QualityRejection(CandleGeometry g) =>
            g.WickToRangeRatio >= 0.45m && g.CloseLocation >= 0.55m && g.WickAtr >= 0.35m;
        static bool HtfContextOk(RawEventContext e) =>
            e.Align4h == "Aligned" && (e.Btc4h == "Unknown" || (e.Side == Direction.Long ? e.Btc4h != "Bear" : e.Btc4h != "Bull"));

        foreach (var e in rawEvents)
        {
            ct.ThrowIfCancellationRequested();
            if (occupied.TryGetValue(e.Symbol, out var until) && e.DecisionUtc <= until)
                continue;

            var hourly = ds.HourlyBySymbol[e.Symbol];
            var atr = atrCache[e.Symbol];
            DateTimeOffset entryUtc = e.EntryUtc;
            decimal entryPx = e.EntryPrice;
            decimal sl = e.InitialStop;
            decimal tp = e.InitialTarget;

            bool accept = expId switch
            {
                "A" => true,
                "B" => e.SlDistAtr >= 1.50m,
                "C" => QualityRejection(e.Geometry),
                "D" => true, // resolved via direction_shift entry below
                "E" => HtfContextOk(e),
                "F" => e.SlDistAtr >= 1.50m && QualityRejection(e.Geometry),
                "G" => e.SlDistAtr >= 1.50m, // + direction_shift below
                "H" => e.SlDistAtr >= 1.50m && HtfContextOk(e),
                "I" => QualityRejection(e.Geometry), // + direction_shift + repeat cooldown below
                "J" => true, // ext + 0.75 ATR scaled TP
                "K" => true, // ext + 1.00 ATR scaled TP
                _ => false
            };
            if (!accept) continue;

            // Variant I repeat control: cooldown 8H + skip same structural level within 24H.
            if (expId == "I")
            {
                if (lastDecisionBySym.TryGetValue(e.Symbol, out var prevDec) && e.DecisionUtc - prevDec < TimeSpan.FromHours(8))
                    continue;
                if (lastLevelBySym.TryGetValue(e.Symbol, out var prevLvl)
                    && prevLvl.Side == e.Side
                    && e.DecisionUtc - prevLvl.At <= TimeSpan.FromHours(24)
                    && Math.Abs(e.BreakoutLevel - prevLvl.Level) <= 0.35m * e.BarAtr)
                    continue;
            }

            // Entry confirmation rule for D, G, I: causal 1H direction shift.
            if (expId is "D" or "G" or "I")
            {
                var shifted = Resolve1hDirectionShift(e, hourly);
                if (shifted is null) continue;
                entryUtc = shifted.Value.EntryUtc;
                entryPx = shifted.Value.EntryPrice;
                if (occupied.TryGetValue(e.Symbol, out until) && entryUtc <= until) continue;
                bool buy = e.Side == Direction.Long;
                if ((buy ? entryPx - sl : sl - entryPx) <= 0m || (buy ? tp - entryPx : entryPx - tp) <= 0m) continue;
            }

            // Structural buffered SL + scaled TP for J (0.75 ATR) and K (1.00 ATR).
            if (expId is "J" or "K")
            {
                decimal bufAtr = expId == "J" ? 0.75m : 1.00m;
                bool buy = e.Side == Direction.Long;
                decimal sgn = buy ? 1m : -1m;
                decimal origRisk = Math.Abs(e.EntryPrice - e.InitialStop);
                decimal origRr = origRisk > 0m ? Math.Abs(e.InitialTarget - e.EntryPrice) / origRisk : 0m;
                decimal rawSl = e.BreakoutExtreme - sgn * bufAtr * e.BarAtr;
                if (rawSl <= 0m) continue;
                sl = e.Filters.ConservativePrice(e.Side, ResearchFillRole.Stop, rawSl);
                decimal newRisk = Math.Abs(entryPx - sl);
                if (sl <= 0m || newRisk <= 0m || sgn * (entryPx - sl) <= 0m) continue;
                decimal rawTp = entryPx + sgn * (origRr * newRisk);
                if (rawTp <= 0m) continue;
                tp = e.Filters.ConservativePrice(e.Side, ResearchFillRole.Target, rawTp);
                if (tp <= 0m || sgn * (tp - entryPx) <= 0m) continue;
            }

            var tr = SimulateOnHourlyOrMinutes(ds, atr, e, entryUtc, entryPx, sl, tp, expId);
            outTrades.Add(tr);
            lastDecisionBySym[e.Symbol] = e.DecisionUtc;
            lastLevelBySym[e.Symbol] = (e.BreakoutLevel, e.Side, e.DecisionUtc);

            if (tr.State == "Closed" && tr.ExitUtc.HasValue)
                occupied[e.Symbol] = AlignHourClose(tr.ExitUtc.Value, tr.Reason);
            else if (tr.State == "Ambiguous" && tr.TerminalBarCloseUtc.HasValue)
                occupied[e.Symbol] = tr.TerminalBarCloseUtc.Value;
            else if (tr.State == "Active")
                occupied[e.Symbol] = DateTimeOffset.MaxValue;
        }

        return outTrades;
    }

    private static (DateTimeOffset EntryUtc, decimal EntryPrice)? Resolve1hDirectionShift(
        RawEventContext e, IReadOnlyList<ScreenerBar> hourly)
    {
        int i = e.SignalBarIndex;
        bool buy = e.Side == Direction.Long;
        for (int k = i + 1; k <= Math.Min(i + 4, hourly.Count - 2); k++)
        {
            Bar bk = hourly[k].Bar;
            Bar prev = hourly[k - 1].Bar;
            if (buy ? bk.Low.Value < e.BreakoutExtreme : bk.High.Value > e.BreakoutExtreme) return null;
            bool shifted = buy
                ? bk.Close.Value > prev.High.Value && bk.Close.Value > bk.Open.Value
                : bk.Close.Value < prev.Low.Value && bk.Close.Value < bk.Open.Value;
            if (shifted)
                return (hourly[k + 1].Bar.OpenTime.Value, hourly[k + 1].Bar.Open.Value);
        }
        return null;
    }

    internal static DeepTradeRecord SimulateOnHourlyOrMinutes(
        DeepExchangeDataset ds,
        decimal?[] atr,
        RawEventContext e,
        DateTimeOffset entryUtc,
        decimal entry,
        decimal sl,
        decimal tp,
        string variant)
    {
        bool buy = e.Side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        decimal riskPct = entry > 0m ? Math.Abs(entry - sl) / entry * 100m : 0m;
        var hourly = ds.HourlyBySymbol[e.Symbol];
        var funding = ds.FundingBySymbol.GetValueOrDefault(e.Symbol) ?? [];
        long entryMs = entryUtc.ToUnixTimeMilliseconds();
        long maxExitMs = entryMs + PrizrakComparison.MaximumHours * HourMs;

        // Prefer 1m real candles when available for this symbol/window.
        if (ds.MinuteBarsBySymbol is not null && ds.MinuteBarsBySymbol.TryGetValue(e.Symbol, out var mins) && mins.Length > 0)
        {
            int sIdx = LowerBound(mins, entryMs);
            if (sIdx < mins.Length && mins[sIdx].OpenMs <= entryMs + MinuteMs)
            {
                for (int k = sIdx; k < mins.Length; k++)
                {
                    DeepBar m = mins[k];
                    if (m.OpenMs >= maxExitMs)
                    {
                        decimal fPct = ComputeFundingPct(funding, entryMs, m.OpenMs, buy);
                        var cb = ComputeExactCostBreakdown(e.Side, entry, sl, m.Open, ResearchFillRole.Stop, e.BarAtr, e.Filters, fPct);
                        return MakeRecord(e, variant, entryUtc, DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs),
                            entry, sl, tp, m.Open, riskPct, cb, "Closed", "declared-time-exit-next-open", null);
                    }
                    bool hitSl = Sign((buy ? m.Low : m.High) - sl) <= 0m;
                    bool hitTp = Sign((buy ? m.High : m.Low) - tp) >= 0m;
                    if (hitSl && hitTp)
                    {
                        long hourCloseMs = ((m.OpenMs / HourMs) + 1) * HourMs;
                        return MakeRecord(e, variant, entryUtc, null, entry, sl, tp, null, riskPct,
                            default, "Ambiguous", "same-bar-stop-and-target", DateTimeOffset.FromUnixTimeMilliseconds(hourCloseMs));
                    }
                    if (hitSl)
                    {
                        decimal fPct = ComputeFundingPct(funding, entryMs, m.OpenMs, buy);
                        var cb = ComputeExactCostBreakdown(e.Side, entry, sl, sl, ResearchFillRole.Stop, e.BarAtr, e.Filters, fPct);
                        return MakeRecord(e, variant, entryUtc, DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs),
                            entry, sl, tp, sl, riskPct, cb, "Closed", "intrabar-stop", null);
                    }
                    if (hitTp)
                    {
                        decimal fPct = ComputeFundingPct(funding, entryMs, m.OpenMs, buy);
                        var cb = ComputeExactCostBreakdown(e.Side, entry, sl, tp, ResearchFillRole.Target, e.BarAtr, e.Filters, fPct);
                        return MakeRecord(e, variant, entryUtc, DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs),
                            entry, sl, tp, tp, riskPct, cb, "Closed", "fixed-target-intrabar", null);
                    }
                }
                return MakeRecord(e, variant, entryUtc, null, entry, sl, tp, null, riskPct, default, "Active", "open", null);
            }
        }

        // Fallback: exact 1H simulation matching UnifiedVariantModelEngine (with Ambiguous bar-close unblock!).
        int first = FindHourIndexByOpen(hourly, entryUtc);
        if (first < 0)
            return MakeRecord(e, variant, entryUtc, null, entry, sl, tp, null, riskPct, default, "Active", "open", null);

        for (int i = first; i < hourly.Count; i++)
        {
            Bar b = hourly[i].Bar;
            decimal? causalAtr = i > 0 ? atr[i - 1] : e.BarAtr;
            if (Sign(b.Open.Value - sl) <= 0m)
            {
                decimal fPct = ComputeFundingPct(funding, entryMs, b.OpenTime.Value.ToUnixTimeMilliseconds(), buy);
                var cb = ComputeExactCostBreakdown(e.Side, entry, sl, b.Open.Value, ResearchFillRole.Stop, causalAtr, e.Filters, fPct);
                return MakeRecord(e, variant, entryUtc, b.OpenTime.Value, entry, sl, tp, b.Open.Value, riskPct, cb, "Closed", "gap-through-stop-open-reference", null);
            }
            if (Sign(b.Open.Value - tp) >= 0m)
            {
                decimal fPct = ComputeFundingPct(funding, entryMs, b.OpenTime.Value.ToUnixTimeMilliseconds(), buy);
                var cb = ComputeExactCostBreakdown(e.Side, entry, sl, tp, ResearchFillRole.Target, causalAtr, e.Filters, fPct);
                return MakeRecord(e, variant, entryUtc, b.OpenTime.Value, entry, sl, tp, tp, riskPct, cb, "Closed", "target-open-conservative-reference", null);
            }
            bool hitSl = Sign((buy ? b.Low.Value : b.High.Value) - sl) <= 0m;
            bool hitTp = Sign((buy ? b.High.Value : b.Low.Value) - tp) >= 0m;
            if (hitSl && hitTp)
            {
                return MakeRecord(e, variant, entryUtc, null, entry, sl, tp, null, riskPct, default, "Ambiguous", "same-bar-stop-and-target", b.CloseTime.Value);
            }
            if (hitSl)
            {
                decimal fPct = ComputeFundingPct(funding, entryMs, b.CloseTime.Value.ToUnixTimeMilliseconds(), buy);
                var cb = ComputeExactCostBreakdown(e.Side, entry, sl, sl, ResearchFillRole.Stop, causalAtr, e.Filters, fPct);
                return MakeRecord(e, variant, entryUtc, b.CloseTime.Value, entry, sl, tp, sl, riskPct, cb, "Closed", "intrabar-stop", null);
            }
            if (hitTp)
            {
                decimal fPct = ComputeFundingPct(funding, entryMs, b.CloseTime.Value.ToUnixTimeMilliseconds(), buy);
                var cb = ComputeExactCostBreakdown(e.Side, entry, sl, tp, ResearchFillRole.Target, causalAtr, e.Filters, fPct);
                return MakeRecord(e, variant, entryUtc, b.CloseTime.Value, entry, sl, tp, tp, riskPct, cb, "Closed", "fixed-target-intrabar", null);
            }
            int elapsed = i + 1 - first;
            if (elapsed >= PrizrakComparison.MaximumHours && i + 1 < hourly.Count)
            {
                var nb = hourly[i + 1].Bar;
                decimal fPct = ComputeFundingPct(funding, entryMs, nb.OpenTime.Value.ToUnixTimeMilliseconds(), buy);
                var cb = ComputeExactCostBreakdown(e.Side, entry, sl, nb.Open.Value, ResearchFillRole.Stop, atr[i], e.Filters, fPct);
                return MakeRecord(e, variant, entryUtc, nb.OpenTime.Value, entry, sl, tp, nb.Open.Value, riskPct, cb, "Closed", "declared-time-exit-next-open", null);
            }
        }
        return MakeRecord(e, variant, entryUtc, null, entry, sl, tp, null, riskPct, default, "Active", "open", null);
    }

    private static DeepTradeRecord MakeRecord(
        RawEventContext e, string variant, DateTimeOffset entryUtc, DateTimeOffset? exitUtc,
        decimal entry, decimal sl, decimal tp, decimal? exitRef, decimal riskPct,
        DeepCostBreakdown costs, string state, string reason, DateTimeOffset? terminalCloseUtc)
    {
        decimal dur = exitUtc.HasValue ? (decimal)(exitUtc.Value - entryUtc).TotalHours : 0m;
        return new(
            e.SignalId, e.Symbol, e.Side.ToString(), e.Split, variant,
            e.DecisionUtc, entryUtc, exitUtc, entry, sl, tp, exitRef, riskPct, e.SlDistAtr,
            costs, state, reason, dur, terminalCloseUtc,
            e.CausalClusterSize, e.Geometry, e.Align1h, e.Align4h, e.Align1d,
            e.Trend4h, e.Btc4h, e.Btc1d, e.BtcVol, e.OwnVolLabel, e.RangePos4h);
    }

    private static Section2ReAuditReport RunSection2ReAudit(
        DeepExchangeDataset recent,
        List<RawEventContext> rawEvents,
        CancellationToken ct)
    {
        // Reproduce exact historical 1H baseline (with original Ambiguous lock) for 1:1 diff vs 1m simulation.
        var occupied1h = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var atrMap = recent.HourlyBySymbol.ToDictionary(static kv => kv.Key, static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value), StringComparer.Ordinal);
        var hourlyOnlyDs = recent with { MinuteBarsBySymbol = null };
        var trades1h = new List<DeepTradeRecord>();
        var trades1m = new List<DeepTradeRecord>();

        foreach (var e in rawEvents)
        {
            ct.ThrowIfCancellationRequested();
            if (occupied1h.TryGetValue(e.Symbol, out var until) && e.DecisionUtc <= until) continue;
            var t1h = SimulateOnHourlyOrMinutes(hourlyOnlyDs, atrMap[e.Symbol], e, e.EntryUtc, e.EntryPrice, e.InitialStop, e.InitialTarget, "1h-hist");
            var t1m = SimulateOnHourlyOrMinutes(recent, atrMap[e.Symbol], e, e.EntryUtc, e.EntryPrice, e.InitialStop, e.InitialTarget, "1m-sim");
            trades1h.Add(t1h);
            trades1m.Add(t1m);
            if (t1h.State == "Closed" && t1h.ExitUtc.HasValue) occupied1h[e.Symbol] = t1h.ExitUtc.Value;
            else if (t1h.State is "Active" or "Ambiguous") occupied1h[e.Symbol] = DateTimeOffset.MaxValue;
        }

        var c1h = trades1h.Where(static t => t.State == "Closed").ToArray();
        var c1m = trades1m.Where(static t => t.State == "Closed").ToArray();
        decimal sum1h = c1h.Sum(static t => t.Costs.NetRNoFunding);
        decimal sum1m = c1m.Sum(static t => t.Costs.NetRNoFunding);

        // Cost breakdown summed cleanly on 1m closed trades (zero double-counting!).
        decimal grossR = c1m.Sum(static t => t.Costs.GrossR);
        decimal eFeeR = c1m.Sum(static t => t.Costs.EntryFeeR);
        decimal xFeeR = c1m.Sum(static t => t.Costs.ExitFeeR);
        decimal sprR = c1m.Sum(static t => t.Costs.HalfSpreadR);
        decimal slpR = c1m.Sum(static t => t.Costs.SlippageR);
        decimal rndR = c1m.Sum(static t => t.Costs.RoundingR);
        decimal fundR = c1m.Sum(static t => t.Costs.FundingR);

        // Exact separation of FromEntry vs FromStop 72h & MaxBeyondSl (before entry return / strictly before first TP / full 72h).
        int stopped72FromStop = 0, retEntryStop = 0, tpFromStop = 0;
        int stopped72FromEntry = 0, tpFromEntry = 0;
        int savedBy3xBeforeTp = 0, needGt3xBeforeTp = 0;
        var diffNotes = new List<ReconciliationDiffRow>();
        var byId1m = trades1m.ToDictionary(static t => t.SignalId, StringComparer.Ordinal);
        foreach (var t1h in trades1h)
        {
            if (byId1m.TryGetValue(t1h.SignalId, out var t1m) && Math.Abs(t1h.Costs.NetRNoFunding - t1m.Costs.NetRNoFunding) > 0.001m)
                diffNotes.Add(new(t1h.Symbol, t1h.DecisionUtc, t1h.State, t1h.Reason, t1h.Costs.NetRNoFunding, t1m.State, t1m.Reason, t1m.Costs.NetRNoFunding, t1m.Costs.NetRNoFunding - t1h.Costs.NetRNoFunding));
        }

        foreach (var t in c1m.Where(static x => x.Reason == "intrabar-stop" && x.ExitUtc.HasValue))
        {
            if (recent.MinuteBarsBySymbol is null || !recent.MinuteBarsBySymbol.TryGetValue(t.Symbol, out var mins) || mins.Length == 0) continue;
            bool buy = t.Side == "Long";
            decimal Sign(decimal v) => buy ? v : -v;
            long eMs = t.EntryUtc.ToUnixTimeMilliseconds();
            long slMs = t.ExitUtc!.Value.ToUnixTimeMilliseconds();
            long lastEnd = mins[^1].OpenMs + MinuteMs;
            int idx = LowerBound(mins, eMs);

            decimal maxAdvBeforeTp = 0m;
            bool sawTpEntry72 = false, sawTpStop72 = false, sawEntryStop72 = false;
            for (int k = idx; k < mins.Length; k++)
            {
                var m = mins[k];
                decimal adv = buy ? m.Low : m.High;
                decimal fav = buy ? m.High : m.Low;
                decimal advPct = Sign(adv - t.EntryPrice) / t.EntryPrice * 100m;
                bool hitTp = Sign(fav - t.TargetPrice) >= 0m;
                if (!sawTpEntry72 && !sawTpStop72 && advPct < maxAdvBeforeTp) maxAdvBeforeTp = advPct;
                if (m.OpenMs > slMs && m.OpenMs < slMs + SeventyTwoHoursMs && Sign(fav - t.EntryPrice) >= 0m)
                    sawEntryStop72 = true;
                if (hitTp)
                {
                    if (m.OpenMs < eMs + SeventyTwoHoursMs) sawTpEntry72 = true;
                    if (m.OpenMs > slMs && m.OpenMs < slMs + SeventyTwoHoursMs) sawTpStop72 = true;
                    break;
                }
                if (m.OpenMs >= slMs + SeventyTwoHoursMs && m.OpenMs >= eMs + SeventyTwoHoursMs) break;
            }
            if (lastEnd >= slMs + SeventyTwoHoursMs)
            {
                stopped72FromStop++;
                if (sawEntryStop72) retEntryStop++;
                if (sawTpStop72)
                {
                    tpFromStop++;
                    decimal minSlR = t.RiskPct > 0m ? Math.Abs(maxAdvBeforeTp) / t.RiskPct : 0m;
                    if (minSlR <= 3.0m) savedBy3xBeforeTp++; else needGt3xBeforeTp++;
                }
            }
            if (lastEnd >= eMs + SeventyTwoHoursMs)
            {
                stopped72FromEntry++;
                if (sawTpEntry72) tpFromEntry++;
            }
        }

        // Funding completeness across all 20 symbols.
        var fundCov = recent.FundingBySymbol.OrderBy(static kv => kv.Key, StringComparer.Ordinal).Select(kv =>
        {
            var arr = kv.Value;
            DateTimeOffset? fMin = arr.Length > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(arr[0].TimeMs) : null;
            DateTimeOffset? fMax = arr.Length > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(arr[^1].TimeMs) : null;
            return new FundingCoverageRow(kv.Key, arr.Length, fMin, fMax);
        }).ToList();

        var costRows = new List<CostBreakdownRow>
        {
            new("GrossR", grossR),
            new("EntryFeeR", -eFeeR),
            new("ExitFeeR", -xFeeR),
            new("HalfSpreadR", -sprR),
            new("SlippageR", -slpR),
            new("RoundingR", -rndR),
            new("NetR_NoFunding", sum1m),
            new("FundingR", fundR),
            new("NetR_WithFunding", sum1m + fundR)
        };

        return new(
            c1h.Length, c1m.Length, sum1h, sum1m, sum1m - sum1h,
            grossR, stopped72FromStop, retEntryStop, tpFromStop,
            stopped72FromEntry, tpFromEntry, savedBy3xBeforeTp, needGt3xBeforeTp,
            costRows, diffNotes, fundCov);
    }

    private static void AddSweepRows(
        List<NaturalSlSweepRow> rows, string dataset, string split, decimal thr, List<DeepTradeRecord> trades)
    {
        var m = ComputePortfolioMetrics(trades, null);
        decimal months = ComputeSpanMonths(trades);
        var boot = BlockBootstrap(trades, BootstrapResamples);
        rows.Add(new(
            dataset, split, thr, m.Closed, months > 0m ? m.Closed / months : 0m,
            m.WinRatePct, m.GrossR, m.CostDragR, m.FundingR, m.EqNetR, m.EqNetRWithFunding,
            m.EqProfitFactor, m.EqExpectancyR, m.EqMaxDdR, m.MaxLossStreak, m.EqCompoundedPct,
            m.AvgDurationHours, m.MaxConcurrent, m.CnNetR, m.CnProfitFactor, m.Capped4rNetR,
            boot.P05R, boot.P50R, boot.P95R, boot.ProbPosPct));
    }

    private static List<FactorBucketRow> ComputeCandleFactorAnalysis(List<DeepTradeRecord> trades)
    {
        var closed = trades.Where(static t => t.State == "Closed").ToArray();
        var rows = new List<FactorBucketRow>();
        void Bucket(string factor, Func<DeepTradeRecord, string> keyFn)
        {
            foreach (string split in new[] { "Full", "Discovery", "Validation", "OOS" })
            {
                var sub = split == "Full" ? closed : closed.Where(t => t.Split == split).ToArray();
                foreach (var g in sub.GroupBy(keyFn).OrderBy(static x => x.Key, StringComparer.Ordinal))
                {
                    var m = ComputePortfolioMetrics(g.ToList(), null);
                    rows.Add(new(factor, split, g.Key, m.Closed, m.WinRatePct, m.EqNetR, m.EqExpectancyR, m.EqProfitFactor));
                }
            }
        }

        Bucket("WickATR", static t => t.Geometry.WickAtr < 0.25m ? "1:<0.25" : t.Geometry.WickAtr < 0.50m ? "2:0.25-0.50" : t.Geometry.WickAtr < 1.00m ? "3:0.50-1.00" : "4:>=1.00");
        Bucket("WickToBodyRatio", static t => t.Geometry.WickToBodyRatio < 0.5m ? "1:<0.5" : t.Geometry.WickToBodyRatio < 1.0m ? "2:0.5-1.0" : t.Geometry.WickToBodyRatio < 2.0m ? "3:1.0-2.0" : "4:>=2.0");
        Bucket("WickToRangeRatio", static t => t.Geometry.WickToRangeRatio < 0.25m ? "1:<0.25" : t.Geometry.WickToRangeRatio < 0.45m ? "2:0.25-0.45" : t.Geometry.WickToRangeRatio < 0.65m ? "3:0.45-0.65" : "4:>=0.65");
        Bucket("BreakoutPenetrationATR", static t => t.Geometry.BreakoutPenetrationAtr < 0.15m ? "1:<0.15" : t.Geometry.BreakoutPenetrationAtr < 0.35m ? "2:0.15-0.35" : t.Geometry.BreakoutPenetrationAtr < 0.70m ? "3:0.35-0.70" : "4:>=0.70");
        Bucket("RejectionDistanceATR", static t => t.Geometry.RejectionDistanceAtr < 0.15m ? "1:<0.15" : t.Geometry.RejectionDistanceAtr < 0.35m ? "2:0.15-0.35" : t.Geometry.RejectionDistanceAtr < 0.70m ? "3:0.35-0.70" : "4:>=0.70");
        Bucket("CloseLocation", static t => t.Geometry.CloseLocation < 0.35m ? "1:<0.35" : t.Geometry.CloseLocation < 0.55m ? "2:0.35-0.55" : t.Geometry.CloseLocation < 0.75m ? "3:0.55-0.75" : "4:>=0.75");
        Bucket("BodyATR", static t => t.Geometry.BodyAtr < 0.35m ? "1:<0.35" : t.Geometry.BodyAtr < 0.75m ? "2:0.35-0.75" : t.Geometry.BodyAtr < 1.25m ? "3:0.75-1.25" : "4:>=1.25");
        Bucket("CandleRangeATR", static t => t.Geometry.CandleRangeAtr < 1.0m ? "1:<1.0" : t.Geometry.CandleRangeAtr < 1.5m ? "2:1.0-1.5" : t.Geometry.CandleRangeAtr < 2.5m ? "3:1.5-2.5" : "4:>=2.5");
        Bucket("VolumeRatio", static t => t.Geometry.VolumeRatio < 1.0m ? "1:<1.0" : t.Geometry.VolumeRatio < 1.5m ? "2:1.0-1.5" : t.Geometry.VolumeRatio < 2.5m ? "3:1.5-2.5" : "4:>=2.5");
        Bucket("PriorLevelTouches", static t => t.Geometry.PriorLevelTouches <= 1 ? "1:1" : t.Geometry.PriorLevelTouches <= 3 ? "2:2-3" : "3:4+");
        Bucket("LevelAgeBars", static t => t.Geometry.LevelAgeBars < 10 ? "1:<10" : t.Geometry.LevelAgeBars < 25 ? "2:10-24" : t.Geometry.LevelAgeBars < 40 ? "3:25-39" : "4:40+");
        Bucket("ApproachSpeedATR", static t => t.Geometry.ApproachSpeedAtr < 0.5m ? "1:<0.5" : t.Geometry.ApproachSpeedAtr < 1.5m ? "2:0.5-1.5" : t.Geometry.ApproachSpeedAtr < 3.0m ? "3:1.5-3.0" : "4:>=3.0");
        Bucket("PriorImpulseATR", static t => t.Geometry.PriorImpulseAtr < 2.0m ? "1:<2.0" : t.Geometry.PriorImpulseAtr < 4.0m ? "2:2.0-4.0" : t.Geometry.PriorImpulseAtr < 6.0m ? "3:4.0-6.0" : "4:>=6.0");
        Bucket("MidChannelDistATR", static t => t.Geometry.MidChannelDistAtr < 2.5m ? "1:<2.5" : t.Geometry.MidChannelDistAtr < 4.0m ? "2:2.5-4.0" : t.Geometry.MidChannelDistAtr < 6.0m ? "3:4.0-6.0" : "4:>=6.0");
        Bucket("NaturalPlannedRR", static t => t.Geometry.NaturalPlannedRR < 2.5m ? "1:<2.5" : t.Geometry.NaturalPlannedRR < 4.0m ? "2:2.5-4.0" : t.Geometry.NaturalPlannedRR < 7.0m ? "3:4.0-7.0" : "4:>=7.0");
        return rows;
    }

    private static List<ContextBreakdownRow> ComputeMarketContextAnalysis(List<DeepTradeRecord> trades)
    {
        var closed = trades.Where(static t => t.State == "Closed").ToArray();
        var rows = new List<ContextBreakdownRow>();
        void Add(string dim, Func<DeepTradeRecord, string> fn)
        {
            foreach (string side in new[] { "ALL", "Long", "Short" })
            {
                var sub = side == "ALL" ? closed : closed.Where(t => t.Side == side).ToArray();
                foreach (var g in sub.GroupBy(fn).OrderBy(static x => x.Key, StringComparer.Ordinal))
                {
                    var m = ComputePortfolioMetrics(g.ToList(), null);
                    rows.Add(new(dim, side, g.Key, m.Closed, m.WinRatePct, m.EqNetR, m.EqExpectancyR, m.EqProfitFactor, m.CnNetR));
                }
            }
        }
        Add("Trend1H", static t => t.Align1h);
        Add("Trend4H_v4", static t => t.Align4h);
        Add("Trend1D", static t => t.Align1d);
        Add("Btc4H", static t => t.Btc4h);
        Add("Btc1D", static t => t.Btc1d);
        Add("BtcVol", static t => t.BtcVol);
        Add("OwnVol", static t => t.OwnVolLabel);
        Add("RangePos4H", static t => t.RangePos4h);
        Add("ClusterSize", static t => t.CausalClusterSize == 1 ? "1:Solo" : t.CausalClusterSize <= 3 ? "2:2-3" : "3:4+");
        Add("SlDistAtr", static t => t.SlDistAtr < 0.5m ? "1:<0.5" : t.SlDistAtr < 1.0m ? "2:0.5-1.0" : t.SlDistAtr < 1.5m ? "3:1.0-1.5" : "4:>=1.5");
        return rows;
    }

    private static List<SubHourEntryRow> EvaluateSubHourEntries(
        DeepExchangeDataset ds,
        List<RawEventContext> events,
        string datasetLabel,
        bool has5m,
        CancellationToken ct)
    {
        var results = new List<SubHourEntryRow>();
        var modes = has5m
            ? new[] { "1h_current", "1h_confirm1", "1h_confirm2", "1h_retest", "1h_dir_shift", "5m_micro_bos", "15m_micro_bos", "30m_micro_bos", "15m_reclaim", "30m_reclaim" }
            : new[] { "1h_current", "1h_confirm1", "1h_confirm2", "1h_retest", "1h_dir_shift", "15m_micro_bos", "30m_micro_bos", "15m_reclaim", "30m_reclaim" };

        var atrMap = ds.HourlyBySymbol.ToDictionary(static kv => kv.Key, static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value), StringComparer.Ordinal);
        var baseMap = new Dictionary<string, DeepTradeRecord>(StringComparer.Ordinal);
        foreach (var e in events)
            baseMap[e.SignalId] = SimulateOnHourlyOrMinutes(ds, atrMap[e.Symbol], e, e.EntryUtc, e.EntryPrice, e.InitialStop, e.InitialTarget, "1h_current");

        // Pre-aggregate sub-bars once per symbol for speed & determinism.
        var agg5 = new Dictionary<string, DeepBar[]>(StringComparer.Ordinal);
        var agg15 = new Dictionary<string, DeepBar[]>(StringComparer.Ordinal);
        var agg30 = new Dictionary<string, DeepBar[]>(StringComparer.Ordinal);
        foreach (string sym in ds.HourlyBySymbol.Keys)
        {
            if (ds.MinuteBarsBySymbol is not null && ds.MinuteBarsBySymbol.TryGetValue(sym, out var mins) && mins.Length > 0)
            {
                if (has5m) agg5[sym] = AggregateBars(mins, 5 * MinuteMs);
                agg15[sym] = AggregateBars(mins, 15 * MinuteMs);
                agg30[sym] = AggregateBars(mins, 30 * MinuteMs);
            }
            else if (ds.SubBars15mBySymbol is not null && ds.SubBars15mBySymbol.TryGetValue(sym, out var s15) && s15.Length > 0)
            {
                agg15[sym] = s15;
                agg30[sym] = AggregateBars(s15, 30 * MinuteMs);
            }
        }

        foreach (string mode in modes)
        {
            ct.ThrowIfCancellationRequested();
            var trades = new List<DeepTradeRecord>();
            var occupiedBySym = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var seenEntryBySym = new Dictionary<string, HashSet<DateTimeOffset>>(StringComparer.Ordinal);
            int skipped = 0, skippedWin = 0;
            decimal sumLagMin = 0m, sumShiftPct = 0m, sumSlDeltaPct = 0m, sumRrDelta = 0m;
            int filled = 0;

            foreach (var e in events)
            {
                // Strict sequential per-symbol occupancy prevents overlapping & duplicate entries (e.g. AAVE 04:30Z 97.07)!
                if (occupiedBySym.TryGetValue(e.Symbol, out var occUntil) && e.DecisionUtc <= occUntil)
                    continue;

                var hourly = ds.HourlyBySymbol[e.Symbol];
                (DateTimeOffset EntryUtc, decimal EntryPx, decimal StopPx)? resolved = mode switch
                {
                    "1h_current" => (e.EntryUtc, e.EntryPrice, e.InitialStop),
                    "1h_confirm1" => Resolve1hConfirm(e, hourly, 1),
                    "1h_confirm2" => Resolve1hConfirm(e, hourly, 2),
                    "1h_retest" => Resolve1hRetest(e, hourly),
                    "1h_dir_shift" => Resolve1hDirectionShift(e, hourly) is { } ds1 ? (ds1.EntryUtc, ds1.EntryPrice, e.InitialStop) : null,
                    "5m_micro_bos" => ResolveSubHourConfirm(e, agg5.GetValueOrDefault(e.Symbol), 5 * MinuteMs, reclaimOnly: false),
                    "15m_micro_bos" => ResolveSubHourConfirm(e, agg15.GetValueOrDefault(e.Symbol), 15 * MinuteMs, reclaimOnly: false),
                    "30m_micro_bos" => ResolveSubHourConfirm(e, agg30.GetValueOrDefault(e.Symbol), 30 * MinuteMs, reclaimOnly: false),
                    "15m_reclaim" => ResolveSubHourConfirm(e, agg15.GetValueOrDefault(e.Symbol), 15 * MinuteMs, reclaimOnly: true),
                    "30m_reclaim" => ResolveSubHourConfirm(e, agg30.GetValueOrDefault(e.Symbol), 30 * MinuteMs, reclaimOnly: true),
                    _ => null
                };

                if (resolved is null)
                {
                    skipped++;
                    if (baseMap[e.SignalId].Costs.NetRNoFunding > 0m) skippedWin++;
                    continue;
                }

                var (eu, ep, sp) = resolved.Value;
                if (occupiedBySym.TryGetValue(e.Symbol, out occUntil) && eu <= occUntil)
                    continue;
                if (!seenEntryBySym.TryGetValue(e.Symbol, out var seenSet))
                {
                    seenSet = [];
                    seenEntryBySym[e.Symbol] = seenSet;
                }
                if (!seenSet.Add(eu))
                    continue;

                bool buy = e.Side == Direction.Long;
                decimal sgn = buy ? 1m : -1m;
                if (ep <= 0m || sp <= 0m || sgn * (ep - sp) <= 0m || sgn * (e.InitialTarget - ep) <= 0m)
                {
                    skipped++;
                    if (baseMap[e.SignalId].Costs.NetRNoFunding > 0m) skippedWin++;
                    continue;
                }

                decimal lag = (decimal)(eu - e.EntryUtc).TotalMinutes;
                decimal shiftPct = sgn * (ep - e.EntryPrice) / e.EntryPrice * 100m;
                decimal baseRisk = Math.Abs(e.EntryPrice - e.InitialStop);
                decimal newRisk = Math.Abs(ep - sp);
                decimal slDelta = baseRisk > 0m ? (newRisk - baseRisk) / baseRisk * 100m : 0m;
                decimal baseRr = baseRisk > 0m ? Math.Abs(e.InitialTarget - e.EntryPrice) / baseRisk : 0m;
                decimal newRr = newRisk > 0m ? Math.Abs(e.InitialTarget - ep) / newRisk : 0m;
                sumLagMin += lag; sumShiftPct += shiftPct; sumSlDeltaPct += slDelta; sumRrDelta += (newRr - baseRr);
                filled++;

                var tr = SimulateOnHourlyOrMinutes(ds, atrMap[e.Symbol], e, eu, ep, sp, e.InitialTarget, mode);
                trades.Add(tr);
                if (tr.State == "Closed" && tr.ExitUtc.HasValue)
                    occupiedBySym[e.Symbol] = AlignHourClose(tr.ExitUtc.Value, tr.Reason);
                else if (tr.State == "Ambiguous" && tr.TerminalBarCloseUtc.HasValue)
                    occupiedBySym[e.Symbol] = tr.TerminalBarCloseUtc.Value;
                else if (tr.State == "Active")
                    occupiedBySym[e.Symbol] = DateTimeOffset.MaxValue;
            }

            var m = ComputePortfolioMetrics(trades, null);
            results.Add(new(
                datasetLabel, mode, filled, skipped, skippedWin,
                filled > 0 ? sumLagMin / filled : 0m,
                filled > 0 ? sumShiftPct / filled : 0m,
                filled > 0 ? sumSlDeltaPct / filled : 0m,
                filled > 0 ? sumRrDelta / filled : 0m,
                m.WinRatePct, m.EqNetR, m.EqExpectancyR, m.EqProfitFactor, m.CnNetR));
        }

        return results;
    }

    private static (DateTimeOffset EntryUtc, decimal EntryPx, decimal StopPx)? Resolve1hConfirm(RawEventContext e, IReadOnlyList<ScreenerBar> hourly, int bars)
    {
        int i = e.SignalBarIndex;
        bool buy = e.Side == Direction.Long;
        if (i + bars + 1 >= hourly.Count) return null;
        for (int k = 1; k <= bars; k++)
        {
            Bar b = hourly[i + k].Bar;
            if (buy ? b.Low.Value < e.BreakoutExtreme : b.High.Value > e.BreakoutExtreme) return null;
            bool ok = buy ? b.Close.Value > b.Open.Value : b.Close.Value < b.Open.Value;
            if (!ok) return null;
        }
        return (hourly[i + bars + 1].Bar.OpenTime.Value, hourly[i + bars + 1].Bar.Open.Value, e.InitialStop);
    }

    private static (DateTimeOffset EntryUtc, decimal EntryPx, decimal StopPx)? Resolve1hRetest(RawEventContext e, IReadOnlyList<ScreenerBar> hourly)
    {
        int i = e.SignalBarIndex;
        bool buy = e.Side == Direction.Long;
        for (int k = i + 1; k <= Math.Min(i + 6, hourly.Count - 2); k++)
        {
            Bar b = hourly[k].Bar;
            if (buy ? b.Low.Value < e.BreakoutExtreme : b.High.Value > e.BreakoutExtreme) return null;
            bool touched = buy ? b.Low.Value <= e.BreakoutLevel : b.High.Value >= e.BreakoutLevel;
            bool closedIn = buy ? b.Close.Value > e.BreakoutLevel : b.Close.Value < e.BreakoutLevel;
            if (touched && closedIn)
                return (hourly[k + 1].Bar.OpenTime.Value, hourly[k + 1].Bar.Open.Value, e.InitialStop);
        }
        return null;
    }

    private static (DateTimeOffset EntryUtc, decimal EntryPx, decimal StopPx)? ResolveSubHourConfirm(
        RawEventContext e, DeepBar[]? bars, long stepMs, bool reclaimOnly)
    {
        if (bars is null || bars.Length == 0) return null;
        bool buy = e.Side == Direction.Long;
        long startMs = e.EntryUtc.ToUnixTimeMilliseconds();
        long endMs = startMs + 6L * HourMs; // look up to 6h for causal reversal confirmation
        int sIdx = LowerBound(bars, startMs);
        if (sIdx >= bars.Length) return null;

        decimal runningExtreme = e.BreakoutExtreme;
        decimal maxAllowedExt = e.BarAtr > 0m ? 2.5m * e.BarAtr : e.EntryPrice * 0.04m;
        bool sweptBeyond = false;
        decimal lastSubHigh = 0m, lastSubLow = decimal.MaxValue;

        for (int k = sIdx; k < bars.Length && bars[k].OpenMs < endMs && k + 1 < bars.Length; k++)
        {
            DeepBar sb = bars[k];
            if (buy)
            {
                if (sb.Low < runningExtreme) { runningExtreme = sb.Low; sweptBeyond = true; }
                if (e.BreakoutExtreme - runningExtreme > maxAllowedExt) return null;
            }
            else
            {
                if (sb.High > runningExtreme) { runningExtreme = sb.High; sweptBeyond = true; }
                if (runningExtreme - e.BreakoutExtreme > maxAllowedExt) return null;
            }

            bool confirmed;
            if (reclaimOnly)
            {
                // Causal close back across breakout level after adverse sweep OR close beyond initial extreme.
                confirmed = sweptBeyond && (buy ? sb.Close > e.BreakoutLevel : sb.Close < e.BreakoutLevel);
            }
            else
            {
                // Micro-BOS: break of strictly prior closed sub-bar high (Long) / low (Short) in reversal direction.
                confirmed = k > sIdx && (buy
                    ? sb.Close > lastSubHigh && sb.Close > sb.Open
                    : sb.Close < lastSubLow && sb.Close < sb.Open);
            }

            if (confirmed)
            {
                decimal nextOpen = bars[k + 1].Open;
                DateTimeOffset nextUtc = DateTimeOffset.FromUnixTimeMilliseconds(bars[k + 1].OpenMs);
                // Place stop strictly behind the causally observed running extreme up to t_conf!
                decimal stopRaw = runningExtreme + (buy ? -e.TickSize : e.TickSize);
                if (stopRaw <= 0m) return null;
                decimal stop = e.Filters.ConservativePrice(e.Side, ResearchFillRole.Stop, stopRaw);
                if (stop > 0m && (buy ? nextOpen - stop : stop - nextOpen) > 0m)
                    return (nextUtc, nextOpen, stop);
                return null;
            }

            lastSubHigh = sb.High;
            lastSubLow = sb.Low;
        }
        return null;
    }

    private static List<RepeatControlRow> ComputeRepeatControls(
        DeepExchangeDataset ds, List<RawEventContext> rawEvents, CancellationToken ct)
    {
        var atrMap = ds.HourlyBySymbol.ToDictionary(static kv => kv.Key, static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value), StringComparer.Ordinal);
        var rows = new List<RepeatControlRow>();

        foreach (int cdH in CooldownHours)
        {
            ct.ThrowIfCancellationRequested();
            var tr = RunRepeatPolicy(ds, rawEvents, atrMap, cdH, onePerLevel: false, blockUntilImpulseEnds: false);
            var m = ComputePortfolioMetrics(tr, null);
            rows.Add(new($"cooldown_{cdH}h", m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.EqExpectancyR, m.EqMaxDdR, m.MaxLossStreak, m.CnNetR));
        }
        {
            var tr = RunRepeatPolicy(ds, rawEvents, atrMap, 0, onePerLevel: true, blockUntilImpulseEnds: false);
            var m = ComputePortfolioMetrics(tr, null);
            rows.Add(new("one_per_level_24h", m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.EqExpectancyR, m.EqMaxDdR, m.MaxLossStreak, m.CnNetR));
        }
        {
            var tr = RunRepeatPolicy(ds, rawEvents, atrMap, 0, onePerLevel: false, blockUntilImpulseEnds: true);
            var m = ComputePortfolioMetrics(tr, null);
            rows.Add(new("block_until_impulse_ends", m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.EqExpectancyR, m.EqMaxDdR, m.MaxLossStreak, m.CnNetR));
        }
        return rows;
    }

    private static List<DeepTradeRecord> RunRepeatPolicy(
        DeepExchangeDataset ds, List<RawEventContext> rawEvents, Dictionary<string, decimal?[]> atrMap,
        int cooldownHours, bool onePerLevel, bool blockUntilImpulseEnds)
    {
        var outTrades = new List<DeepTradeRecord>();
        var occupied = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lastDec = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lastLvl = new Dictionary<string, (decimal Level, Direction Side, DateTimeOffset At)>(StringComparer.Ordinal);
        var lastLoss = new Dictionary<string, (Direction Side, DateTimeOffset ExitAt, int ExitIdx)>(StringComparer.Ordinal);

        foreach (var e in rawEvents)
        {
            if (occupied.TryGetValue(e.Symbol, out var until) && e.DecisionUtc <= until) continue;
            if (cooldownHours > 0 && lastDec.TryGetValue(e.Symbol, out var prev) && e.DecisionUtc - prev < TimeSpan.FromHours(cooldownHours)) continue;
            if (onePerLevel && lastLvl.TryGetValue(e.Symbol, out var lv)
                && lv.Side == e.Side && e.DecisionUtc - lv.At <= TimeSpan.FromHours(24)
                && Math.Abs(e.BreakoutLevel - lv.Level) <= 0.35m * e.BarAtr) continue;
            if (blockUntilImpulseEnds && lastLoss.TryGetValue(e.Symbol, out var ll) && ll.Side == e.Side)
            {
                // Require at least one opposing 1H bar closing past prior bar's close before re-entering same side after loss.
                var h = ds.HourlyBySymbol[e.Symbol];
                bool buy = e.Side == Direction.Long;
                bool ended = false;
                for (int k = Math.Max(1, ll.ExitIdx); k <= e.SignalBarIndex; k++)
                {
                    if (buy ? h[k].Bar.Close.Value > h[k - 1].Bar.High.Value : h[k].Bar.Close.Value < h[k - 1].Bar.Low.Value)
                    { ended = true; break; }
                }
                if (!ended) continue;
            }

            var tr = SimulateOnHourlyOrMinutes(ds, atrMap[e.Symbol], e, e.EntryUtc, e.EntryPrice, e.InitialStop, e.InitialTarget, "repeat");
            outTrades.Add(tr);
            lastDec[e.Symbol] = e.DecisionUtc;
            lastLvl[e.Symbol] = (e.BreakoutLevel, e.Side, e.DecisionUtc);
            if (tr.State == "Closed" && tr.ExitUtc.HasValue)
            {
                occupied[e.Symbol] = AlignHourClose(tr.ExitUtc.Value, tr.Reason);
                if (tr.Costs.NetRNoFunding < 0m)
                    lastLoss[e.Symbol] = (e.Side, tr.ExitUtc.Value, FindHourIndexByOpen(ds.HourlyBySymbol[e.Symbol], tr.ExitUtc.Value));
                else
                    lastLoss.Remove(e.Symbol);
            }
            else if (tr.State == "Ambiguous" && tr.TerminalBarCloseUtc.HasValue)
                occupied[e.Symbol] = tr.TerminalBarCloseUtc.Value;
            else if (tr.State == "Active")
                occupied[e.Symbol] = DateTimeOffset.MaxValue;
        }
        return outTrades;
    }

    private static List<AaveControlUpdate> EvaluateAaveUpdatedControl(
        DeepExchangeDataset recent,
        List<RawEventContext> rawEvents,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? secondBars)
    {
        var targets = rawEvents
            .Where(static e => e.Symbol == "AAVEUSDT" && e.Side == Direction.Short
                && e.DecisionUtc >= new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero)
                && e.DecisionUtc <= new DateTimeOffset(2026, 12, 29, 4, 0, 0, TimeSpan.Zero))
            .OrderBy(static e => e.DecisionUtc)
            .ToArray();

        if (!recent.MinuteBarsBySymbol!.TryGetValue("AAVEUSDT", out var mins) || mins.Length == 0)
            return [];

        var hourly = recent.HourlyBySymbol["AAVEUSDT"];
        var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        var agg5 = AggregateBars(mins, 5 * MinuteMs);
        var agg15 = AggregateBars(mins, 15 * MinuteMs);
        var agg30 = AggregateBars(mins, 30 * MinuteMs);

        var list = new List<AaveControlUpdate>();
        foreach (var e in targets)
        {
            long eMs = e.EntryUtc.ToUnixTimeMilliseconds();
            int sIdx = LowerBound(mins, eMs);
            DateTimeOffset? firstSl1m = null, firstTp1m = null;
            DateTimeOffset? firstSl1s = null, firstTp1s = null;
            decimal peakHigh = e.EntryPrice, minLow = e.EntryPrice;
            DateTimeOffset peakUtc = e.EntryUtc, minUtc = e.EntryUtc;

            for (int k = sIdx; k < mins.Length; k++)
            {
                var m = mins[k];
                if (m.High > peakHigh && firstTp1m is null) { peakHigh = m.High; peakUtc = DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs); }
                if (m.Low < minLow) { minLow = m.Low; minUtc = DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs); }
                if (firstSl1m is null && m.High >= e.InitialStop)
                {
                    firstSl1m = DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs);
                    if (secondBars is not null && secondBars.TryGetValue(("AAVEUSDT", m.OpenMs), out var s1))
                        foreach (var sb in s1) if (sb.High >= e.InitialStop) { firstSl1s = DateTimeOffset.FromUnixTimeMilliseconds(sb.OpenMs); break; }
                }
                if (firstTp1m is null && m.Low <= e.InitialTarget)
                {
                    firstTp1m = DateTimeOffset.FromUnixTimeMilliseconds(m.OpenMs);
                    if (secondBars is not null && secondBars.TryGetValue(("AAVEUSDT", m.OpenMs), out var s2))
                        foreach (var sb in s2) if (sb.Low <= e.InitialTarget) { firstTp1s = DateTimeOffset.FromUnixTimeMilliseconds(sb.OpenMs); break; }
                }
            }

            // Evaluate all causal entry/filter rules on this signal.
            var ruleResults = new List<AaveRuleOutcome>();
            void TestRule(string name, (DateTimeOffset EntryUtc, decimal EntryPx, decimal StopPx)? r, bool tpScaled = false)
            {
                if (r is null) { ruleResults.Add(new(name, "Skipped", "condition-not-met", null, null, null, null, 0m)); return; }
                var (eu, ep, sp) = r.Value;
                decimal tp = e.InitialTarget;
                if (tpScaled)
                {
                    decimal oRisk = Math.Abs(e.EntryPrice - e.InitialStop);
                    decimal oRr = oRisk > 0m ? Math.Abs(e.InitialTarget - e.EntryPrice) / oRisk : 0m;
                    decimal rawTp = ep - oRr * Math.Abs(ep - sp);
                    if (rawTp <= 0m) { ruleResults.Add(new(name, "Skipped", "non-positive-scaled-tp", eu, ep, sp, null, 0m)); return; }
                    tp = e.Filters.ConservativePrice(e.Side, ResearchFillRole.Target, rawTp);
                }
                var sim = SimulateOnHourlyOrMinutes(recent, atr, e, eu, ep, sp, tp, name);
                ruleResults.Add(new(name, sim.State, sim.Reason, eu, ep, sp, tp, sim.Costs.NetRNoFunding));
            }

            TestRule("A_baseline", (e.EntryUtc, e.EntryPrice, e.InitialStop));
            TestRule("B_nat_sl_1.5atr", e.SlDistAtr >= 1.50m ? (e.EntryUtc, e.EntryPrice, e.InitialStop) : null);
            TestRule("C_quality_rej", e.Geometry.WickToRangeRatio >= 0.45m && e.Geometry.CloseLocation >= 0.55m && e.Geometry.WickAtr >= 0.35m ? (e.EntryUtc, e.EntryPrice, e.InitialStop) : null);
            TestRule("D_1h_dir_shift", Resolve1hDirectionShift(e, hourly) is { } d1 ? (d1.EntryUtc, d1.EntryPrice, e.InitialStop) : null);
            TestRule("1h_confirm1", Resolve1hConfirm(e, hourly, 1));
            TestRule("1h_confirm2", Resolve1hConfirm(e, hourly, 2));
            TestRule("1h_retest", Resolve1hRetest(e, hourly));
            TestRule("5m_micro_bos", ResolveSubHourConfirm(e, agg5, 5 * MinuteMs, false));
            TestRule("15m_micro_bos", ResolveSubHourConfirm(e, agg15, 15 * MinuteMs, false));
            TestRule("30m_micro_bos", ResolveSubHourConfirm(e, agg30, 30 * MinuteMs, false));
            TestRule("15m_reclaim", ResolveSubHourConfirm(e, agg15, 15 * MinuteMs, true));
            TestRule("30m_reclaim", ResolveSubHourConfirm(e, agg30, 30 * MinuteMs, true));
            TestRule("J_ext_0.75atr_scaled", (e.EntryUtc, e.EntryPrice, e.Filters.ConservativePrice(e.Side, ResearchFillRole.Stop, e.BreakoutExtreme + 0.75m * e.BarAtr)), tpScaled: true);
            TestRule("K_ext_1.00atr_scaled", (e.EntryUtc, e.EntryPrice, e.Filters.ConservativePrice(e.Side, ResearchFillRole.Stop, e.BreakoutExtreme + 1.00m * e.BarAtr)), tpScaled: true);

            list.Add(new(e.SignalId, e.DecisionUtc, e.EntryPrice, e.InitialStop, e.InitialTarget,
                e.SlDistAtr, e.Geometry, firstSl1m, firstSl1s, firstTp1m, firstTp1s,
                peakHigh, peakUtc, minLow, minUtc, ruleResults));
        }
        return list;
    }

    private static ExperimentComparisonRow SummarizeExperiment(
        string expId, string dataset, string split, List<DeepTradeRecord> trades, decimal? exposureRef)
    {
        var m = ComputePortfolioMetrics(trades, exposureRef);
        decimal months = ComputeSpanMonths(trades);
        var boot = BlockBootstrap(trades, BootstrapResamples);
        return new(
            expId, dataset, split, m.Closed, months > 0m ? m.Closed / months : 0m,
            m.WinRatePct, m.GrossR, m.CostDragR, m.FundingR, m.EqNetR, m.EqNetRWithFunding,
            m.EqProfitFactor, m.EqExpectancyR, m.EqMaxDdR, m.MaxLossStreak, m.EqCompoundedPct,
            m.AvgDurationHours, m.MaxConcurrent, m.MaxExposureR,
            m.CnNetR, m.CnProfitFactor, m.CnMaxDdR,
            m.Capped4rNetR, m.Capped4rProfitFactor, m.Capped4rMaxDdR,
            m.ExposureMatchedNetR, boot.P05R, boot.P50R, boot.P95R, boot.ProbPosPct);
    }

    private static ExperimentRobustness ComputeRobustness(string expId, List<DeepTradeRecord> allTrades, int totalTests)
    {
        var closed = allTrades.Where(static t => t.State == "Closed").OrderBy(static t => t.ExitUtc ?? t.DecisionUtc).ToArray();
        // Walk-forward 6m windows
        var wf = new List<PeriodMetricRow>();
        DateTimeOffset cur = DiscoveryStart;
        while (cur < RecentStart)
        {
            DateTimeOffset nxt = cur.AddMonths(6);
            var sub = closed.Where(t => t.DecisionUtc >= cur && t.DecisionUtc < nxt).ToList();
            var m = ComputePortfolioMetrics(sub, null);
            wf.Add(new($"{cur:yyyy-MM}..{nxt.AddDays(-1):yyyy-MM}", m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.CnNetR));
            cur = nxt;
        }
        // Quarterly
        var qtr = closed.GroupBy(static t => $"{t.DecisionUtc.UtcDateTime.Year}-Q{(t.DecisionUtc.UtcDateTime.Month - 1) / 3 + 1}")
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => { var m = ComputePortfolioMetrics(g.ToList(), null); return new PeriodMetricRow(g.Key, m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.CnNetR); })
            .ToList();
        // Monthly
        var mon = closed.GroupBy(static t => t.DecisionUtc.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => { var m = ComputePortfolioMetrics(g.ToList(), null); return new PeriodMetricRow(g.Key, m.Closed, m.WinRatePct, m.EqNetR, m.EqProfitFactor, m.CnNetR); })
            .ToList();

        // LOSO (worst & best) + LTSO (top-2 winning symbols removed)
        var bySym = closed.GroupBy(static t => t.Symbol, StringComparer.Ordinal)
            .Select(static g => (Symbol: g.Key, NetR: g.Sum(static t => t.Costs.NetRNoFunding)))
            .OrderByDescending(static x => x.NetR)
            .ToArray();
        decimal totalR = closed.Sum(static t => t.Costs.NetRNoFunding);
        decimal losoWorst = bySym.Length > 0 ? totalR - bySym[0].NetR : 0m;
        string losoWorstSym = bySym.Length > 0 ? bySym[0].Symbol : "";
        decimal ltsoTop2 = bySym.Length > 1 ? totalR - bySym[0].NetR - bySym[1].NetR : totalR;
        string ltsoSyms = bySym.Length > 1 ? $"{bySym[0].Symbol},{bySym[1].Symbol}" : "";

        // Remove Top 1, 3, 5, 10 winning trades
        var desc = closed.Select(static t => t.Costs.NetRNoFunding).OrderDescending().ToArray();
        decimal Rem(int k) => totalR - desc.Take(k).Sum();

        // Cost stress (1.0x, 1.5x, 2.0x non-funding costs)
        decimal CostStress(decimal mult) => closed.Sum(t =>
        {
            decimal c = t.Costs.EntryFeeR + t.Costs.ExitFeeR + t.Costs.HalfSpreadR + t.Costs.SlippageR + t.Costs.RoundingR;
            return t.Costs.GrossR - mult * c;
        });

        var boot = BlockBootstrap(allTrades, BootstrapResamples);
        // Conservative two-sided Bonferroni p-value approximation from bootstrap prob <= 0.
        decimal rawP = Math.Min(1m, 2m * (1m - boot.ProbPosPct / 100m));
        decimal bonfP = Math.Min(1m, rawP * totalTests);

        return new(expId, wf, qtr, mon, losoWorstSym, losoWorst, ltsoSyms, ltsoTop2,
            Rem(1), Rem(3), Rem(5), Rem(10),
            CostStress(1.0m), CostStress(1.5m), CostStress(2.0m),
            boot.P05R, boot.P50R, boot.P95R, boot.ProbPosPct, bonfP);
    }

    private static ExperimentEquityCurve BuildEquityCurve(string expId, string dataset, List<DeepTradeRecord> trades)
    {
        var closed = trades.Where(static t => t.State == "Closed").OrderBy(static t => t.ExitUtc ?? t.DecisionUtc).ToArray();
        var pts = new List<EquityPoint>(closed.Length / 5 + 2);
        decimal eq = 0m, peak = 0m, cn = 0m;
        int stride = Math.Max(1, closed.Length / 300);
        for (int i = 0; i < closed.Length; i++)
        {
            var t = closed[i];
            eq += t.Costs.NetRNoFunding;
            cn += t.Costs.NetRNoFunding / Math.Max(1, t.CausalClusterSize);
            if (eq > peak) peak = eq;
            if (i == 0 || i == closed.Length - 1 || i % stride == 0)
                pts.Add(new((t.ExitUtc ?? t.DecisionUtc).ToUnixTimeMilliseconds(), Math.Round(eq, 3), Math.Round(eq - peak, 3), Math.Round(cn, 3)));
        }
        return new(expId, dataset, pts);
    }

    private static DeepPortfolioMetrics ComputePortfolioMetrics(List<DeepTradeRecord> trades, decimal? exposureRef)
    {
        var closed = trades.Where(static t => t.State == "Closed").OrderBy(static t => t.ExitUtc ?? t.DecisionUtc).ToArray();
        if (closed.Length == 0)
            return new(0, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0, 0m, 0m, 0, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        int wins = 0, curLoss = 0, maxLoss = 0;
        decimal grossR = 0m, costDragR = 0m, fundR = 0m;
        decimal eqNet = 0m, eqGp = 0m, eqGl = 0m, eqPeak = 0m, eqDd = 0m, compEq = 1m;
        decimal cnNet = 0m, cnGp = 0m, cnGl = 0m, cnPeak = 0m, cnDd = 0m;
        decimal capNet = 0m, capGp = 0m, capGl = 0m, capPeak = 0m, capDd = 0m;
        decimal sumDur = 0m;

        // Track active open positions causally for max concurrent & capped 4R sizing!
        var activeExits = new List<(DateTimeOffset Exit, decimal Weight)>();
        int maxConc = 0;
        decimal maxExp = 0m, sumConc = 0m;

        foreach (var t in closed)
        {
            DateTimeOffset eAt = t.EntryUtc;
            DateTimeOffset xAt = t.ExitUtc ?? t.DecisionUtc;
            activeExits.RemoveAll(a => a.Exit <= eAt);
            decimal curExp = activeExits.Sum(static a => a.Weight);
            decimal capWeight = Math.Max(0m, Math.Min(1m, 4m - curExp));
            activeExits.Add((xAt, capWeight));
            if (activeExits.Count > maxConc) maxConc = activeExits.Count;
            decimal newExp = activeExits.Sum(static a => a.Weight);
            if (newExp > maxExp) maxExp = newExp;
            sumConc += activeExits.Count;

            decimal r = t.Costs.NetRNoFunding;
            decimal cDrag = t.Costs.EntryFeeR + t.Costs.ExitFeeR + t.Costs.HalfSpreadR + t.Costs.SlippageR + t.Costs.RoundingR;
            grossR += t.Costs.GrossR;
            costDragR += cDrag;
            fundR += t.Costs.FundingR;
            sumDur += t.DurationHours;

            if (r > 0m) { wins++; eqGp += r; curLoss = 0; }
            else { eqGl += -r; curLoss++; if (curLoss > maxLoss) maxLoss = curLoss; }
            eqNet += r;
            if (eqNet > eqPeak) eqPeak = eqNet;
            if (eqPeak - eqNet > eqDd) eqDd = eqPeak - eqNet;
            compEq *= Math.Max(0.01m, 1m + r * RiskPerRFraction);

            decimal cw = 1m / Math.Max(1, t.CausalClusterSize);
            decimal cr = r * cw;
            cnNet += cr;
            if (cr > 0m) cnGp += cr; else cnGl += -cr;
            if (cnNet > cnPeak) cnPeak = cnNet;
            if (cnPeak - cnNet > cnDd) cnDd = cnPeak - cnNet;

            decimal pr = r * capWeight;
            capNet += pr;
            if (pr > 0m) capGp += pr; else capGl += -pr;
            if (capNet > capPeak) capPeak = capNet;
            if (capPeak - capNet > capDd) capDd = capPeak - capNet;
        }

        decimal avgConc = sumConc / closed.Length;
        decimal expMatchScale = exposureRef is > 0m && avgConc > 0m ? Math.Min(3m, exposureRef.Value / avgConc) : 1m;
        return new(
            closed.Length, (decimal)wins / closed.Length * 100m,
            grossR, costDragR, fundR,
            eqNet, eqNet + fundR, eqGl > 0m ? eqGp / eqGl : (eqGp > 0m ? 999m : 0m), eqNet / closed.Length, eqDd, maxLoss,
            (compEq - 1m) * 100m, sumDur / closed.Length, maxConc, maxExp,
            cnNet, cnGl > 0m ? cnGp / cnGl : (cnGp > 0m ? 999m : 0m), cnDd,
            capNet, capGl > 0m ? capGp / capGl : (capGp > 0m ? 999m : 0m), capDd,
            eqNet * expMatchScale);
    }

    private static decimal ComputeAvgConcurrent(List<DeepTradeRecord> trades)
    {
        var closed = trades.Where(static t => t.State == "Closed").OrderBy(static t => t.EntryUtc).ToArray();
        if (closed.Length == 0) return 0m;
        var active = new List<DateTimeOffset>();
        decimal sum = 0m;
        foreach (var t in closed)
        {
            active.RemoveAll(x => x <= t.EntryUtc);
            active.Add(t.ExitUtc ?? t.DecisionUtc);
            sum += active.Count;
        }
        return sum / closed.Length;
    }

    private static (decimal P05R, decimal P50R, decimal P95R, decimal ProbPosPct) BlockBootstrap(List<DeepTradeRecord> trades, int resamples)
    {
        var closed = trades.Where(static t => t.State == "Closed").ToArray();
        if (closed.Length == 0) return (0m, 0m, 0m, 0m);
        long minDay = closed.Min(static t => t.DecisionUtc.ToUnixTimeMilliseconds() / DayMs);
        var blocks = closed.GroupBy(t => (t.DecisionUtc.ToUnixTimeMilliseconds() / DayMs - minDay) / 7L)
            .Select(static g => g.Sum(static t => t.Costs.NetRNoFunding)).ToArray();
        if (blocks.Length == 0) return (0m, 0m, 0m, 0m);
        var rng = new Random(BootstrapSeed);
        var samples = new decimal[resamples];
        int pos = 0;
        for (int b = 0; b < resamples; b++)
        {
            decimal sum = 0m;
            for (int k = 0; k < blocks.Length; k++)
                sum += blocks[rng.Next(blocks.Length)];
            samples[b] = sum;
            if (sum > 0m) pos++;
        }
        Array.Sort(samples);
        return (samples[(int)(0.05 * (resamples - 1))], samples[resamples / 2], samples[(int)(0.95 * (resamples - 1))], (decimal)pos / resamples * 100m);
    }

    private static List<DatasetCoverageRow> BuildCoverage(DeepExchangeDataset okx36m, DeepExchangeDataset? recent, DeepExchangeDataset? bin)
    {
        var rows = new List<DatasetCoverageRow>();
        void Add(DeepExchangeDataset? ds, string tag)
        {
            if (ds is null) return;
            foreach (var kv in ds.HourlyBySymbol.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                if (kv.Value.Count == 0) continue;
                int fCount = ds.FundingBySymbol.GetValueOrDefault(kv.Key)?.Length ?? 0;
                int s15 = ds.SubBars15mBySymbol?.GetValueOrDefault(kv.Key)?.Length ?? 0;
                rows.Add(new(tag, kv.Key, kv.Value.Count, kv.Value[0].Bar.OpenTime.Value, kv.Value[^1].CloseTime.Value, fCount, s15));
            }
        }
        Add(okx36m, "OKX-36m");
        Add(recent, "OKX-Recent58d");
        Add(bin, "Binance-36m");
        return rows;
    }

    private static decimal?[] ComputeCausalVolumeRatio(IReadOnlyList<ScreenerBar> hourly, int lookback)
    {
        var res = new decimal?[hourly.Count];
        for (int i = lookback; i < hourly.Count; i++)
        {
            decimal sum = 0m;
            for (int k = i - lookback; k < i; k++) sum += hourly[k].Bar.Volume.Value;
            decimal avg = sum / lookback;
            if (avg > 0m) res[i] = hourly[i].Bar.Volume.Value / avg;
        }
        return res;
    }

    private static string[] BuildEmaTrendLookup(IReadOnlyList<ScreenerBar> bars, int fast, int slow)
    {
        var res = new string[bars.Count];
        decimal kF = 2m / (fast + 1), kS = 2m / (slow + 1);
        decimal? ef = null, es = null;
        for (int i = 0; i < bars.Count; i++)
        {
            decimal c = bars[i].Bar.Close.Value;
            ef = ef.HasValue ? ef.Value + kF * (c - ef.Value) : c;
            es = es.HasValue ? es.Value + kS * (c - es.Value) : c;
            if (i < slow + 5) res[i] = "Unknown";
            else if (ef > es * 1.001m) res[i] = "Bull";
            else if (ef < es * 0.999m) res[i] = "Bear";
            else res[i] = "Range";
        }
        return res;
    }

    private static string[] BuildOwn4hV4Lookup(IReadOnlyList<ScreenerBar> hourly)
    {
        var res = new string[hourly.Count];
        Array.Fill(res, "Unknown");
        if (hourly.Count < 60) return res;
        var four = AggregateCompleteFourHourSafe(hourly);
        if (four.Length < 10) return res;
        ScreenerBar first = hourly[0];
        ScreenerBar[] proj = four.Select(b => new ScreenerBar(first.SourceId, b.Bar, b.QuoteVolume, b.ReceiveTime, b.AvailabilityTime, b.StableSequence)).ToArray();

        int higherCount = 0, computed = -1;
        string lastReg = "Unknown";
        for (int i = 0; i < hourly.Count; i++)
        {
            DateTimeOffset close = hourly[i].CloseTime.Value;
            while (higherCount < proj.Length && proj[higherCount].CloseTime.Value <= close) higherCount++;
            if (higherCount > 0 && close - proj[higherCount - 1].CloseTime.Value < TimeSpan.FromHours(4))
            {
                if (higherCount != computed)
                {
                    var cut = new CausalEventCursor(hourly[i].ClosedValueAvailableAt, hourly[i].StableSequence);
                    // Bounded 240-bar (40-day) causal tail keeps EMA9/21 & v4 HTF state converged to <1e-9 while running O(N) instead of O(N^2).
                    int winStart = Math.Max(0, higherCount - 240);
                    int winLen = higherCount - winStart;
                    var htfIn = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h", first.Bar.OpenTime, [], "4h", proj[winStart].Bar.OpenTime, new ArraySegment<ScreenerBar>(proj, winStart, winLen), []);
                    var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(htfIn, cut, HtfV4Policy);
                    lastReg = ctx.IsReady && ctx.ConfirmedRegime is { } r ? r.ToString() : "Unknown";
                    computed = higherCount;
                }
                res[i] = lastReg;
            }
        }
        return res;
    }

    private static ScreenerBar[] AggregateCompleteFourHourSafe(IReadOnlyList<ScreenerBar> hourly)
    {
        if (hourly.Count < 4) return [];
        var list = new List<ScreenerBar>(hourly.Count / 4);
        long seq = 0;
        int i = 0;
        while (i + 3 < hourly.Count)
        {
            long openMs = hourly[i].Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            if (openMs % (4L * HourMs) != 0) { i++; continue; }
            bool contiguous = true;
            for (int k = 1; k < 4; k++)
            {
                if (hourly[i + k].Bar.OpenTime.Value.ToUnixTimeMilliseconds() != openMs + k * HourMs)
                { contiguous = false; break; }
            }
            if (!contiguous) { i++; continue; }

            var first = hourly[i];
            var last = hourly[i + 3];
            decimal o = first.Bar.Open.Value;
            decimal h = Math.Max(Math.Max(hourly[i].Bar.High.Value, hourly[i + 1].Bar.High.Value), Math.Max(hourly[i + 2].Bar.High.Value, last.Bar.High.Value));
            decimal l = Math.Min(Math.Min(hourly[i].Bar.Low.Value, hourly[i + 1].Bar.Low.Value), Math.Min(hourly[i + 2].Bar.Low.Value, last.Bar.Low.Value));
            decimal c = last.Bar.Close.Value;
            decimal v = hourly[i].Bar.Volume.Value + hourly[i + 1].Bar.Volume.Value + hourly[i + 2].Bar.Volume.Value + last.Bar.Volume.Value;
            decimal qv = hourly[i].QuoteVolume + hourly[i + 1].QuoteVolume + hourly[i + 2].QuoteVolume + last.QuoteVolume;
            var open = first.Bar.OpenTime;
            var close = last.CloseTime;
            var bar = new Bar($"4h:{first.InstrumentId.Value}:{openMs}", first.InstrumentId, close, open, close,
                new(o), new(h), new(l), new(c), new(v));
            list.Add(new(first.SourceId, bar, qv, close, close, ++seq));
            i += 4;
        }
        return list.ToArray();
    }

    private static ScreenerBar[] AggregateCompleteDailySafe(ScreenerBar[] four)
    {
        if (four.Length < 6) return [];
        var list = new List<ScreenerBar>(four.Length / 6);
        long seq = 0;
        long fourMs = 4L * HourMs;
        int i = 0;
        while (i + 5 < four.Length)
        {
            long openMs = four[i].Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            if (openMs % DayMs != 0) { i++; continue; }
            bool contiguous = true;
            for (int k = 1; k < 6; k++)
            {
                if (four[i + k].Bar.OpenTime.Value.ToUnixTimeMilliseconds() != openMs + k * fourMs)
                { contiguous = false; break; }
            }
            if (!contiguous) { i++; continue; }
            decimal o = four[i].Bar.Open.Value, h = decimal.MinValue, l = decimal.MaxValue, v = 0m, qv = 0m;
            for (int k = 0; k < 6; k++)
            {
                h = Math.Max(h, four[i + k].Bar.High.Value);
                l = Math.Min(l, four[i + k].Bar.Low.Value);
                v += four[i + k].Bar.Volume.Value;
                qv += four[i + k].QuoteVolume;
            }
            var first = four[i];
            var last = four[i + 5];
            var bar = new Bar($"1d:{first.InstrumentId.Value}:{openMs}", first.InstrumentId, last.CloseTime, first.Bar.OpenTime, last.CloseTime,
                new(o), new(h), new(l), last.Bar.Close, new(v));
            list.Add(new(first.SourceId, bar, qv, last.CloseTime, last.CloseTime, ++seq));
            i += 6;
        }
        return list.ToArray();
    }

    private static string[] BuildOwn1dTrendLookup(IReadOnlyList<ScreenerBar> hourly)
    {
        var res = new string[hourly.Count];
        Array.Fill(res, "Unknown");
        var four = AggregateCompleteFourHourSafe(hourly);
        var daily = AggregateCompleteDailySafe(four);
        if (daily.Length < 25) return res;
        var dTrend = BuildEmaTrendLookup(daily, 9, 21);
        int di = 0;
        for (int i = 0; i < hourly.Count; i++)
        {
            DateTimeOffset close = hourly[i].CloseTime.Value;
            while (di < daily.Length && daily[di].CloseTime.Value <= close) di++;
            res[i] = di > 0 ? dTrend[di - 1] : "Unknown";
        }
        return res;
    }

    private static string[] BuildRangePos4hLookup(IReadOnlyList<ScreenerBar> hourly, int lookback4h)
    {
        var res = new string[hourly.Count];
        Array.Fill(res, "Unknown");
        var four = AggregateCompleteFourHourSafe(hourly);
        int fi = 0;
        for (int i = 0; i < hourly.Count; i++)
        {
            DateTimeOffset close = hourly[i].CloseTime.Value;
            while (fi < four.Length && four[fi].CloseTime.Value <= close) fi++;
            if (fi >= lookback4h)
            {
                decimal hi = decimal.MinValue, lo = decimal.MaxValue;
                for (int k = fi - lookback4h; k < fi; k++) { hi = Math.Max(hi, four[k].Bar.High.Value); lo = Math.Min(lo, four[k].Bar.Low.Value); }
                decimal c = hourly[i].Bar.Close.Value;
                decimal pos = hi > lo ? (c - lo) / (hi - lo) : 0.5m;
                res[i] = pos < 0.25m ? "1:Bottom25%" : pos < 0.75m ? "2:Mid50%" : "3:Top25%";
            }
        }
        return res;
    }

    private static string[] BuildInstrumentVolLabel(IReadOnlyList<ScreenerBar> hourly, decimal?[] atr)
    {
        var res = new string[hourly.Count];
        Array.Fill(res, "Unknown");
        var buf = new List<decimal>();
        for (int i = 0; i < hourly.Count; i++)
        {
            if (atr[i] is > 0m && hourly[i].Bar.Close.Value > 0m)
            {
                decimal pct = atr[i]!.Value / hourly[i].Bar.Close.Value * 100m;
                if (buf.Count >= 120)
                {
                    var sorted = buf.Order().ToArray();
                    res[i] = pct >= sorted[sorted.Length / 2] ? "HighVol" : "LowVol";
                }
                buf.Add(pct);
                if (buf.Count > 720) buf.RemoveAt(0);
            }
        }
        return res;
    }

    private static Dictionary<DateTimeOffset, (string Trend4h, string Trend1d, string VolLabel)> BuildBtcContextLookup(IReadOnlyList<ScreenerBar> btcHourly)
    {
        var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(btcHourly);
        var t4 = BuildOwn4hV4Lookup(btcHourly);
        var t1 = BuildOwn1dTrendLookup(btcHourly);
        var vol = BuildInstrumentVolLabel(btcHourly, atr);
        var dict = new Dictionary<DateTimeOffset, (string, string, string)>(btcHourly.Count);
        for (int i = 0; i < btcHourly.Count; i++)
            dict[btcHourly[i].CloseTime.Value] = (t4[i], t1[i], vol[i]);
        return dict;
    }

    public static DeepBar[] AggregateBars(DeepBar[] source, long bucketMs)
    {
        var list = new List<DeepBar>(source.Length / 5 + 1);
        int i = 0;
        while (i < source.Length)
        {
            long bucket = (source[i].OpenMs / bucketMs) * bucketMs;
            decimal o = source[i].Open, h = source[i].High, l = source[i].Low, c = source[i].Close, v = source[i].Volume;
            i++;
            while (i < source.Length && (source[i].OpenMs / bucketMs) * bucketMs == bucket)
            {
                h = Math.Max(h, source[i].High);
                l = Math.Min(l, source[i].Low);
                c = source[i].Close;
                v += source[i].Volume;
                i++;
            }
            list.Add(new(bucket, o, h, l, c, v));
        }
        return list.ToArray();
    }

    internal static decimal ComputeFundingPct(DeepFunding[] funding, long entryMs, long exitMs, bool buy)
    {
        if (funding.Length == 0 || exitMs <= entryMs) return 0m;
        decimal sum = 0m;
        foreach (var f in funding)
        {
            if (f.TimeMs > entryMs && f.TimeMs <= exitMs)
                sum += buy ? -f.Rate * 100m : f.Rate * 100m;
        }
        return sum;
    }

    internal static DateTimeOffset AlignHourClose(DateTimeOffset exitUtc, string reason)
    {
        long ms = exitUtc.ToUnixTimeMilliseconds();
        long closeMs = reason == "declared-time-exit-next-open" && ms % HourMs == 0 ? ms : ((ms / HourMs) + 1) * HourMs;
        return DateTimeOffset.FromUnixTimeMilliseconds(closeMs);
    }

    private static int FindHourIndexByOpen(IReadOnlyList<ScreenerBar> hourly, DateTimeOffset openUtc)
    {
        int lo = 0, hi = hourly.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            int cmp = hourly[mid].Bar.OpenTime.Value.CompareTo(openUtc);
            if (cmp == 0) return mid;
            if (cmp < 0) lo = mid + 1; else hi = mid - 1;
        }
        return Math.Min(lo, hourly.Count - 1);
    }

    private static decimal ComputeSpanMonths(List<DeepTradeRecord> trades)
    {
        if (trades.Count == 0) return 0m;
        var min = trades.Min(static t => t.DecisionUtc);
        var max = trades.Max(static t => t.DecisionUtc);
        return Math.Max(0.25m, (decimal)(max - min).TotalDays / 30.4375m);
    }

    internal static int LowerBound(DeepBar[] bars, long targetMs)
    {
        int lo = 0, hi = bars.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (bars[mid].OpenMs < targetMs) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}

public sealed record DeepBar(long OpenMs, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);
public sealed record DeepFunding(long TimeMs, decimal Rate);

public sealed record DeepExchangeDataset(
    string Exchange,
    Dictionary<string, IReadOnlyList<ScreenerBar>> HourlyBySymbol,
    Dictionary<string, DeepFunding[]> FundingBySymbol,
    Dictionary<string, DeepBar[]>? SubBars15mBySymbol = null,
    Dictionary<string, DeepBar[]>? MinuteBarsBySymbol = null);

public sealed record CandleGeometry(
    decimal UpperWick, decimal LowerWick, decimal DirectionalWick,
    decimal WickAtr, decimal WickToBodyRatio, decimal WickToRangeRatio,
    decimal BreakoutPenetrationAtr, decimal RejectionDistanceAtr, decimal CloseLocation,
    decimal BodyAtr, decimal CandleRangeAtr, decimal VolumeRatio,
    int PriorLevelTouches, int LevelAgeBars, decimal ApproachSpeedAtr, decimal PriorImpulseAtr,
    decimal MidChannelDistAtr, decimal NaturalPlannedRR);

public readonly record struct DeepCostBreakdown(
    decimal GrossPct, decimal NetPct, decimal FundingPct,
    decimal GrossR, decimal EntryFeeR, decimal ExitFeeR, decimal HalfSpreadR, decimal SlippageR, decimal RoundingR, decimal FundingR,
    decimal NetRNoFunding, decimal NetRWithFunding);

internal sealed record RawEventContext(
    string SignalId, string Symbol, int SignalBarIndex, Direction Side, string Split,
    DateTimeOffset DecisionUtc, DateTimeOffset EntryUtc,
    decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    decimal BreakoutLevel, decimal OppositeLevel, decimal BreakoutExtreme,
    decimal BarAtr, decimal SlDistAtr, CandleGeometry Geometry,
    string Align1h, string Align4h, string Align1d, string Trend4h,
    string Btc4h, string Btc1d, string BtcVol, string OwnVolLabel, string RangePos4h,
    ResearchSymbolFilters Filters, decimal TickSize)
{
    public int CausalClusterSize { get; init; } = 1;
}

public sealed record DeepTradeRecord(
    string SignalId, string Symbol, string Side, string Split, string Variant,
    DateTimeOffset DecisionUtc, DateTimeOffset EntryUtc, DateTimeOffset? ExitUtc,
    decimal EntryPrice, decimal StopPrice, decimal TargetPrice, decimal? ExitRefPrice,
    decimal RiskPct, decimal SlDistAtr, DeepCostBreakdown Costs,
    string State, string Reason, decimal DurationHours, DateTimeOffset? TerminalBarCloseUtc,
    int CausalClusterSize, CandleGeometry Geometry,
    string Align1h, string Align4h, string Align1d, string Trend4h,
    string Btc4h, string Btc1d, string BtcVol, string OwnVolLabel, string RangePos4h);

internal sealed record DeepPortfolioMetrics(
    int Closed, decimal WinRatePct,
    decimal GrossR, decimal CostDragR, decimal FundingR,
    decimal EqNetR, decimal EqNetRWithFunding, decimal EqProfitFactor, decimal EqExpectancyR, decimal EqMaxDdR, int MaxLossStreak,
    decimal EqCompoundedPct, decimal AvgDurationHours, int MaxConcurrent, decimal MaxExposureR,
    decimal CnNetR, decimal CnProfitFactor, decimal CnMaxDdR,
    decimal Capped4rNetR, decimal Capped4rProfitFactor, decimal Capped4rMaxDdR,
    decimal ExposureMatchedNetR);

public sealed record CostBreakdownRow(string Component, decimal ValueR);
public sealed record ReconciliationDiffRow(string Symbol, DateTimeOffset DecisionUtc, string State1h, string Reason1h, decimal NetR1h, string State1m, string Reason1m, decimal NetR1m, decimal DiffR);
public sealed record FundingCoverageRow(string Symbol, int Events, DateTimeOffset? MinUtc, DateTimeOffset? MaxUtc);

public sealed record Section2ReAuditReport(
    int Closed1hCount, int Closed1mCount, decimal Sum1hNetR, decimal Sum1mNetR, decimal Diff1mMinus1hR,
    decimal GrossR, int Stopped72FromStop, int ReturnedToEntryFromStop, int ReachedTpFromStop,
    int Stopped72FromEntry, int ReachedTpFromEntry, int SavedBy3xBeforeTp, int NeedGt3xBeforeTp,
    List<CostBreakdownRow> CostBreakdown, List<ReconciliationDiffRow> Diffs1hVs1m, List<FundingCoverageRow> FundingCoverage);

public sealed record NaturalSlSweepRow(
    string Dataset, string Split, decimal MinSlAtr, int Closed, decimal TradesPerMonth,
    decimal WinRatePct, decimal GrossR, decimal CostDragR, decimal FundingR,
    decimal EqNetR, decimal EqNetRWithFunding, decimal EqProfitFactor, decimal EqExpectancyR, decimal EqMaxDdR, int MaxLossStreak,
    decimal EqCompoundedPct, decimal AvgDurationHours, int MaxConcurrent,
    decimal CnNetR, decimal CnProfitFactor, decimal Capped4rNetR,
    decimal BootP05R, decimal BootP50R, decimal BootP95R, decimal BootProbPosPct);

public sealed record FactorBucketRow(string Factor, string Split, string Bucket, int Closed, decimal WinRatePct, decimal EqNetR, decimal EqExpectancyR, decimal EqProfitFactor);
public sealed record ContextBreakdownRow(string Dimension, string Side, string Bucket, int Closed, decimal WinRatePct, decimal EqNetR, decimal EqExpectancyR, decimal EqProfitFactor, decimal CnNetR);

public sealed record SubHourEntryRow(
    string Dataset, string Mode, int Filled, int Skipped, int SkippedBaselineWinners,
    decimal AvgLagMin, decimal AvgEntryShiftPct, decimal AvgSlChangePct, decimal AvgRrChange,
    decimal WinRatePct, decimal EqNetR, decimal EqExpectancyR, decimal EqProfitFactor, decimal CnNetR);

public sealed record RepeatControlRow(string Policy, int Closed, decimal WinRatePct, decimal EqNetR, decimal EqProfitFactor, decimal EqExpectancyR, decimal EqMaxDdR, int MaxLossStreak, decimal CnNetR);

public sealed record AaveRuleOutcome(string Rule, string State, string Reason, DateTimeOffset? EntryUtc, decimal? EntryPrice, decimal? StopPrice, decimal? TargetPrice, decimal NetR);
public sealed record AaveControlUpdate(
    string SignalId, DateTimeOffset DecisionUtc, decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    decimal SlDistAtr, CandleGeometry Geometry,
    DateTimeOffset? FirstSl1mUtc, DateTimeOffset? FirstSl1sUtc,
    DateTimeOffset? FirstTp1mUtc, DateTimeOffset? FirstTp1sUtc,
    decimal PeakHighBeforeTp, DateTimeOffset PeakUtc, decimal MinLow, DateTimeOffset MinUtc,
    List<AaveRuleOutcome> Rules);

public sealed record ExperimentComparisonRow(
    string ExperimentId, string Dataset, string Split, int Closed, decimal TradesPerMonth,
    decimal WinRatePct, decimal GrossR, decimal CostDragR, decimal FundingR,
    decimal EqNetR, decimal EqNetRWithFunding, decimal EqProfitFactor, decimal EqExpectancyR, decimal EqMaxDdR, int MaxLossStreak,
    decimal EqCompoundedPct, decimal AvgDurationHours, int MaxConcurrent, decimal MaxExposureR,
    decimal CnNetR, decimal CnProfitFactor, decimal CnMaxDdR,
    decimal Capped4rNetR, decimal Capped4rProfitFactor, decimal Capped4rMaxDdR,
    decimal ExposureMatchedNetR, decimal BootP05R, decimal BootP50R, decimal BootP95R, decimal BootProbPosPct);

public sealed record EquityPoint(long TsMs, decimal EqR, decimal DrawdownR, decimal CnR);
public sealed record ExperimentEquityCurve(string ExperimentId, string Dataset, List<EquityPoint> Points);
public sealed record PeriodMetricRow(string Period, int Closed, decimal WinRatePct, decimal EqNetR, decimal EqProfitFactor, decimal CnNetR);

public sealed record ExperimentRobustness(
    string ExperimentId,
    List<PeriodMetricRow> WalkForward6m, List<PeriodMetricRow> Quarterly, List<PeriodMetricRow> Monthly,
    string LosoWorstSymbol, decimal LosoWithoutWorstR,
    string LtsoTop2Symbols, decimal LtsoWithoutTop2R,
    decimal WithoutTop1R, decimal WithoutTop3R, decimal WithoutTop5R, decimal WithoutTop10R,
    decimal CostStress10R, decimal CostStress15R, decimal CostStress20R,
    decimal BootP05R, decimal BootP50R, decimal BootP95R, decimal BootProbPosPct, decimal BonferroniP);

public sealed record DatasetCoverageRow(string Dataset, string Symbol, int HourlyBars, DateTimeOffset FirstOpenUtc, DateTimeOffset LastCloseUtc, int FundingEvents, int Sub15mBars);

public sealed record DeepResearchReport(
    string Version, DateTimeOffset GeneratedUtc,
    List<DatasetCoverageRow> Coverage,
    Section2ReAuditReport Section2ReAudit,
    List<NaturalSlSweepRow> NaturalSlSweep,
    List<FactorBucketRow> CandleFactors,
    List<ContextBreakdownRow> MarketContext,
    List<SubHourEntryRow> SubHourEntries,
    List<RepeatControlRow> RepeatControls,
    List<AaveControlUpdate> AaveControlUpdated,
    List<ExperimentComparisonRow> PriorityExperiments,
    List<ExperimentEquityCurve> EquityCurves,
    Dictionary<string, ExperimentRobustness> Robustness);
