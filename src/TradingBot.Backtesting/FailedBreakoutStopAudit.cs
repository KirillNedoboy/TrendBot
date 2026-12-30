using System.Globalization;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Pure, deterministic, read-only stop-loss & entry audit engine for failed-breakout-reversal-candidate (1H, OKX).
/// Evaluates three hypotheses using real 1m bars (with optional 1s/trade-tick tie-breakers) and real OKX funding:
///   H1) Correct direction, stop-loss too tight (14 SL variants × Exp A fixed TP / Exp B scaled TP)
///   H2) Correct direction, entry too early (7 strictly causal entry variants + combos)
///   H3) Wrong direction / no statistical edge (horizons, symmetric barriers, matched control, bootstrap)
/// Performs BOTH same-signals comparison AND full sequential causal replay across all 20 instruments.
/// No I/O, network calls, orders, or live state mutations.
/// </summary>
public static class FailedBreakoutStopAudit
{
    public const string AuditVersion = "failed-breakout-stop-audit-v1";
    public const string TargetVariant = FailedBreakoutV2Replay.BaselineVariant;
    public const int BootstrapSeed = 20261229;
    public const int BootstrapResamples = 2000;
    public const int ControlMatchesPerSignal = 5;
    public const decimal InitialEquity = 10000m;
    public const decimal RiskPerRFraction = 0.005m;
    public const long MinuteMs = 60_000L;
    public const long HourMs = 3_600_000L;
    public const long SeventyTwoHoursMs = 72L * HourMs;

    private static readonly int[] HorizonMinutes = [15, 30, 60, 120, 240, 360, 480, 720, 1440, 2880, 4320];
    private static readonly int[] DirectionHours = [1, 4, 8, 12, 24, 48, 72];
    private static readonly decimal[] SymBarriersPct = [0.5m, 1.0m, 1.5m, 2.0m];
    private static readonly decimal[] SymBarriersAtr = [1.0m, 2.0m];

    public static IReadOnlyList<StopVariantSpec> StopVariants { get; } =
    [
        new("baseline", StopVariantKind.Multiplier, 1.00m),
        new("sl_x1.15", StopVariantKind.Multiplier, 1.15m),
        new("sl_x1.25", StopVariantKind.Multiplier, 1.25m),
        new("sl_x1.50", StopVariantKind.Multiplier, 1.50m),
        new("sl_x1.75", StopVariantKind.Multiplier, 1.75m),
        new("sl_x2.00", StopVariantKind.Multiplier, 2.00m),
        new("sl_x2.50", StopVariantKind.Multiplier, 2.50m),
        new("sl_x3.00", StopVariantKind.Multiplier, 3.00m),
        new("ext_buf_0.10atr", StopVariantKind.ExtremeAtrBuffer, 0.10m),
        new("ext_buf_0.25atr", StopVariantKind.ExtremeAtrBuffer, 0.25m),
        new("ext_buf_0.50atr", StopVariantKind.ExtremeAtrBuffer, 0.50m),
        new("ext_buf_0.75atr", StopVariantKind.ExtremeAtrBuffer, 0.75m),
        new("ext_buf_1.00atr", StopVariantKind.ExtremeAtrBuffer, 1.00m),
        new("nearest_1h_pivot", StopVariantKind.NearestConfirmed1hPivot, 0.10m),
    ];

    public static IReadOnlyList<EntryVariantSpec> EntryVariants { get; } =
    [
        new("current", EntryVariantKind.Current),
        new("confirm_1bar", EntryVariantKind.Confirm1Bar),
        new("confirm_2bars", EntryVariantKind.Confirm2Bars),
        new("retest_level", EntryVariantKind.RetestLevel),
        new("confirmed_inside_range", EntryVariantKind.ConfirmedInsideRange),
        new("local_swing_extreme", EntryVariantKind.LocalSwingExtreme),
        new("direction_shift", EntryVariantKind.DirectionShift),
    ];

    public static IReadOnlyList<ComboVariantSpec> ComboVariants { get; } =
    [
        new("confirm_1bar+sl_x1.50", EntryVariantKind.Confirm1Bar, StopVariants[3]),
        new("confirm_1bar+ext_0.25atr", EntryVariantKind.Confirm1Bar, StopVariants[9]),
        new("inside_range+ext_0.25atr", EntryVariantKind.ConfirmedInsideRange, StopVariants[9]),
        new("direction_shift+ext_0.25atr", EntryVariantKind.DirectionShift, StopVariants[9]),
    ];

    public static FailedBreakoutStopAuditReport RunAudit(
        FailedBreakoutStopAuditInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        string[] symbols = input.HourlyBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0)
            throw new ArgumentException("At least one symbol is required.", nameof(input));

        // 1. Data integrity check: aggregated 1m OKX vs local 1H native-bars.sqlite.
        List<SymbolDataIntegrity> dataIntegrity = [];
        DateTimeOffset dataStart = DateTimeOffset.MaxValue;
        DateTimeOffset dataEnd = DateTimeOffset.MinValue;
        int totalSignalsInJournal = input.JournalSignals.Count;

        var atrBySymbol = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        var volRatioBySymbol = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        var pivotLowBySymbol = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        var pivotHighBySymbol = new Dictionary<string, decimal?[]>(StringComparer.Ordinal);
        var htfBySymbol = new Dictionary<string, ResearchCompressionHtf[]>(StringComparer.Ordinal);

        foreach (string symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[symbol];
            if (hourly.Count == 0) continue;
            if (hourly[0].CloseTime.Value < dataStart) dataStart = hourly[0].CloseTime.Value;
            if (hourly[^1].CloseTime.Value > dataEnd) dataEnd = hourly[^1].CloseTime.Value;

            AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(symbol) ?? [];
            dataIntegrity.Add(VerifyMinuteVsHourly(symbol, hourly, mins));

            decimal?[] atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
            atrBySymbol[symbol] = atr;
            volRatioBySymbol[symbol] = ComputeVolumeRatios(hourly, 20);
            (pivotLowBySymbol[symbol], pivotHighBySymbol[symbol]) = ComputeCausal1hPivots(hourly);

            var (obs, _, _) = CompressionV4Replay.BuildObservations(
                hourly, PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion, cancellationToken);
            htfBySymbol[symbol] = obs.Length == hourly.Count
                ? obs.Select(static o => o.Htf).ToArray()
                : new ResearchCompressionHtf[hourly.Count];
        }

        // BTC causal regime lookup.
        Dictionary<DateTimeOffset, (string Trend, string Vol)> btcRegimes =
            input.HourlyBySymbol.TryGetValue("BTCUSDT", out var btcBars)
                ? BuildCausalBtcRegimes(btcBars, htfBySymbol["BTCUSDT"], atrBySymbol["BTCUSDT"])
                : new Dictionary<DateTimeOffset, (string, string)>();

        // 2. Reconstruct baseline signals matching exact live UnifiedVariantModelEngine / four-hour-journal.sqlite semantics.
        var allRawEvents = new List<SignalContext>();
        var journalSignalsBaseline = new List<SignalContext>();
        var journalById = input.JournalSignals.ToDictionary(static j => j.SignalId, StringComparer.Ordinal);
        int matchedJournalCount = 0;

        foreach (string symbol in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[symbol];
            ResearchSymbolFilters filters = FourHourSignalEngine.GetFilters(symbol);
            decimal tickSize = filters.TickSize;
            decimal?[] atr = atrBySymbol[symbol];
            decimal?[] volR = volRatioBySymbol[symbol];
            decimal?[] pLow = pivotLowBySymbol[symbol];
            decimal?[] pHigh = pivotHighBySymbol[symbol];
            ResearchCompressionHtf[] ownHtf = htfBySymbol[symbol];
            DateTimeOffset? occupiedUntil = null;
            var recentDecisions = new List<DateTimeOffset>();
            int consecutiveBreaks = 0;
            DateTimeOffset? lastBreakClose = null;

            for (int i = ResearchDonchian.Lookback; i < hourly.Count; i++)
            {
                ScreenerBar bar = hourly[i];
                var cut = new CausalEventCursor(bar.ClosedValueAvailableAt, bar.StableSequence);
                DonchianResearchCut detected = ResearchDonchian.Detect(hourly, cut, i);
                if (detected.Status != DonchianResearchStatus.Ready || detected.Events.Count != 1)
                {
                    consecutiveBreaks = 0;
                    continue;
                }
                DonchianResearchEvent ev = detected.Events[0];
                if (ev.IsOutsideBar || ev.FailedBreakoutReversalSide is not { } side)
                {
                    if (ev.Kind == DonchianBreakoutKind.Failed)
                        consecutiveBreaks++;
                    continue;
                }

                if (lastBreakClose.HasValue && bar.CloseTime.Value - lastBreakClose.Value <= TimeSpan.FromHours(6))
                    consecutiveBreaks++;
                else
                    consecutiveBreaks = 1;
                lastBreakClose = bar.CloseTime.Value;

                bool buy = side == Direction.Long;
                decimal rawStop = ev.Extreme + (buy ? -tickSize : tickSize);
                decimal rawTarget = ev.Level + (ev.OppositeLevel - ev.Level) / 2m;
                if (rawStop <= 0m || rawTarget <= 0m)
                    continue;

                decimal sl = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);
                decimal tp = filters.ConservativePrice(side, ResearchFillRole.Target, rawTarget);
                string sigId = AcceptedBreakoutV2Replay.ComputeSignalId(symbol, "Donchian", TargetVariant, bar.CloseTime.Value, side);
                bool isRepeat12h = recentDecisions.Any(d => bar.CloseTime.Value - d <= TimeSpan.FromHours(12));
                decimal? barAtr = atr[i];
                decimal wickSize = buy ? Math.Max(0m, ev.Level - ev.Extreme) : Math.Max(0m, ev.Extreme - ev.Level);
                decimal barRange = bar.Bar.High.Value - bar.Bar.Low.Value;
                decimal? entryOpen = i + 1 < hourly.Count ? hourly[i + 1].Bar.Open.Value : null;
                decimal? slDistPct = entryOpen is > 0m ? Math.Abs(entryOpen.Value - sl) / entryOpen.Value * 100m : null;
                decimal? slDistAtr = entryOpen.HasValue && barAtr is > 0m ? Math.Abs(entryOpen.Value - sl) / barAtr.Value : null;

                btcRegimes.TryGetValue(bar.CloseTime.Value, out var btcReg);
                string btcTrend = btcReg.Trend ?? "Unknown";
                string btcVol = btcReg.Vol ?? "Unknown";
                string ownHtfAlign = ownHtf[i] switch
                {
                    ResearchCompressionHtf.Bull => buy ? "Aligned" : "Counter",
                    ResearchCompressionHtf.Bear => buy ? "Counter" : "Aligned",
                    ResearchCompressionHtf.Neutral => "Neutral",
                    _ => "Unknown"
                };

                var ctx = new SignalContext(
                    sigId, symbol, i, side, bar.CloseTime.Value,
                    i + 1 < hourly.Count ? hourly[i + 1].Bar.OpenTime.Value : bar.CloseTime.Value,
                    entryOpen, sl, tp, ev.Level, ev.OppositeLevel, ev.Extreme,
                    barAtr, volR[i], barRange, wickSize,
                    slDistPct, slDistAtr, pLow[i], pHigh[i],
                    btcTrend, btcVol, ownHtfAlign, isRepeat12h, consecutiveBreaks,
                    filters, tickSize);

                allRawEvents.Add(ctx);

                // Match live engine occupancy rule exactly so we audit the exact live journal signals.
                if (occupiedUntil.HasValue && bar.CloseTime.Value <= occupiedUntil.Value)
                    continue;

                recentDecisions.Add(bar.CloseTime.Value);
                if (journalById.ContainsKey(sigId))
                    matchedJournalCount++;

                journalSignalsBaseline.Add(ctx);

                // Determine baseline exit time on 1H bars for exact parity with UnifiedVariantModelEngine.
                var hourlySim = SimulateHourlyBaselineExit(hourly, i, side, sl, tp, filters, atr);
                if (hourlySim.State == "Closed" && hourlySim.ExitUtc.HasValue)
                    occupiedUntil = hourlySim.ExitUtc.Value;
                else if (hourlySim.State is "Active" or "Pending" or "Ambiguous")
                    occupiedUntil = DateTimeOffset.MaxValue;
            }
        }

        // 3. Per-trade real 1m (+1s/trades tie-break) audit for every journal baseline signal (Section 3).
        var tradeAudits = new List<DetailedTradeAudit>(journalSignalsBaseline.Count);
        var stoppedAudits = new List<(SignalContext Ctx, DetailedTradeAudit Audit)>();
        var chartPayloads = new List<SignalChartPayload>(journalSignalsBaseline.Count);
        var fundingBySymbol = input.FundingBySymbol;

        int resolvedBy1sCount = 0;
        int unresolvedSameMinuteCount = 0;

        foreach (SignalContext ctx in journalSignalsBaseline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            AuditFundingEvent[] funding = fundingBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[ctx.Symbol];

            var audit = AnalyzeSingleTrade(
                ctx, hourly, mins, input.SecondBarsByMinute, input.TradesByMinute, funding,
                out bool used1sTieBreak, out bool unresolvedTie);
            if (used1sTieBreak) resolvedBy1sCount++;
            if (unresolvedTie) unresolvedSameMinuteCount++;

            tradeAudits.Add(audit);
            if (audit.ModelState == "Closed" && audit.ModelReason == "intrabar-stop")
                stoppedAudits.Add((ctx, audit));

            // Compact chart payload (24h before signal + up to 72h after stop/entry on 1H + 1m zoom around entry/stop).
            chartPayloads.Add(BuildChartPayload(ctx, audit, hourly, mins));
        }

        // 4. Post-stop horizons (Section 4): 15m .. 72h, from ENTRY and from STOP.
        var (postStopFromEntry, postStopFromStop) = ComputePostStopHorizonsExact(stoppedAudits, input.MinutesBySymbol);
        var postStopSummary = ComputePostStopSummary(stoppedAudits);

        // 5. Hypothesis 1 — 14 Stop-Loss variants × Exp A (fixed TP) & Exp B (scaled TP), BOTH same-signals AND sequential replay!
        var stopResults = new List<StopVariantComparison>(StopVariants.Count * 2);
        var baseSameSignals = EvaluateStopSameSignals(journalSignalsBaseline, StopVariants[0], fixedOriginalTp: true, input, atrBySymbol, out _);
        foreach (StopVariantSpec spec in StopVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expASame = EvaluateStopSameSignals(journalSignalsBaseline, spec, fixedOriginalTp: true, input, atrBySymbol, out var expADeltas);
            var expASeq = EvaluateSequentialReplay(allRawEvents, EntryVariantKind.Current, spec, fixedOriginalTp: true, input, atrBySymbol);
            stopResults.Add(new(spec.Name, "ExpA-FixedTP", expASame, expASeq, expADeltas));

            var expBSame = EvaluateStopSameSignals(journalSignalsBaseline, spec, fixedOriginalTp: false, input, atrBySymbol, out var expBDeltas);
            var expBSeq = EvaluateSequentialReplay(allRawEvents, EntryVariantKind.Current, spec, fixedOriginalTp: false, input, atrBySymbol);
            stopResults.Add(new(spec.Name, "ExpB-ScaledTP", expBSame, expBSeq, expBDeltas));
        }

        // 6. Hypothesis 2 — 7 strictly causal entry variants + principled combos (BOTH same-signals AND sequential replay!).
        var baselineStop = StopVariants[0];
        var entryResults = new List<EntryVariantComparison>();
        foreach (EntryVariantSpec evSpec in EntryVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var same = EvaluateEntrySameSignals(journalSignalsBaseline, tradeAudits, evSpec.Kind, baselineStop, fixedOriginalTp: true, input, atrBySymbol);
            var seq = EvaluateSequentialReplay(allRawEvents, evSpec.Kind, baselineStop, fixedOriginalTp: true, input, atrBySymbol);
            entryResults.Add(new(evSpec.Name, evSpec.Name, baselineStop.Name, same, seq));
        }
        foreach (ComboVariantSpec combo in ComboVariants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var same = EvaluateEntrySameSignals(journalSignalsBaseline, tradeAudits, combo.EntryKind, combo.StopSpec, fixedOriginalTp: true, input, atrBySymbol);
            var seq = EvaluateSequentialReplay(allRawEvents, combo.EntryKind, combo.StopSpec, fixedOriginalTp: true, input, atrBySymbol);
            entryResults.Add(new(combo.Name, combo.EntryKind.ToString(), combo.StopSpec.Name, same, seq));
        }

        // 7. Hypothesis 3 — Direction quality independent of SL/TP (Section 7).
        var directionQuality = ComputeDirectionQuality(journalSignalsBaseline, input, atrBySymbol, dataStart, dataEnd, cancellationToken);

        // 8. Market regime breakdown (Section 8).
        var marketRegimes = ComputeMarketRegimes(journalSignalsBaseline, tradeAudits, volRatioBySymbol, atrBySymbol);

        // 9. Stability checks (Section 11): Nov vs Dec, Period-H1 vs Period-H2, LOSO, 7d block bootstrap on baseline.
        var stability = ComputeStabilityChecks(baseSameSignals, dataStart, dataEnd);

        // 10. Control case AAVEUSDT 2026-12-29 01:00 UTC & 03:00 UTC (Section 9).
        var controlCases = BuildAaveControlCases(allRawEvents, tradeAudits, input, atrBySymbol);

        return new(
            AuditVersion,
            TargetVariant,
            dataStart,
            dataEnd,
            symbols.Length,
            totalSignalsInJournal,
            journalSignalsBaseline.Count,
            matchedJournalCount,
            stoppedAudits.Count,
            resolvedBy1sCount,
            unresolvedSameMinuteCount,
            dataIntegrity,
            tradeAudits,
            postStopSummary,
            postStopFromEntry,
            postStopFromStop,
            stopResults,
            entryResults,
            directionQuality,
            marketRegimes,
            stability,
            controlCases,
            chartPayloads);
    }

    private static SymbolDataIntegrity VerifyMinuteVsHourly(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        AuditMinuteBar[] mins)
    {
        if (mins.Length == 0)
            return new(symbol, hourly.Count, 0, 0, 0, hourly.Count * 60, 0m, false);

        var byHour = new Dictionary<long, List<AuditMinuteBar>>(hourly.Count);
        foreach (AuditMinuteBar m in mins)
        {
            long hKey = (m.OpenMs / HourMs) * HourMs;
            if (!byHour.TryGetValue(hKey, out var list))
            {
                list = [];
                byHour[hKey] = list;
            }
            list.Add(m);
        }

        int matched = 0, exact = 0, missingMinutes = 0;
        decimal maxCloseDiffPct = 0m;
        foreach (ScreenerBar h in hourly)
        {
            long hKey = h.Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            if (!byHour.TryGetValue(hKey, out var list))
            {
                missingMinutes += 60;
                continue;
            }
            matched++;
            missingMinutes += Math.Max(0, 60 - list.Count);
            decimal o = list[0].Open;
            decimal hi = list.Max(static x => x.High);
            decimal lo = list.Min(static x => x.Low);
            decimal c = list[^1].Close;
            if (o == h.Bar.Open.Value && hi == h.Bar.High.Value && lo == h.Bar.Low.Value && c == h.Close.Value)
                exact++;
            if (h.Close.Value > 0m)
            {
                decimal diff = Math.Abs(c - h.Close.Value) / h.Close.Value * 100m;
                if (diff > maxCloseDiffPct) maxCloseDiffPct = diff;
            }
        }

        return new(symbol, hourly.Count, mins.Length, matched, exact, missingMinutes, maxCloseDiffPct, matched > 0);
    }

    private static (string State, DateTimeOffset? ExitUtc) SimulateHourlyBaselineExit(
        IReadOnlyList<ScreenerBar> hourly,
        int signalIndex,
        Direction side,
        decimal stop,
        decimal tp,
        ResearchSymbolFilters filters,
        decimal?[] atr)
    {
        if (signalIndex + 1 >= hourly.Count)
            return ("Pending", null);

        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        int first = signalIndex + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m || tp <= 0m || Sign(tp - entry) <= 0m)
            return ("Rejected", null);

        for (int i = first; i < hourly.Count; i++)
        {
            Bar b = hourly[i].Bar;
            if (Sign(b.Open.Value - stop) <= 0m)
                return ("Closed", b.OpenTime.Value);
            if (Sign(b.Open.Value - tp) >= 0m)
                return ("Closed", b.OpenTime.Value);
            decimal adv = buy ? b.Low.Value : b.High.Value;
            decimal fav = buy ? b.High.Value : b.Low.Value;
            bool hs = Sign(adv - stop) <= 0m;
            bool ht = Sign(fav - tp) >= 0m;
            if (hs && ht) return ("Ambiguous", null);
            if (hs) return ("Closed", b.CloseTime.Value);
            if (ht) return ("Closed", b.CloseTime.Value);
            if (i + 1 - first >= PrizrakComparison.MaximumHours)
                return i + 1 < hourly.Count ? ("Closed", hourly[i + 1].Bar.OpenTime.Value) : ("Active", null);
        }
        return ("Active", null);
    }

    private static DetailedTradeAudit AnalyzeSingleTrade(
        SignalContext ctx,
        IReadOnlyList<ScreenerBar> hourly,
        AuditMinuteBar[] mins,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? secondBarsByMinute,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditTradeTick[]>? tradesByMinute,
        AuditFundingEvent[] funding,
        out bool used1sTieBreak,
        out bool unresolvedTie)
    {
        used1sTieBreak = false;
        unresolvedTie = false;

        // Reproduce exact hourly model outcome first (for parity with Desktop journal).
        var hourlyTrades = FailedBreakoutV2Replay.EvaluateSymbol(
            ctx.Symbol, hourly.Take(Math.Min(hourly.Count, ctx.SignalBarIndex + 99)).ToArray(),
            new FailedBreakoutV2Policy(TargetVariant, null, null, null, null, null, null),
            CancellationToken.None);
        FailedBreakoutV2Trade? modelTrade = hourlyTrades.FirstOrDefault(t => t.SignalId == ctx.SignalId);

        bool buy = ctx.Side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;

        decimal entry = ctx.EntryPrice ?? 0m;
        decimal sl = ctx.InitialStop;
        decimal tp = ctx.InitialTarget;
        decimal riskAbs = Math.Abs(entry - sl);
        decimal riskPct = entry > 0m ? riskAbs / entry * 100m : 0m;
        decimal tpDistPct = entry > 0m ? Math.Abs(tp - entry) / entry * 100m : 0m;
        decimal plannedRr = riskAbs > 0m ? Math.Abs(tp - entry) / riskAbs : 0m;
        decimal atrVal = ctx.BarAtr ?? 0m;

        long entryMs = ctx.EntryUtc.ToUnixTimeMilliseconds();
        long end72EntryMs = entryMs + SeventyTwoHoursMs;
        int startIdx = LowerBound(mins, entryMs);

        long? firstSlMs = null;
        long? firstTpMs = null;
        string touchOrder = "none";

        decimal maxFav72 = 0m, maxAdv72 = 0m;
        decimal mfeToExit = 0m, maeToExit = 0m;
        decimal maxBeyondStopPct = 0m;
        decimal? postStopMin = null, postStopMax = null;
        decimal? timeToEntryAfterStopMin = null;
        decimal? timeToProfitAfterStopMin = null;
        decimal? timeToTpAfterStopMin = null;
        decimal? hindsightMinSurvivingStopPct = null;
        decimal? hindsightMinSurvivingStopR = null;
        decimal maxAdverseBeforeFirstTp = 0m;
        bool reachedTpWithin72 = false;
        long lastMinMs = mins.Length > 0 ? mins[^1].OpenMs + MinuteMs : 0L;
        bool complete72FromEntry = lastMinMs >= end72EntryMs && startIdx < mins.Length;

        var costs = FourHourSignalEngine.GetCosts;
        decimal roundTripCostPct = (costs.FeeRateFor(ResearchFillRole.Entry) + costs.FeeRateFor(ResearchFillRole.Stop)) * 100m + 0.06m;

        // Track up to max(entry + 72h, stop + 72h).
        long stopDeadlineMs = long.MaxValue;
        decimal curAdvBeforeTp = 0m;

        for (int idx = startIdx; idx < mins.Length; idx++)
        {
            AuditMinuteBar m = mins[idx];
            if (m.OpenMs >= Math.Max(end72EntryMs, firstSlMs.HasValue ? firstSlMs.Value + SeventyTwoHoursMs : end72EntryMs))
                break;

            decimal favPx = buy ? m.High : m.Low;
            decimal advPx = buy ? m.Low : m.High;
            decimal favPct = entry > 0m ? Sign(favPx - entry) / entry * 100m : 0m;
            decimal advPct = entry > 0m ? Sign(advPx - entry) / entry * 100m : 0m;

            if (m.OpenMs < end72EntryMs)
            {
                if (favPct > maxFav72) maxFav72 = favPct;
                if (advPct < maxAdv72) maxAdv72 = advPct;
            }

            bool hitSl = entry > 0m && Sign(advPx - sl) <= 0m;
            bool hitTp = entry > 0m && Sign(favPx - tp) >= 0m;

            if (firstSlMs is null && firstTpMs is null && hitSl && hitTp)
            {
                string order = ResolveIntraMinuteOrder(ctx.Symbol, m.OpenMs, buy, sl, tp, secondBarsByMinute, tradesByMinute, out bool used1s);
                if (used1s) used1sTieBreak = true;
                else unresolvedTie = true;
                if (order == "sl-first")
                {
                    firstSlMs = m.OpenMs;
                    touchOrder = "sl-first-1s";
                }
                else if (order == "tp-first")
                {
                    firstTpMs = m.OpenMs;
                    touchOrder = "tp-first-1s";
                }
                else
                {
                    // Conservative worst-case for stop audit parity, explicitly flagged!
                    firstSlMs = m.OpenMs;
                    touchOrder = "same-minute-unresolved-assumed-sl";
                }
            }
            else
            {
                if (firstSlMs is null && hitSl)
                {
                    firstSlMs = m.OpenMs;
                    if (firstTpMs is null) touchOrder = "sl-first";
                }
                if (firstTpMs is null && hitTp)
                {
                    firstTpMs = m.OpenMs;
                    reachedTpWithin72 = m.OpenMs < end72EntryMs;
                    maxAdverseBeforeFirstTp = curAdvBeforeTp;
                    if (firstSlMs is null) touchOrder = "tp-first";
                }
            }

            if (firstTpMs is null && advPct < curAdvBeforeTp)
                curAdvBeforeTp = advPct;
            if (firstSlMs is null && firstTpMs is null && m.OpenMs < end72EntryMs)
            {
                if (favPct > mfeToExit) mfeToExit = favPct;
                if (advPct < maeToExit) maeToExit = advPct;
            }

            if (firstSlMs is { } slMs && m.OpenMs >= slMs && m.OpenMs < slMs + SeventyTwoHoursMs)
            {
                stopDeadlineMs = slMs + SeventyTwoHoursMs;
                decimal beyond = entry > 0m ? Math.Max(0m, Sign(sl - advPx) / entry * 100m) : 0m;
                if (beyond > maxBeyondStopPct) maxBeyondStopPct = beyond;
                postStopMin = postStopMin.HasValue ? Math.Min(postStopMin.Value, m.Low) : m.Low;
                postStopMax = postStopMax.HasValue ? Math.Max(postStopMax.Value, m.High) : m.High;

                if (m.OpenMs > slMs)
                {
                    decimal elapsedMin = (m.OpenMs - slMs) / (decimal)MinuteMs;
                    if (timeToEntryAfterStopMin is null && Sign(favPx - entry) >= 0m)
                        timeToEntryAfterStopMin = elapsedMin;
                    if (timeToProfitAfterStopMin is null && favPct >= roundTripCostPct)
                        timeToProfitAfterStopMin = elapsedMin;
                    if (timeToTpAfterStopMin is null && hitTp)
                        timeToTpAfterStopMin = elapsedMin;
                }
            }
            if (m.OpenMs >= stopDeadlineMs && m.OpenMs >= end72EntryMs)
                break;
        }

        if (firstTpMs.HasValue && entry > 0m && riskPct > 0m)
        {
            // Hindsight-only: deepest adverse move strictly before first TP touch (not usable live!).
            hindsightMinSurvivingStopPct = Math.Abs(Math.Min(0m, maxAdverseBeforeFirstTp));
            hindsightMinSurvivingStopR = hindsightMinSurvivingStopPct / riskPct;
        }

        bool complete72FromStop = firstSlMs.HasValue && lastMinMs >= firstSlMs.Value + SeventyTwoHoursMs;
        decimal maxBeyondStopAtr = entry > 0m && atrVal > 0m ? (maxBeyondStopPct / 100m * entry) / atrVal : 0m;
        decimal maxBeyondStopR = riskPct > 0m ? maxBeyondStopPct / riskPct : 0m;
        decimal mfe72Atr = entry > 0m && atrVal > 0m ? (maxFav72 / 100m * entry) / atrVal : 0m;
        decimal mae72Atr = entry > 0m && atrVal > 0m ? (maxAdv72 / 100m * entry) / atrVal : 0m;
        decimal mfe72R = riskPct > 0m ? maxFav72 / riskPct : 0m;
        decimal mae72R = riskPct > 0m ? maxAdv72 / riskPct : 0m;

        decimal fundingPct = 0m;
        if (modelTrade is { State: "Closed", ExitUtc: { } exUtc })
            fundingPct = ComputeFundingPct(funding, entryMs, exUtc.ToUnixTimeMilliseconds(), buy);

        return new(
            ctx.SignalId,
            ctx.Symbol,
            ctx.Side.ToString(),
            ctx.DecisionUtc,
            ctx.EntryUtc,
            entry,
            sl,
            tp,
            riskPct,
            ctx.StopDistanceAtr ?? 0m,
            tpDistPct,
            plannedRr,
            modelTrade?.State ?? "Unknown",
            modelTrade?.Reason ?? "missing",
            modelTrade?.ExitUtc,
            modelTrade?.ExitPrice,
            modelTrade?.GrossPercent,
            modelTrade?.NetPercent,
            modelTrade?.NetR,
            fundingPct,
            firstSlMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(firstSlMs.Value) : null,
            firstTpMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(firstTpMs.Value) : null,
            touchOrder,
            maxFav72, mfe72Atr, mfe72R,
            maxAdv72, mae72Atr, mae72R,
            maxBeyondStopPct, maxBeyondStopAtr, maxBeyondStopR,
            postStopMin, postStopMax,
            timeToEntryAfterStopMin, timeToProfitAfterStopMin, timeToTpAfterStopMin,
            reachedTpWithin72,
            hindsightMinSurvivingStopPct, hindsightMinSurvivingStopR,
            complete72FromEntry, complete72FromStop,
            ctx.IsRepeat12h, ctx.ConsecutiveBreakAttempts, ctx.BtcTrendLabel, ctx.BtcVolLabel,
            ctx.Own4hAlignment, ctx.VolumeRatio ?? 0m,
            ctx.BarAtr is > 0m ? ctx.BreakoutBarRange / ctx.BarAtr.Value : 0m,
            ctx.BarAtr is > 0m ? ctx.WickSize / ctx.BarAtr.Value : 0m);
    }

    private static string ResolveIntraMinuteOrder(
        string symbol,
        long minuteOpenMs,
        bool buy,
        decimal sl,
        decimal tp,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? secondBarsByMinute,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditTradeTick[]>? tradesByMinute,
        out bool usedSubMinute)
    {
        decimal Sign(decimal v) => buy ? v : -v;
        if (tradesByMinute is not null && tradesByMinute.TryGetValue((symbol, minuteOpenMs), out var ticks) && ticks.Length > 0)
        {
            foreach (AuditTradeTick tk in ticks)
            {
                if (Sign(tk.Price - sl) <= 0m) { usedSubMinute = true; return "sl-first"; }
                if (Sign(tk.Price - tp) >= 0m) { usedSubMinute = true; return "tp-first"; }
            }
        }
        if (secondBarsByMinute is not null && secondBarsByMinute.TryGetValue((symbol, minuteOpenMs), out var secs) && secs.Length > 0)
        {
            foreach (AuditSecondBar s in secs)
            {
                decimal adv = buy ? s.Low : s.High;
                decimal fav = buy ? s.High : s.Low;
                bool hs = Sign(adv - sl) <= 0m;
                bool ht = Sign(fav - tp) >= 0m;
                if (hs && ht) { usedSubMinute = false; return "unresolved"; }
                if (hs) { usedSubMinute = true; return "sl-first"; }
                if (ht) { usedSubMinute = true; return "tp-first"; }
            }
        }
        usedSubMinute = false;
        return "unresolved";
    }

    private static PostStopSummary ComputePostStopSummary(List<(SignalContext Ctx, DetailedTradeAudit Audit)> stopped)
    {
        if (stopped.Count == 0)
            return new(0, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m);

        var complete = stopped.Where(static x => x.Audit.IsComplete72hFromStop).ToArray();
        int retEntry = complete.Count(static x => x.Audit.TimeToReturnEntryAfterStopMin.HasValue);
        int hitTp = complete.Count(static x => x.Audit.TimeToOriginalTpAfterStopMin.HasValue);
        decimal[] beyondR = complete.Select(static x => x.Audit.MaxBeyondStopR).Order().ToArray();
        decimal[] beyondPct = complete.Select(static x => x.Audit.MaxBeyondStopPct).Order().ToArray();
        decimal[] tEntry = complete.Where(static x => x.Audit.TimeToReturnEntryAfterStopMin.HasValue)
            .Select(static x => x.Audit.TimeToReturnEntryAfterStopMin!.Value).Order().ToArray();
        decimal[] tTp = complete.Where(static x => x.Audit.TimeToOriginalTpAfterStopMin.HasValue)
            .Select(static x => x.Audit.TimeToOriginalTpAfterStopMin!.Value).Order().ToArray();

        return new(
            stopped.Count,
            complete.Length,
            retEntry,
            hitTp,
            complete.Length > 0 ? (decimal)retEntry / complete.Length * 100m : 0m,
            complete.Length > 0 ? (decimal)hitTp / complete.Length * 100m : 0m,
            Median(beyondR),
            Median(beyondPct),
            Median(tEntry),
            Median(tTp));
    }

    private static (List<PostStopHorizonRow> FromEntry, List<PostStopHorizonRow> FromStop) ComputePostStopHorizonsExact(
        List<(SignalContext Ctx, DetailedTradeAudit Audit)> stopped,
        IReadOnlyDictionary<string, AuditMinuteBar[]> minutesBySymbol)
    {
        var fromEntry = ComputeHorizonsForClock(stopped, minutesBySymbol, fromStop: false);
        var fromStop = ComputeHorizonsForClock(stopped, minutesBySymbol, fromStop: true);
        return (fromEntry, fromStop);
    }

    private static List<PostStopHorizonRow> ComputeHorizonsForClock(
        List<(SignalContext Ctx, DetailedTradeAudit Audit)> stopped,
        IReadOnlyDictionary<string, AuditMinuteBar[]> minutesBySymbol,
        bool fromStop)
    {
        var costs = FourHourSignalEngine.GetCosts;
        decimal rtCostPct = (costs.FeeRateFor(ResearchFillRole.Entry) + costs.FeeRateFor(ResearchFillRole.Stop)) * 100m + 0.06m;
        var rows = new List<PostStopHorizonRow>(HorizonMinutes.Length);

        foreach (int hMin in HorizonMinutes)
        {
            long hMs = hMin * MinuteMs;
            int eligible = 0, retEntry = 0, inProfit = 0, p05R = 0, p10R = 0, p20R = 0, hitTp = 0, contAdv = 0;
            var beyondBeforeRev = new List<decimal>();
            var tToEntry = new List<decimal>();

            foreach (var (ctx, audit) in stopped)
            {
                if (!audit.FirstSlTouchUtc.HasValue || !ctx.EntryPrice.HasValue || audit.RiskPercent <= 0m)
                    continue;
                AuditMinuteBar[] mins = minutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
                if (mins.Length == 0) continue;

                long originMs = fromStop ? audit.FirstSlTouchUtc.Value.ToUnixTimeMilliseconds() : ctx.EntryUtc.ToUnixTimeMilliseconds();
                long slMs = audit.FirstSlTouchUtc.Value.ToUnixTimeMilliseconds();
                long targetEndMs = originMs + hMs;
                long lastMinEnd = mins[^1].OpenMs + MinuteMs;
                if (lastMinEnd < targetEndMs)
                    continue;

                eligible++;
                bool buy = ctx.Side == Direction.Long;
                decimal Sign(decimal v) => buy ? v : -v;
                decimal entry = ctx.EntryPrice.Value;
                decimal sl = ctx.InitialStop;
                decimal tp = ctx.InitialTarget;
                decimal riskPct = audit.RiskPercent;
                long scanStart = slMs + MinuteMs;
                int startIdx = LowerBound(mins, scanStart);

                bool sawEntry = false, sawProfit = false, saw05 = false, saw10 = false, saw20 = false, sawTp = false;
                bool scannedAny = false;
                decimal maxBeyond = 0m;
                decimal lastClose = sl;
                decimal? firstEntryMin = null;

                for (int i = startIdx; i < mins.Length && mins[i].OpenMs < targetEndMs; i++)
                {
                    scannedAny = true;
                    AuditMinuteBar m = mins[i];
                    decimal favPx = buy ? m.High : m.Low;
                    decimal advPx = buy ? m.Low : m.High;
                    decimal favPct = Sign(favPx - entry) / entry * 100m;
                    decimal beyond = Math.Max(0m, Sign(sl - advPx) / entry * 100m);
                    if (!sawEntry && beyond > maxBeyond) maxBeyond = beyond;

                    if (!sawEntry && Sign(favPx - entry) >= 0m)
                    {
                        sawEntry = true;
                        firstEntryMin = (m.OpenMs - originMs) / (decimal)MinuteMs;
                    }
                    if (!sawProfit && favPct >= rtCostPct) sawProfit = true;
                    if (!saw05 && favPct >= 0.5m * riskPct) saw05 = true;
                    if (!saw10 && favPct >= 1.0m * riskPct) saw10 = true;
                    if (!saw20 && favPct >= 2.0m * riskPct) saw20 = true;
                    if (!sawTp && Sign(favPx - tp) >= 0m) sawTp = true;
                    lastClose = m.Close;
                }

                if (sawEntry)
                {
                    retEntry++;
                    beyondBeforeRev.Add(maxBeyond / riskPct);
                    if (firstEntryMin.HasValue) tToEntry.Add(firstEntryMin.Value);
                }
                if (sawProfit) inProfit++;
                if (saw05) p05R++;
                if (saw10) p10R++;
                if (saw20) p20R++;
                if (sawTp) hitTp++;
                if (scannedAny && Sign(lastClose - sl) < 0m) contAdv++;
            }

            decimal Pct(int c) => eligible > 0 ? (decimal)c / eligible * 100m : 0m;
            rows.Add(new(
                hMin, fromStop ? "FromStop" : "FromEntry", eligible,
                retEntry, inProfit, p05R, p10R, p20R, hitTp, contAdv,
                Pct(retEntry), Pct(inProfit), Pct(p05R), Pct(p10R), Pct(p20R), Pct(hitTp), Pct(contAdv),
                Median(beyondBeforeRev.Order().ToArray()),
                Median(tToEntry.Order().ToArray())));
        }

        return rows;
    }

    private static VariantMetrics EvaluateStopSameSignals(
        List<SignalContext> signals,
        StopVariantSpec spec,
        bool fixedOriginalTp,
        FailedBreakoutStopAuditInput input,
        Dictionary<string, decimal?[]> atrBySymbol,
        out StopDeltaStats deltas)
    {
        var trades = new List<SimTradeResult>(signals.Count);
        int saved = 0, worsened = 0, reStopped = 0;

        foreach (SignalContext ctx in signals)
        {
            decimal newSl = ComputeAdjustedStop(ctx, spec);
            if (!ctx.EntryPrice.HasValue || newSl <= 0m) continue;
            bool buy = ctx.Side == Direction.Long;
            decimal Sign(decimal v) => buy ? v : -v;
            decimal entry = ctx.EntryPrice.Value;
            if (Sign(entry - newSl) <= 0m) continue;

            decimal origRisk = Math.Abs(entry - ctx.InitialStop);
            decimal newRisk = Math.Abs(entry - newSl);
            decimal origRr = origRisk > 0m ? Math.Abs(ctx.InitialTarget - entry) / origRisk : 0m;
            decimal newTp = fixedOriginalTp
                ? ctx.InitialTarget
                : ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Target, entry + Sign(origRr * newRisk));

            AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            AuditFundingEvent[] funding = input.FundingBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            var res = SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, ctx.EntryUtc,
                entry, newSl, newTp, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute);
            trades.Add(res);

            if (spec.Kind != StopVariantKind.Multiplier || spec.Value != 1.00m)
            {
                var baseRes = SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, ctx.EntryUtc,
                    entry, ctx.InitialStop, ctx.InitialTarget, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute);
                if (baseRes.State == "Closed" && res.State == "Closed")
                {
                    if (baseRes.Reason.Contains("stop", StringComparison.Ordinal) && res.Reason.Contains("target", StringComparison.Ordinal))
                        saved++;
                    else if (baseRes.Reason.Contains("stop", StringComparison.Ordinal) && res.Reason.Contains("stop", StringComparison.Ordinal))
                        reStopped++;
                    if (res.NetR < baseRes.NetR)
                        worsened++;
                }
            }
        }

        deltas = new(saved, worsened, reStopped);
        return AggregateVariantMetrics(trades);
    }

    private static VariantMetrics EvaluateEntrySameSignals(
        List<SignalContext> baselineSignals,
        List<DetailedTradeAudit> baselineAudits,
        EntryVariantKind entryKind,
        StopVariantSpec stopSpec,
        bool fixedOriginalTp,
        FailedBreakoutStopAuditInput input,
        Dictionary<string, decimal?[]> atrBySymbol)
    {
        var baseById = baselineAudits.ToDictionary(static a => a.SignalId, StringComparer.Ordinal);
        var trades = new List<SimTradeResult>();
        int skipped = 0, skippedWinners = 0;
        var entryShifts = new List<decimal>();

        foreach (SignalContext ctx in baselineSignals)
        {
            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[ctx.Symbol];
            decimal?[] atr = atrBySymbol[ctx.Symbol];
            var entry = ResolveCausalEntry(ctx, hourly, atr, entryKind);
            if (entry is null)
            {
                skipped++;
                if (baseById.TryGetValue(ctx.SignalId, out var ba) && ba.ModelNetR > 0m)
                    skippedWinners++;
                continue;
            }

            bool buy = ctx.Side == Direction.Long;
            decimal Sign(decimal v) => buy ? v : -v;
            decimal entryPx = entry.Value.EntryPrice;
            decimal baseEntry = ctx.EntryPrice ?? entryPx;
            if (baseEntry > 0m)
                entryShifts.Add(Sign(entryPx - baseEntry) / baseEntry * 100m);

            decimal stopCandidate = entry.Value.OverrideStop ?? ComputeAdjustedStop(ctx with { EntryPrice = entryPx }, stopSpec);
            decimal newSl = ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Stop, stopCandidate);
            if (newSl <= 0m || Sign(entryPx - newSl) <= 0m)
            {
                skipped++;
                continue;
            }

            decimal origRisk = baseEntry > 0m ? Math.Abs(baseEntry - ctx.InitialStop) : Math.Abs(entryPx - newSl);
            decimal newRisk = Math.Abs(entryPx - newSl);
            decimal origRr = origRisk > 0m ? Math.Abs(ctx.InitialTarget - baseEntry) / origRisk : 0m;
            decimal newTp = fixedOriginalTp
                ? ctx.InitialTarget
                : ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Target, entryPx + Sign(origRr * newRisk));
            if (newTp <= 0m || Sign(newTp - entryPx) <= 0m)
            {
                skipped++;
                continue;
            }

            AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            AuditFundingEvent[] funding = input.FundingBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            trades.Add(SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, entry.Value.EntryUtc,
                entryPx, newSl, newTp, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute));
        }

        var m = AggregateVariantMetrics(trades);
        return m with
        {
            SkippedSignals = skipped,
            SkippedBaselineWinners = skippedWinners,
            AvgEntryShiftPct = entryShifts.Count > 0 ? entryShifts.Average() : 0m
        };
    }

    private static VariantMetrics EvaluateSequentialReplay(
        List<SignalContext> allRawEvents,
        EntryVariantKind entryKind,
        StopVariantSpec stopSpec,
        bool fixedOriginalTp,
        FailedBreakoutStopAuditInput input,
        Dictionary<string, decimal?[]> atrBySymbol)
    {
        var trades = new List<SimTradeResult>();
        var occupiedBySymbol = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        int skipped = 0;

        foreach (SignalContext ctx in allRawEvents.OrderBy(static c => c.DecisionUtc).ThenBy(static c => c.Symbol, StringComparer.Ordinal))
        {
            if (occupiedBySymbol.TryGetValue(ctx.Symbol, out var occ) && ctx.DecisionUtc <= occ)
                continue;

            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[ctx.Symbol];
            decimal?[] atr = atrBySymbol[ctx.Symbol];
            var entry = ResolveCausalEntry(ctx, hourly, atr, entryKind);
            if (entry is null) { skipped++; continue; }

            if (occupiedBySymbol.TryGetValue(ctx.Symbol, out occ) && entry.Value.EntryUtc <= occ)
                continue;

            bool buy = ctx.Side == Direction.Long;
            decimal Sign(decimal v) => buy ? v : -v;
            decimal entryPx = entry.Value.EntryPrice;
            decimal baseEntry = ctx.EntryPrice ?? entryPx;
            decimal stopCandidate = entry.Value.OverrideStop ?? ComputeAdjustedStop(ctx with { EntryPrice = entryPx }, stopSpec);
            decimal newSl = ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Stop, stopCandidate);
            if (newSl <= 0m || Sign(entryPx - newSl) <= 0m) { skipped++; continue; }

            decimal origRisk = baseEntry > 0m ? Math.Abs(baseEntry - ctx.InitialStop) : Math.Abs(entryPx - newSl);
            decimal newRisk = Math.Abs(entryPx - newSl);
            decimal origRr = origRisk > 0m ? Math.Abs(ctx.InitialTarget - baseEntry) / origRisk : 0m;
            decimal newTp = fixedOriginalTp
                ? ctx.InitialTarget
                : ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Target, entryPx + Sign(origRr * newRisk));
            if (newTp <= 0m || Sign(newTp - entryPx) <= 0m) { skipped++; continue; }

            AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            AuditFundingEvent[] funding = input.FundingBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
            var res = SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, entry.Value.EntryUtc,
                entryPx, newSl, newTp, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute);
            trades.Add(res);
            if (res.State == "Closed" && res.ExitUtc.HasValue)
            {
                long exitMs = res.ExitUtc.Value.ToUnixTimeMilliseconds();
                long hourCloseMs = res.Reason == "declared-time-exit-next-open" && exitMs % HourMs == 0
                    ? exitMs
                    : ((exitMs / HourMs) + 1) * HourMs;
                occupiedBySymbol[ctx.Symbol] = DateTimeOffset.FromUnixTimeMilliseconds(hourCloseMs);
            }
            else if (res.State is "Active" or "Pending" or "Ambiguous")
                occupiedBySymbol[ctx.Symbol] = DateTimeOffset.MaxValue;
        }

        return AggregateVariantMetrics(trades) with { SkippedSignals = skipped };
    }

    private static (DateTimeOffset EntryUtc, decimal EntryPrice, decimal? OverrideStop)? ResolveCausalEntry(
        SignalContext ctx,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        EntryVariantKind kind)
    {
        int i = ctx.SignalBarIndex;
        bool buy = ctx.Side == Direction.Long;
        decimal extreme = ctx.BreakoutExtreme;
        decimal level = ctx.BreakoutLevel;

        bool BrokeExtreme(Bar b) => buy ? b.Low.Value < extreme : b.High.Value > extreme;

        switch (kind)
        {
            case EntryVariantKind.Current:
                return i + 1 < hourly.Count
                    ? (hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value, null)
                    : null;

            case EntryVariantKind.Confirm1Bar:
                if (i + 2 >= hourly.Count) return null;
                Bar b1 = hourly[i + 1].Bar;
                if (BrokeExtreme(b1)) return null;
                bool ok1 = buy ? b1.Close.Value > b1.Open.Value : b1.Close.Value < b1.Open.Value;
                return ok1 ? (hourly[i + 2].Bar.OpenTime.Value, hourly[i + 2].Bar.Open.Value, null) : null;

            case EntryVariantKind.Confirm2Bars:
                if (i + 3 >= hourly.Count) return null;
                Bar c1 = hourly[i + 1].Bar;
                Bar c2 = hourly[i + 2].Bar;
                if (BrokeExtreme(c1) || BrokeExtreme(c2)) return null;
                bool ok2 = buy
                    ? c1.Close.Value > c1.Open.Value && c2.Close.Value > c2.Open.Value && c2.Close.Value > c1.Close.Value
                    : c1.Close.Value < c1.Open.Value && c2.Close.Value < c2.Open.Value && c2.Close.Value < c1.Close.Value;
                return ok2 ? (hourly[i + 3].Bar.OpenTime.Value, hourly[i + 3].Bar.Open.Value, null) : null;

            case EntryVariantKind.RetestLevel:
                for (int k = i + 1; k <= Math.Min(i + 6, hourly.Count - 2); k++)
                {
                    Bar bk = hourly[k].Bar;
                    if (BrokeExtreme(bk)) return null;
                    bool touched = buy ? bk.Low.Value <= level : bk.High.Value >= level;
                    bool closedInside = buy ? bk.Close.Value > level : bk.Close.Value < level;
                    if (touched && closedInside)
                        return (hourly[k + 1].Bar.OpenTime.Value, hourly[k + 1].Bar.Open.Value, null);
                }
                return null;

            case EntryVariantKind.ConfirmedInsideRange:
                if (i + 2 >= hourly.Count) return null;
                Bar r1 = hourly[i + 1].Bar;
                if (BrokeExtreme(r1)) return null;
                decimal buf = (atr[i] ?? 0m) * 0.25m;
                bool okInside = buy ? r1.Close.Value >= level + buf : r1.Close.Value <= level - buf;
                return okInside ? (hourly[i + 2].Bar.OpenTime.Value, hourly[i + 2].Bar.Open.Value, null) : null;

            case EntryVariantKind.LocalSwingExtreme:
                // 1-bar-right causal pivot inside k in [i, i+4], confirmed at close of k+1 -> enter at open of k+2.
                for (int k = i; k <= Math.Min(i + 4, hourly.Count - 3); k++)
                {
                    if (k - 1 < 0) continue;
                    Bar prev = hourly[k - 1].Bar;
                    Bar mid = hourly[k].Bar;
                    Bar right = hourly[k + 1].Bar;
                    bool isPivot = buy
                        ? mid.Low.Value < prev.Low.Value && mid.Low.Value < right.Low.Value
                        : mid.High.Value > prev.High.Value && mid.High.Value > right.High.Value;
                    if (isPivot)
                    {
                        decimal pvStop = buy ? mid.Low.Value - ctx.TickSize : mid.High.Value + ctx.TickSize;
                        return (hourly[k + 2].Bar.OpenTime.Value, hourly[k + 2].Bar.Open.Value, pvStop);
                    }
                }
                return null;

            case EntryVariantKind.DirectionShift:
                Bar sigBar = hourly[i].Bar;
                decimal shiftLevel = buy ? sigBar.High.Value : sigBar.Low.Value;
                for (int k = i + 1; k <= Math.Min(i + 4, hourly.Count - 2); k++)
                {
                    Bar dk = hourly[k].Bar;
                    if (BrokeExtreme(dk)) return null;
                    bool brokeShift = buy ? dk.Close.Value > shiftLevel : dk.Close.Value < shiftLevel;
                    if (brokeShift)
                        return (hourly[k + 1].Bar.OpenTime.Value, hourly[k + 1].Bar.Open.Value, null);
                }
                return null;

            default:
                return null;
        }
    }

    private static decimal ComputeAdjustedStop(SignalContext ctx, StopVariantSpec spec)
    {
        bool buy = ctx.Side == Direction.Long;
        decimal sgn = buy ? 1m : -1m;
        decimal entry = ctx.EntryPrice ?? 0m;
        decimal baseDist = Math.Abs(entry - ctx.InitialStop);
        decimal atr = ctx.BarAtr ?? 0m;

        decimal raw = spec.Kind switch
        {
            StopVariantKind.Multiplier => entry - sgn * (baseDist * spec.Value),
            StopVariantKind.ExtremeAtrBuffer => ctx.BreakoutExtreme - sgn * (atr * spec.Value),
            StopVariantKind.NearestConfirmed1hPivot => SelectPivotStop(ctx, spec.Value),
            _ => ctx.InitialStop
        };
        return ctx.Filters.ConservativePrice(ctx.Side, ResearchFillRole.Stop, raw);
    }

    private static decimal SelectPivotStop(SignalContext ctx, decimal bufAtr)
    {
        bool buy = ctx.Side == Direction.Long;
        decimal sgn = buy ? 1m : -1m;
        decimal buf = (ctx.BarAtr ?? 0m) * bufAtr;
        decimal? pivot = buy ? ctx.NearestConfirmed1hPivotLow : ctx.NearestConfirmed1hPivotHigh;
        if (pivot is not > 0m)
            return ctx.InitialStop;
        decimal pStop = pivot.Value - sgn * buf;
        // Must sit at least as far as initial stop if valid structural anchor.
        return buy ? Math.Min(ctx.InitialStop, pStop) : Math.Max(ctx.InitialStop, pStop);
    }

    private static SimTradeResult SimulateTradeOnMinutes(
        string signalId,
        string symbol,
        Direction side,
        DateTimeOffset decisionUtc,
        DateTimeOffset entryUtc,
        decimal entry,
        decimal stop,
        decimal target,
        ResearchSymbolFilters filters,
        decimal? barAtr,
        AuditMinuteBar[] mins,
        AuditFundingEvent[] funding,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? secondBarsByMinute,
        IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditTradeTick[]>? tradesByMinute)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        decimal riskPct = entry > 0m ? Math.Abs(entry - stop) / entry * 100m : 0m;
        decimal plannedRr = riskPct > 0m ? Math.Abs(target - entry) / entry * 100m / riskPct : 0m;
        if (entry <= 0m || stop <= 0m || riskPct <= 0m || target <= 0m || Sign(target - entry) <= 0m)
            return new(signalId, symbol, side.ToString(), decisionUtc, entryUtc, null, entry, stop, target, plannedRr, riskPct, 0m, 0m, 0m, 0m, 0m, "Rejected", "invalid-risk");

        var costs = FourHourSignalEngine.GetCosts;
        long entryMs = entryUtc.ToUnixTimeMilliseconds();
        long maxExitMs = entryMs + PrizrakComparison.MaximumHours * HourMs;
        int startIdx = LowerBound(mins, entryMs);

        SimTradeResult Close(long exitMs, decimal refPx, ResearchFillRole role, string reason)
        {
            decimal adverse = barAtr is > 0m
                && costs.VariableExecutionRatesFor(role, barAtr.Value, refPx) is { } rates
                ? refPx * (rates.HalfSpreadRate + rates.SlippageRate) : 0m;
            decimal execExit = filters.ConservativePrice(side, role, refPx - Sign(adverse));
            decimal fees = entry * costs.FeeRateFor(ResearchFillRole.Entry) + execExit * costs.FeeRateFor(role);
            decimal grossPct = Sign(refPx - entry) / entry * 100m;
            decimal netPct = (Sign(execExit - entry) - fees) / entry * 100m;
            decimal costPct = grossPct - netPct;
            decimal netR = netPct / riskPct;
            decimal fundPct = ComputeFundingPct(funding, entryMs, exitMs, buy);
            decimal fundR = fundPct / riskPct;
            decimal durH = (exitMs - entryMs) / (decimal)HourMs;
            return new(signalId, symbol, side.ToString(), decisionUtc, entryUtc,
                DateTimeOffset.FromUnixTimeMilliseconds(exitMs), entry, stop, target, plannedRr, riskPct,
                grossPct, netPct, netR, netR + fundR, costPct / riskPct, "Closed", reason, durH);
        }

        for (int i = startIdx; i < mins.Length; i++)
        {
            AuditMinuteBar m = mins[i];
            if (m.OpenMs >= maxExitMs)
                return Close(m.OpenMs, m.Open, ResearchFillRole.Stop, "time-exit-96h");

            if (Sign(m.Open - stop) <= 0m)
                return Close(m.OpenMs, m.Open, ResearchFillRole.Stop, "gap-through-stop");
            if (Sign(m.Open - target) >= 0m)
                return Close(m.OpenMs, target, ResearchFillRole.Target, "gap-through-target");

            decimal adv = buy ? m.Low : m.High;
            decimal fav = buy ? m.High : m.Low;
            bool hs = Sign(adv - stop) <= 0m;
            bool ht = Sign(fav - target) >= 0m;
            if (hs && ht)
            {
                string order = ResolveIntraMinuteOrder(symbol, m.OpenMs, buy, stop, target, secondBarsByMinute, tradesByMinute, out _);
                return order == "tp-first"
                    ? Close(m.OpenMs, target, ResearchFillRole.Target, "target-1s")
                    : Close(m.OpenMs, stop, ResearchFillRole.Stop, order == "sl-first" ? "stop-1s" : "stop-same-minute-conservative");
            }
            if (hs) return Close(m.OpenMs, stop, ResearchFillRole.Stop, "intrabar-stop");
            if (ht) return Close(m.OpenMs, target, ResearchFillRole.Target, "intrabar-target");
        }

        return new(signalId, symbol, side.ToString(), decisionUtc, entryUtc, null, entry, stop, target, plannedRr, riskPct, 0m, 0m, 0m, 0m, 0m, "Active", "open");
    }

    private static VariantMetrics AggregateVariantMetrics(List<SimTradeResult> trades)
    {
        // Assign simultaneous cross-symbol same-side cluster 1/N weights at DecisionUtc.
        var counts = new Dictionary<(DateTimeOffset, string), int>();
        foreach (SimTradeResult t in trades)
        {
            var key = (t.DecisionUtc, t.Side);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        var closed = trades
            .Where(static t => t.State == "Closed")
            .OrderBy(static t => t.ExitUtc ?? t.DecisionUtc)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();

        if (closed.Length == 0)
            return new(trades.Count, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0, 0, 0m);

        int wins = 0;
        decimal eqR = 0m, eqPos = 0m, eqNeg = 0m, eqPeak = 0m, eqDd = 0m, eqFundR = 0m, eqCostR = 0m;
        decimal cnR = 0m, cnPos = 0m, cnNeg = 0m, cnPeak = 0m, cnDd = 0m, cnFundR = 0m, cnW = 0m;
        decimal eqEquity = InitialEquity, eqEqPeak = InitialEquity, eqMaxEqDd = 0m;
        decimal cnEquity = InitialEquity, cnEqPeak = InitialEquity, cnMaxEqDd = 0m;
        decimal sumDur = 0m, sumRr = 0m;

        foreach (SimTradeResult t in closed)
        {
            decimal w = 1m / counts[(t.DecisionUtc, t.Side)];
            if (t.NetR > 0m) wins++;
            eqR += t.NetR;
            eqFundR += t.NetRWithFunding;
            eqCostR += t.CostDragR;
            if (t.NetR > 0m) eqPos += t.NetR; else if (t.NetR < 0m) eqNeg += -t.NetR;
            if (eqR > eqPeak) eqPeak = eqR;
            if (eqPeak - eqR > eqDd) eqDd = eqPeak - eqR;
            eqEquity = Math.Max(0m, eqEquity * (1m + RiskPerRFraction * t.NetR));
            if (eqEquity > eqEqPeak) eqEqPeak = eqEquity;
            decimal eqDDPct = eqEqPeak > 0m ? (eqEqPeak - eqEquity) / eqEqPeak * 100m : 0m;
            if (eqDDPct > eqMaxEqDd) eqMaxEqDd = eqDDPct;

            decimal wr = t.NetR * w;
            cnW += w;
            cnR += wr;
            cnFundR += t.NetRWithFunding * w;
            if (wr > 0m) cnPos += wr; else if (wr < 0m) cnNeg += -wr;
            if (cnR > cnPeak) cnPeak = cnR;
            if (cnPeak - cnR > cnDd) cnDd = cnPeak - cnR;
            cnEquity = Math.Max(0m, cnEquity * (1m + RiskPerRFraction * wr));
            if (cnEquity > cnEqPeak) cnEqPeak = cnEquity;
            decimal cnDDPct = cnEqPeak > 0m ? (cnEqPeak - cnEquity) / cnEqPeak * 100m : 0m;
            if (cnDDPct > cnMaxEqDd) cnMaxEqDd = cnDDPct;

            sumDur += t.DurationHours;
            sumRr += t.PlannedRR;
        }

        decimal wrPct = (decimal)wins / closed.Length * 100m;
        decimal eqPf = eqNeg > 0m ? eqPos / eqNeg : (eqPos > 0m ? 999m : 0m);
        decimal cnPf = cnNeg > 0m ? cnPos / cnNeg : (cnPos > 0m ? 999m : 0m);
        return new(
            trades.Count, closed.Length, wins, closed.Length - wins,
            wrPct,
            eqR, eqR / closed.Length, eqPf, eqDd,
            (eqEquity - InitialEquity) / InitialEquity * 100m,
            eqFundR, eqCostR,
            cnR, cnW > 0m ? cnR / cnW : 0m, cnPf, cnDd,
            (cnEquity - InitialEquity) / InitialEquity * 100m,
            cnFundR,
            0, 0, 0m)
        {
            AvgDurationHours = sumDur / closed.Length,
            AvgPlannedRR = sumRr / closed.Length,
            EqMaxEquityDrawdownPct = eqMaxEqDd,
            CnMaxEquityDrawdownPct = cnMaxEqDd
        };
    }

    private static DirectionQualityReport ComputeDirectionQuality(
        List<SignalContext> signals,
        FailedBreakoutStopAuditInput input,
        Dictionary<string, decimal?[]> atrBySymbol,
        DateTimeOffset dataStart,
        DateTimeOffset dataEnd,
        CancellationToken cancellationToken)
    {
        var horizons = new List<DirectionHorizonRow>(DirectionHours.Length);
        var barriers = new List<SymmetricBarrierRow>();
        var rng = new Random(BootstrapSeed);

        // Precompute random matched controls per signal (same symbol, same direction, same month).
        var controlMap = new Dictionary<string, List<(long EntryMs, decimal EntryPx, decimal Atr, decimal RiskPct)>>(StringComparer.Ordinal);
        foreach (SignalContext ctx in signals)
        {
            IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol[ctx.Symbol];
            decimal?[] atr = atrBySymbol[ctx.Symbol];
            int month = ctx.EntryUtc.UtcDateTime.Month;
            decimal riskPct = ctx.StopDistancePct ?? 1.0m;
            var eligibleIdx = new List<int>();
            for (int k = ResearchDonchian.Lookback; k < hourly.Count - 73; k++)
            {
                if (hourly[k].Bar.OpenTime.Value.UtcDateTime.Month == month && atr[k] is > 0m)
                    eligibleIdx.Add(k);
            }
            var ctrls = new List<(long, decimal, decimal, decimal)>(ControlMatchesPerSignal);
            if (eligibleIdx.Count > 0)
            {
                for (int c = 0; c < ControlMatchesPerSignal; c++)
                {
                    int k = eligibleIdx[rng.Next(eligibleIdx.Count)];
                    ctrls.Add((hourly[k].Bar.OpenTime.Value.ToUnixTimeMilliseconds(), hourly[k].Bar.Open.Value, atr[k]!.Value, riskPct));
                }
            }
            controlMap[ctx.SignalId] = ctrls;
        }

        // Direction horizons 1h..72h.
        foreach (int h in DirectionHours)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long hMs = h * HourMs;
            int sigN = 0, sigFav = 0, ctrlN = 0, ctrlFav = 0;
            var sigRetPct = new List<decimal>();
            var sigRetAtr = new List<decimal>();
            var sigInitAdv = new List<decimal>();
            var ctrlRetPct = new List<decimal>();

            foreach (SignalContext ctx in signals)
            {
                if (!ctx.EntryPrice.HasValue) continue;
                AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
                if (mins.Length == 0) continue;
                bool buy = ctx.Side == Direction.Long;
                decimal Sign(decimal v) => buy ? v : -v;
                long eMs = ctx.EntryUtc.ToUnixTimeMilliseconds();
                if (mins[^1].OpenMs + MinuteMs < eMs + hMs) continue;

                int endIdx = LowerBound(mins, eMs + hMs) - 1;
                if (endIdx < 0) continue;
                decimal retPct = Sign(mins[endIdx].Close - ctx.EntryPrice.Value) / ctx.EntryPrice.Value * 100m;
                sigN++;
                if (retPct > 0m) sigFav++;
                sigRetPct.Add(retPct);
                if (ctx.BarAtr is > 0m)
                    sigRetAtr.Add(Sign(mins[endIdx].Close - ctx.EntryPrice.Value) / ctx.BarAtr.Value);

                // Initial adverse depth before first favorable close > entry.
                int sIdx = LowerBound(mins, eMs);
                decimal initAdv = 0m;
                for (int i = sIdx; i <= endIdx; i++)
                {
                    decimal advPct = Sign((buy ? mins[i].Low : mins[i].High) - ctx.EntryPrice.Value) / ctx.EntryPrice.Value * 100m;
                    if (advPct < initAdv) initAdv = advPct;
                    if (Sign(mins[i].Close - ctx.EntryPrice.Value) > 0m) break;
                }
                sigInitAdv.Add(initAdv);

                foreach (var ctrl in controlMap[ctx.SignalId])
                {
                    if (mins[^1].OpenMs + MinuteMs < ctrl.EntryMs + hMs) continue;
                    int cEnd = LowerBound(mins, ctrl.EntryMs + hMs) - 1;
                    if (cEnd < 0) continue;
                    decimal cRet = Sign(mins[cEnd].Close - ctrl.EntryPx) / ctrl.EntryPx * 100m;
                    ctrlN++;
                    if (cRet > 0m) ctrlFav++;
                    ctrlRetPct.Add(cRet);
                }
            }

            horizons.Add(new(
                h, sigN,
                sigN > 0 ? (decimal)sigFav / sigN * 100m : 0m,
                sigRetPct.Count > 0 ? sigRetPct.Average() : 0m,
                Median(sigRetPct.Order().ToArray()),
                sigRetAtr.Count > 0 ? sigRetAtr.Average() : 0m,
                sigInitAdv.Count > 0 ? sigInitAdv.Average() : 0m,
                ctrlN,
                ctrlN > 0 ? (decimal)ctrlFav / ctrlN * 100m : 0m,
                ctrlRetPct.Count > 0 ? ctrlRetPct.Average() : 0m));
        }

        // Symmetric barriers (±0.5%, ±1.0%, ±1.5%, ±2.0%, ±1ATR, ±2ATR, ±1×SL) vs matched controls.
        var barrierDefs = new List<(string Label, Func<SignalContext, decimal> DistPctFn, Func<(long EntryMs, decimal EntryPx, decimal Atr, decimal RiskPct), decimal> CtrlDistFn)>();
        foreach (decimal p in SymBarriersPct)
            barrierDefs.Add((string.Create(CultureInfo.InvariantCulture, $"±{p:0.0}%"), _ => p, _ => p));
        foreach (decimal a in SymBarriersAtr)
            barrierDefs.Add((string.Create(CultureInfo.InvariantCulture, $"±{a:0.0} ATR"),
                c => c.EntryPrice is > 0m && c.BarAtr is > 0m ? a * c.BarAtr.Value / c.EntryPrice.Value * 100m : 0m,
                ct => ct.EntryPx > 0m ? a * ct.Atr / ct.EntryPx * 100m : 0m));
        barrierDefs.Add(("±1.0×SL", c => c.StopDistancePct ?? 0m, ct => ct.RiskPct));

        foreach (var (label, sigFn, ctrlFn) in barrierDefs)
        {
            int sigWin = 0, sigLoss = 0, sigNone = 0;
            int ctrlWin = 0, ctrlLoss = 0;
            var blockDiffs = new List<(DateTimeOffset Time, double Val)>();

            foreach (SignalContext ctx in signals)
            {
                if (!ctx.EntryPrice.HasValue) continue;
                decimal dPct = sigFn(ctx);
                if (dPct <= 0m) continue;
                AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault(ctx.Symbol) ?? [];
                int outcome = EvalSymmetricBarrier(mins, ctx.EntryUtc.ToUnixTimeMilliseconds(), ctx.EntryPrice.Value, ctx.Side == Direction.Long, dPct);
                if (outcome == 1) { sigWin++; blockDiffs.Add((ctx.DecisionUtc, 1.0)); }
                else if (outcome == -1) { sigLoss++; blockDiffs.Add((ctx.DecisionUtc, 0.0)); }
                else sigNone++;

                foreach (var ctrl in controlMap[ctx.SignalId])
                {
                    decimal cd = ctrlFn(ctrl);
                    if (cd <= 0m) continue;
                    int co = EvalSymmetricBarrier(mins, ctrl.EntryMs, ctrl.EntryPx, ctx.Side == Direction.Long, cd);
                    if (co == 1) ctrlWin++;
                    else if (co == -1) ctrlLoss++;
                }
            }

            int sigRes = sigWin + sigLoss;
            int ctrlRes = ctrlWin + ctrlLoss;
            decimal sigPct = sigRes > 0 ? (decimal)sigWin / sigRes * 100m : 0m;
            decimal ctrlPct = ctrlRes > 0 ? (decimal)ctrlWin / ctrlRes * 100m : 0m;
            var boot = BootstrapRateDiff(blockDiffs, (double)(ctrlPct / 100m), dataStart, dataEnd);
            barriers.Add(new(label, sigWin, sigLoss, sigNone, sigPct, ctrlWin, ctrlLoss, ctrlPct, sigPct - ctrlPct, boot.P05, boot.P50, boot.P95, boot.ProbPos));
        }

        return new(horizons, barriers);
    }

    private static int EvalSymmetricBarrier(AuditMinuteBar[] mins, long entryMs, decimal entry, bool buy, decimal distPct)
    {
        decimal Sign(decimal v) => buy ? v : -v;
        decimal favBarrier = entry * (1m + Sign(distPct / 100m));
        decimal advBarrier = entry * (1m - Sign(distPct / 100m));
        long endMs = entryMs + SeventyTwoHoursMs;
        int sIdx = LowerBound(mins, entryMs);
        for (int i = sIdx; i < mins.Length && mins[i].OpenMs < endMs; i++)
        {
            decimal adv = buy ? mins[i].Low : mins[i].High;
            decimal fav = buy ? mins[i].High : mins[i].Low;
            bool hitAdv = Sign(adv - advBarrier) <= 0m;
            bool hitFav = Sign(fav - favBarrier) >= 0m;
            if (hitAdv && hitFav) return -1; // conservative
            if (hitAdv) return -1;
            if (hitFav) return 1;
        }
        return 0;
    }

    private static (decimal P05, decimal P50, decimal P95, decimal ProbPos) BootstrapRateDiff(
        List<(DateTimeOffset Time, double Val)> obs, double ctrlRate, DateTimeOffset start, DateTimeOffset end)
    {
        if (obs.Count == 0) return (0m, 0m, 0m, 0m);
        int blocks = Math.Max(1, (int)Math.Ceiling((end - start).TotalDays / 7.0));
        var bSum = new double[blocks];
        var bCnt = new int[blocks];
        foreach (var (t, v) in obs)
        {
            int idx = Math.Clamp((int)Math.Floor((t - start).TotalDays / 7.0), 0, blocks - 1);
            bSum[idx] += v;
            bCnt[idx]++;
        }
        var rng = new Random(BootstrapSeed);
        var samples = new double[BootstrapResamples];
        int pos = 0;
        for (int r = 0; r < BootstrapResamples; r++)
        {
            double s = 0; int n = 0;
            for (int i = 0; i < blocks; i++)
            {
                int k = rng.Next(blocks);
                s += bSum[k];
                n += bCnt[k];
            }
            double diff = (n > 0 ? s / n : 0.0) - ctrlRate;
            samples[r] = diff * 100.0;
            if (diff > 0.0) pos++;
        }
        Array.Sort(samples);
        return ((decimal)samples[(int)(0.05 * (BootstrapResamples - 1))],
                (decimal)samples[BootstrapResamples / 2],
                (decimal)samples[(int)(0.95 * (BootstrapResamples - 1))],
                (decimal)pos / BootstrapResamples * 100m);
    }

    private static List<RegimeBreakdownRow> ComputeMarketRegimes(
        List<SignalContext> signals,
        List<DetailedTradeAudit> audits,
        Dictionary<string, decimal?[]> volRatioBySymbol,
        Dictionary<string, decimal?[]> atrBySymbol)
    {
        var auditById = audits.ToDictionary(static a => a.SignalId, StringComparer.Ordinal);
        var rows = new List<RegimeBreakdownRow>();

        void AddDimension(string dim, Func<SignalContext, DetailedTradeAudit, string> keyFn)
        {
            var groups = signals
                .Select(c => (Ctx: c, Audit: auditById[c.SignalId]))
                .Where(static x => x.Audit.ModelState == "Closed" && x.Audit.ModelNetR.HasValue)
                .GroupBy(x => keyFn(x.Ctx, x.Audit), StringComparer.Ordinal)
                .OrderBy(static g => g.Key, StringComparer.Ordinal);

            foreach (var g in groups)
            {
                var items = g.ToArray();
                int wins = items.Count(static x => x.Audit.ModelNetR > 0m);
                decimal sumR = items.Sum(static x => x.Audit.ModelNetR!.Value);
                decimal posR = items.Where(static x => x.Audit.ModelNetR > 0m).Sum(static x => x.Audit.ModelNetR!.Value);
                decimal negR = items.Where(static x => x.Audit.ModelNetR < 0m).Sum(static x => -x.Audit.ModelNetR!.Value);
                int stopped = items.Count(static x => x.Audit.ModelReason == "intrabar-stop");
                int stoppedThenTp = items.Count(static x => x.Audit.ModelReason == "intrabar-stop" && x.Audit.TimeToOriginalTpAfterStopMin.HasValue);
                rows.Add(new(
                    dim, g.Key, items.Length,
                    (decimal)wins / items.Length * 100m,
                    sumR, sumR / items.Length,
                    negR > 0m ? posR / negR : (posR > 0m ? 999m : 0m),
                    stopped, stoppedThenTp,
                    stopped > 0 ? (decimal)stoppedThenTp / stopped * 100m : 0m));
            }
        }

        // 1. Direction
        AddDimension("Direction", static (c, _) => c.Side.ToString());
        // 2. Symbol
        AddDimension("Symbol", static (c, _) => c.Symbol);
        // 3. Volatility (BTC vol label)
        AddDimension("BtcVolatility", static (c, _) => c.BtcVolLabel);
        // 4. Market Trend/Range (BTC 4H)
        AddDimension("Btc4hRegime", static (c, _) => c.BtcTrendLabel);
        // 5. Own 4H alignment
        AddDimension("Own4hAlignment", static (c, _) => c.Own4hAlignment);
        // 6. Volume ratio
        AddDimension("VolumeRatio", static (c, _) => c.VolumeRatio is not decimal v ? "Unknown" : v >= 1.5m ? ">=1.5x" : v >= 1.0m ? "1.0-1.5x" : "<1.0x");
        // 7. Breakout bar size / ATR
        AddDimension("BreakoutBarSizeAtr", static (_, a) => a.BreakoutBarSizeAtr < 1.2m ? "<1.2 ATR" : a.BreakoutBarSizeAtr < 2.0m ? "1.2-2.0 ATR" : ">=2.0 ATR");
        // 8. SL distance in ATR
        AddDimension("StopDistanceAtr", static (_, a) => a.StopDistanceAtr < 0.5m ? "<0.5 ATR" : a.StopDistanceAtr < 1.0m ? "0.5-1.0 ATR" : a.StopDistanceAtr < 1.5m ? "1.0-1.5 ATR" : ">=1.5 ATR");
        // 9. UTC Time of day
        AddDimension("UtcSession6h", static (c, _) =>
        {
            int h = c.DecisionUtc.UtcDateTime.Hour;
            return h < 6 ? "00-06 UTC" : h < 12 ? "06-12 UTC" : h < 18 ? "12-18 UTC" : "18-24 UTC";
        });
        // 10. Repeat signals
        AddDimension("Repeat12h", static (c, _) => c.IsRepeat12h ? "Repeat(<=12h)" : "First");
        // 11. Wick size / ATR
        AddDimension("FalseBreakWickAtr", static (_, a) => a.WickSizeAtr < 0.5m ? "<0.5 ATR" : a.WickSizeAtr < 1.0m ? "0.5-1.0 ATR" : ">=1.0 ATR");
        // 12. Consecutive break attempts
        AddDimension("ConsecutiveAttempts", static (c, _) => c.ConsecutiveBreakAttempts <= 1 ? "1st" : "2nd+");

        return rows;
    }

    private static StabilityReport ComputeStabilityChecks(VariantMetrics baseMetrics, DateTimeOffset start, DateTimeOffset end) =>
        new(start, end, baseMetrics.EqNetR, baseMetrics.CnNetR, baseMetrics.EqProfitFactor, baseMetrics.CnProfitFactor);

    private static List<ControlCaseAudit> BuildAaveControlCases(
        List<SignalContext> allRawEvents,
        List<DetailedTradeAudit> tradeAudits,
        FailedBreakoutStopAuditInput input,
        Dictionary<string, decimal?[]> atrBySymbol)
    {
        var results = new List<ControlCaseAudit>();
        var targets = new[]
        {
            new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero),
        };
        AuditMinuteBar[] mins = input.MinutesBySymbol.GetValueOrDefault("AAVEUSDT") ?? [];
        AuditFundingEvent[] funding = input.FundingBySymbol.GetValueOrDefault("AAVEUSDT") ?? [];
        IReadOnlyList<ScreenerBar> hourly = input.HourlyBySymbol.GetValueOrDefault("AAVEUSDT") ?? [];
        decimal?[] atr = atrBySymbol.GetValueOrDefault("AAVEUSDT") ?? [];

        foreach (DateTimeOffset decUtc in targets)
        {
            SignalContext? ctx = allRawEvents.FirstOrDefault(e => e.Symbol == "AAVEUSDT" && e.Side == Direction.Short && e.DecisionUtc == decUtc);
            if (ctx is null) continue;
            DetailedTradeAudit? audit = tradeAudits.FirstOrDefault(a => a.SignalId == ctx.SignalId);

            long eMs = ctx.EntryUtc.ToUnixTimeMilliseconds();
            var stopTests = new List<ControlVariantResult>();
            foreach (StopVariantSpec spec in StopVariants)
            {
                decimal newSl = ComputeAdjustedStop(ctx, spec);
                var sim = SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, ctx.EntryUtc,
                    ctx.EntryPrice ?? 0m, newSl, ctx.InitialTarget, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute);
                stopTests.Add(new(spec.Name, newSl, ctx.InitialTarget, sim.State, sim.Reason, sim.ExitUtc, sim.NetR));
            }

            var entryTests = new List<ControlVariantResult>();
            foreach (EntryVariantSpec ev in EntryVariants)
            {
                var r = ResolveCausalEntry(ctx, hourly, atr, ev.Kind);
                if (r is null)
                {
                    entryTests.Add(new(ev.Name, ctx.InitialStop, ctx.InitialTarget, "Skipped", "condition-not-met", null, 0m));
                    continue;
                }
                decimal sl = r.Value.OverrideStop ?? ctx.InitialStop;
                var sim = SimulateTradeOnMinutes(ctx.SignalId, ctx.Symbol, ctx.Side, ctx.DecisionUtc, r.Value.EntryUtc,
                    r.Value.EntryPrice, sl, ctx.InitialTarget, ctx.Filters, ctx.BarAtr, mins, funding, input.SecondBarsByMinute, input.TradesByMinute);
                entryTests.Add(new(ev.Name, sl, ctx.InitialTarget, sim.State, sim.Reason, sim.ExitUtc, sim.NetR));
            }

            // 1m timeline window: -5m .. +4h (or available end).
            var minuteSlice = mins.Where(m => m.OpenMs >= eMs - 5 * MinuteMs && m.OpenMs <= eMs + 6 * HourMs).Take(400).ToArray();
            var secondSlice = new List<AuditSecondBar>();
            if (input.SecondBarsByMinute is not null)
            {
                foreach (var kv in input.SecondBarsByMinute.Where(k => k.Key.Symbol == "AAVEUSDT" && k.Key.MinuteOpenMs >= eMs - 2 * MinuteMs && k.Key.MinuteOpenMs <= eMs + 2 * HourMs).OrderBy(k => k.Key.MinuteOpenMs))
                    secondSlice.AddRange(kv.Value);
            }
            var tradeSlice = new List<AuditTradeTick>();
            if (input.TradesByMinute is not null)
            {
                foreach (var kv in input.TradesByMinute.Where(k => k.Key.Symbol == "AAVEUSDT" && k.Key.MinuteOpenMs >= eMs - 2 * MinuteMs && k.Key.MinuteOpenMs <= eMs + 2 * HourMs).OrderBy(k => k.Key.MinuteOpenMs))
                    tradeSlice.AddRange(kv.Value);
            }

            results.Add(new(
                ctx.SignalId, ctx.Symbol, ctx.Side.ToString(), ctx.DecisionUtc, ctx.EntryUtc,
                ctx.EntryPrice ?? 0m, ctx.InitialStop, ctx.InitialTarget,
                ctx.BreakoutLevel, ctx.BreakoutExtreme, ctx.OppositeLevel,
                audit, stopTests, entryTests, minuteSlice, secondSlice, tradeSlice));
        }

        return results;
    }

    private static SignalChartPayload BuildChartPayload(
        SignalContext ctx,
        DetailedTradeAudit audit,
        IReadOnlyList<ScreenerBar> hourly,
        AuditMinuteBar[] mins)
    {
        int iStart = Math.Max(0, ctx.SignalBarIndex - 24);
        int iEnd = Math.Min(hourly.Count - 1, ctx.SignalBarIndex + 76);
        var hCandles = new List<decimal[]>(iEnd - iStart + 1);
        for (int k = iStart; k <= iEnd; k++)
        {
            Bar b = hourly[k].Bar;
            hCandles.Add([b.OpenTime.Value.ToUnixTimeMilliseconds(), b.Open.Value, b.High.Value, b.Low.Value, b.Close.Value]);
        }

        long eMs = ctx.EntryUtc.ToUnixTimeMilliseconds();
        long zEnd = (audit.FirstSlTouchUtc?.ToUnixTimeMilliseconds() ?? eMs) + 6 * HourMs;
        int mStart = LowerBound(mins, eMs - 60 * MinuteMs);
        var mCandles = new List<decimal[]>();
        for (int k = mStart; k < mins.Length && mins[k].OpenMs <= zEnd && mCandles.Count < 480; k++)
        {
            var m = mins[k];
            mCandles.Add([m.OpenMs, m.Open, m.High, m.Low, m.Close]);
        }

        decimal sl15 = ComputeAdjustedStop(ctx, StopVariants[3]);
        decimal sl20 = ComputeAdjustedStop(ctx, StopVariants[5]);
        decimal slBuf05 = ComputeAdjustedStop(ctx, StopVariants[10]);

        return new(
            ctx.SignalId, ctx.Symbol, ctx.Side.ToString(),
            ctx.DecisionUtc.ToUnixTimeMilliseconds(),
            eMs,
            ctx.EntryPrice ?? 0m,
            ctx.InitialStop, ctx.InitialTarget,
            sl15, sl20, slBuf05,
            audit.ModelState, audit.ModelReason,
            audit.ModelExitUtc?.ToUnixTimeMilliseconds(),
            audit.ModelExitPrice,
            audit.ModelNetR,
            audit.FirstSlTouchUtc?.ToUnixTimeMilliseconds(),
            audit.FirstTpTouchUtc?.ToUnixTimeMilliseconds(),
            audit.TimeToReturnEntryAfterStopMin.HasValue && audit.FirstSlTouchUtc.HasValue
                ? audit.FirstSlTouchUtc.Value.ToUnixTimeMilliseconds() + (long)(audit.TimeToReturnEntryAfterStopMin.Value * MinuteMs) : null,
            audit.TimeToOriginalTpAfterStopMin.HasValue && audit.FirstSlTouchUtc.HasValue
                ? audit.FirstSlTouchUtc.Value.ToUnixTimeMilliseconds() + (long)(audit.TimeToOriginalTpAfterStopMin.Value * MinuteMs) : null,
            audit.Mfe72Pct, audit.Mae72Pct,
            audit.TimeToReturnEntryAfterStopMin.HasValue,
            audit.TimeToOriginalTpAfterStopMin.HasValue,
            hCandles, mCandles);
    }

    private static Dictionary<DateTimeOffset, (string Trend, string Vol)> BuildCausalBtcRegimes(
        IReadOnlyList<ScreenerBar> btcHourly,
        ResearchCompressionHtf[] btcHtf,
        decimal?[] atr)
    {
        var result = new Dictionary<DateTimeOffset, (string, string)>(btcHourly.Count);
        const int volWindow = 720;
        var volHistory = new Queue<decimal>(volWindow);
        for (int i = 0; i < btcHourly.Count; i++)
        {
            string trend = btcHtf[i] switch
            {
                ResearchCompressionHtf.Bull => "Bull",
                ResearchCompressionHtf.Bear => "Bear",
                ResearchCompressionHtf.Neutral => "Range",
                _ => "Unknown"
            };
            string vol = "Unknown";
            if (atr[i] is decimal a && btcHourly[i].Close.Value > 0m)
            {
                decimal ratio = a / btcHourly[i].Close.Value;
                if (volHistory.Count >= 168)
                {
                    decimal[] sorted = volHistory.Order().ToArray();
                    vol = ratio >= sorted[sorted.Length / 2] ? "HighVol" : "LowVol";
                }
                if (volHistory.Count == volWindow) volHistory.Dequeue();
                volHistory.Enqueue(ratio);
            }
            result[btcHourly[i].CloseTime.Value] = (trend, vol);
        }
        return result;
    }

    private static decimal?[] ComputeVolumeRatios(IReadOnlyList<ScreenerBar> bars, int lookback)
    {
        var res = new decimal?[bars.Count];
        decimal sum = 0m;
        for (int i = 0; i < bars.Count; i++)
        {
            if (i >= lookback)
            {
                decimal avg = sum / lookback;
                res[i] = avg > 0m ? bars[i].Bar.Volume.Value / avg : null;
                sum -= bars[i - lookback].Bar.Volume.Value;
            }
            sum += bars[i].Bar.Volume.Value;
        }
        return res;
    }

    private static (decimal?[] Lows, decimal?[] Highs) ComputeCausal1hPivots(IReadOnlyList<ScreenerBar> bars)
    {
        var lows = new decimal?[bars.Count];
        var highs = new decimal?[bars.Count];
        decimal? lastL = null, lastH = null;
        for (int i = 0; i < bars.Count; i++)
        {
            // Pivot at p = i - 2 confirmed strictly at bar i (2 left, 2 right).
            int p = i - 2;
            if (p >= 2)
            {
                decimal lo = bars[p].Bar.Low.Value;
                decimal hi = bars[p].Bar.High.Value;
                if (lo < bars[p - 2].Bar.Low.Value && lo < bars[p - 1].Bar.Low.Value
                    && lo < bars[p + 1].Bar.Low.Value && lo < bars[p + 2].Bar.Low.Value)
                    lastL = lo;
                if (hi > bars[p - 2].Bar.High.Value && hi > bars[p - 1].Bar.High.Value
                    && hi > bars[p + 1].Bar.High.Value && hi > bars[p + 2].Bar.High.Value)
                    lastH = hi;
            }
            lows[i] = lastL;
            highs[i] = lastH;
        }
        return (lows, highs);
    }

    private static decimal ComputeFundingPct(AuditFundingEvent[] funding, long entryMs, long exitMs, bool buy)
    {
        if (funding.Length == 0) return 0m;
        decimal sum = 0m;
        foreach (AuditFundingEvent f in funding)
        {
            if (f.FundingTimeMs <= entryMs) continue;
            if (f.FundingTimeMs > exitMs) break;
            sum += f.Rate;
        }
        return (buy ? -sum : sum) * 100m;
    }

    private static int LowerBound(AuditMinuteBar[] mins, long targetMs)
    {
        int lo = 0, hi = mins.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (mins[mid].OpenMs < targetMs) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private static decimal Median(decimal[] sorted)
    {
        if (sorted.Length == 0) return 0m;
        int m = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2m;
    }

    private sealed record SignalContext(
        string SignalId,
        string Symbol,
        int SignalBarIndex,
        Direction Side,
        DateTimeOffset DecisionUtc,
        DateTimeOffset EntryUtc,
        decimal? EntryPrice,
        decimal InitialStop,
        decimal InitialTarget,
        decimal BreakoutLevel,
        decimal OppositeLevel,
        decimal BreakoutExtreme,
        decimal? BarAtr,
        decimal? VolumeRatio,
        decimal BreakoutBarRange,
        decimal WickSize,
        decimal? StopDistancePct,
        decimal? StopDistanceAtr,
        decimal? NearestConfirmed1hPivotLow,
        decimal? NearestConfirmed1hPivotHigh,
        string BtcTrendLabel,
        string BtcVolLabel,
        string Own4hAlignment,
        bool IsRepeat12h,
        int ConsecutiveBreakAttempts,
        ResearchSymbolFilters Filters,
        decimal TickSize);
}

public enum StopVariantKind { Multiplier, ExtremeAtrBuffer, NearestConfirmed1hPivot }
public enum EntryVariantKind { Current, Confirm1Bar, Confirm2Bars, RetestLevel, ConfirmedInsideRange, LocalSwingExtreme, DirectionShift }

public sealed record StopVariantSpec(string Name, StopVariantKind Kind, decimal Value);
public sealed record EntryVariantSpec(string Name, EntryVariantKind Kind);
public sealed record ComboVariantSpec(string Name, EntryVariantKind EntryKind, StopVariantSpec StopSpec);

public sealed record AuditMinuteBar(long OpenMs, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);
public sealed record AuditSecondBar(long OpenMs, decimal Open, decimal High, decimal Low, decimal Close);
public sealed record AuditTradeTick(long TsMs, long TradeId, decimal Price, decimal Size, string Side);
public sealed record AuditFundingEvent(long FundingTimeMs, decimal Rate);
public sealed record JournalFailedBreakoutRecord(string SignalId, string Symbol, DateTimeOffset DecisionUtc, string Side, string State, string Reason, decimal? EntryPrice, decimal InitialStop, decimal? Target, decimal? NetR);

public sealed record FailedBreakoutStopAuditInput(
    IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> HourlyBySymbol,
    IReadOnlyDictionary<string, AuditMinuteBar[]> MinutesBySymbol,
    IReadOnlyDictionary<string, AuditFundingEvent[]> FundingBySymbol,
    IReadOnlyList<JournalFailedBreakoutRecord> JournalSignals,
    IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]>? SecondBarsByMinute = null,
    IReadOnlyDictionary<(string Symbol, long MinuteOpenMs), AuditTradeTick[]>? TradesByMinute = null);

public sealed record SymbolDataIntegrity(
    string Symbol, int HourlyBars, int MinuteBars, int MatchedHours, int ExactOhlcHours,
    int MissingMinutes, decimal MaxAbsCloseDiffPct, bool HasMinuteData);

public sealed record DetailedTradeAudit(
    string SignalId, string Symbol, string Side, DateTimeOffset DecisionUtc, DateTimeOffset EntryUtc,
    decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    decimal RiskPercent, decimal StopDistanceAtr, decimal TargetDistPct, decimal PlannedRR,
    string ModelState, string ModelReason, DateTimeOffset? ModelExitUtc, decimal? ModelExitPrice,
    decimal? ModelGrossPct, decimal? ModelNetPct, decimal? ModelNetR, decimal FundingPct,
    DateTimeOffset? FirstSlTouchUtc, DateTimeOffset? FirstTpTouchUtc, string TouchOrder,
    decimal Mfe72Pct, decimal Mfe72Atr, decimal Mfe72R,
    decimal Mae72Pct, decimal Mae72Atr, decimal Mae72R,
    decimal MaxBeyondStopPct, decimal MaxBeyondStopAtr, decimal MaxBeyondStopR,
    decimal? PostStopMinPrice, decimal? PostStopMaxPrice,
    decimal? TimeToReturnEntryAfterStopMin, decimal? TimeToProfitAfterStopMin, decimal? TimeToOriginalTpAfterStopMin,
    bool ReachedOriginalTpWithin72h,
    decimal? HindsightMinSurvivingStopPct, decimal? HindsightMinSurvivingStopR,
    bool IsComplete72hFromEntry, bool IsComplete72hFromStop,
    bool IsRepeat12h, int ConsecutiveBreakAttempts, string BtcTrendLabel, string BtcVolLabel,
    string Own4hAlignment, decimal VolumeRatio, decimal BreakoutBarSizeAtr, decimal WickSizeAtr);

public sealed record PostStopSummary(
    int TotalStopped, int Complete72hFromStop, int ReturnedToEntryCount, int ReachedOriginalTpCount,
    decimal ReturnedToEntryPct, decimal ReachedOriginalTpPct,
    decimal MedianBeyondStopR, decimal MedianBeyondStopPct,
    decimal MedianTimeToEntryMin, decimal MedianTimeToTpMin);

public sealed record PostStopHorizonRow(
    int HorizonMinutes, string ClockBasis, int EligibleCount,
    int ReturnedToEntry, int ReachedNetProfit, int ReachedPlus05R, int ReachedPlus1R, int ReachedPlus2R,
    int ReachedOriginalTp, int ContinuedAdverse,
    decimal ReturnedToEntryPct, decimal ReachedNetProfitPct, decimal ReachedPlus05RPct, decimal ReachedPlus1RPct, decimal ReachedPlus2RPct,
    decimal ReachedOriginalTpPct, decimal ContinuedAdversePct,
    decimal MedianBeyondStopRBeforeReversal, decimal MedianTimeToEntryMin);

public sealed record SimTradeResult(
    string SignalId, string Symbol, string Side, DateTimeOffset DecisionUtc, DateTimeOffset EntryUtc, DateTimeOffset? ExitUtc,
    decimal EntryPrice, decimal StopPrice, decimal TargetPrice, decimal PlannedRR, decimal RiskPct,
    decimal GrossPct, decimal NetPct, decimal NetR, decimal NetRWithFunding, decimal CostDragR,
    string State, string Reason, decimal DurationHours = 0m);

public sealed record StopDeltaStats(int SavedCount, int WorsenedCount, int ReStoppedCount);

public sealed record VariantMetrics(
    int TotalTrades, int ClosedTrades, int Wins, int Losses, decimal WinRatePct,
    decimal EqNetR, decimal EqExpectancyR, decimal EqProfitFactor, decimal EqMaxDrawdownR, decimal EqCompoundedReturnPct,
    decimal EqNetRWithFunding, decimal EqCostDragR,
    decimal CnNetR, decimal CnExpectancyR, decimal CnProfitFactor, decimal CnMaxDrawdownR, decimal CnCompoundedReturnPct,
    decimal CnNetRWithFunding,
    int SkippedSignals, int SkippedBaselineWinners, decimal AvgEntryShiftPct)
{
    public decimal AvgDurationHours { get; init; }
    public decimal AvgPlannedRR { get; init; }
    public decimal EqMaxEquityDrawdownPct { get; init; }
    public decimal CnMaxEquityDrawdownPct { get; init; }
}

public sealed record StopVariantComparison(
    string StopVariant, string Experiment, VariantMetrics SameSignals, VariantMetrics SequentialReplay, StopDeltaStats Deltas);

public sealed record EntryVariantComparison(
    string Label, string EntryVariant, string StopVariant, VariantMetrics SameSignals, VariantMetrics SequentialReplay);

public sealed record DirectionHorizonRow(
    int HorizonHours, int SignalCount, decimal SignalFavorablePct, decimal SignalMeanReturnPct, decimal SignalMedianReturnPct,
    decimal SignalMeanReturnAtr, decimal SignalMeanInitialAdversePct,
    int ControlCount, decimal ControlFavorablePct, decimal ControlMeanReturnPct);

public sealed record SymmetricBarrierRow(
    string BarrierLabel, int SignalWins, int SignalLosses, int SignalUnresolved, decimal SignalHitFirstPct,
    int ControlWins, int ControlLosses, decimal ControlHitFirstPct, decimal EdgeVsControlPct,
    decimal BootP05Pct, decimal BootP50Pct, decimal BootP95Pct, decimal BootProbPositivePct);

public sealed record DirectionQualityReport(
    IReadOnlyList<DirectionHorizonRow> Horizons,
    IReadOnlyList<SymmetricBarrierRow> SymmetricBarriers);

public sealed record RegimeBreakdownRow(
    string Dimension, string Bucket, int ClosedTrades, decimal WinRatePct, decimal SumR, decimal AvgR, decimal ProfitFactor,
    int StoppedCount, int StoppedThenOriginalTpCount, decimal StoppedThenTpPct);

public sealed record StabilityReport(
    DateTimeOffset DataStartUtc, DateTimeOffset DataEndUtc,
    decimal BaselineEqNetR, decimal BaselineCnNetR, decimal BaselineEqPf, decimal BaselineCnPf);

public sealed record ControlVariantResult(
    string Label, decimal StopPrice, decimal TargetPrice, string State, string Reason, DateTimeOffset? ExitUtc, decimal NetR);

public sealed record ControlCaseAudit(
    string SignalId, string Symbol, string Side, DateTimeOffset DecisionUtc, DateTimeOffset EntryUtc,
    decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    decimal BreakoutLevel, decimal BreakoutExtreme, decimal OppositeLevel,
    DetailedTradeAudit? BaselineAudit,
    IReadOnlyList<ControlVariantResult> StopVariantTests,
    IReadOnlyList<ControlVariantResult> EntryVariantTests,
    IReadOnlyList<AuditMinuteBar> MinuteSlice,
    IReadOnlyList<AuditSecondBar> SecondSlice,
    IReadOnlyList<AuditTradeTick> TradeSlice);

public sealed record SignalChartPayload(
    string SignalId, string Symbol, string Side, long DecisionMs, long EntryMs,
    decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    decimal StopX15, decimal StopX20, decimal StopBuf05Atr,
    string State, string Reason, long? ExitMs, decimal? ExitPrice, decimal? NetR,
    long? FirstSlTouchMs, long? FirstTpTouchMs, long? ReturnToEntryMs, long? PostStopTpMs,
    decimal Mfe72Pct, decimal Mae72Pct, bool ReturnedAfterStop, bool ReachedTpAfterStop,
    IReadOnlyList<decimal[]> HourlyCandles, IReadOnlyList<decimal[]> MinuteCandles);

public sealed record FailedBreakoutStopAuditReport(
    string AuditVersion, string TargetVariant,
    DateTimeOffset DataStartUtc, DateTimeOffset DataEndUtc,
    int SymbolCount, int JournalSignalsCount, int ReconstructedSignalsCount, int MatchedJournalCount,
    int StoppedCount, int ResolvedBy1sCount, int UnresolvedSameMinuteCount,
    IReadOnlyList<SymbolDataIntegrity> DataIntegrity,
    IReadOnlyList<DetailedTradeAudit> Trades,
    PostStopSummary PostStopSummary,
    IReadOnlyList<PostStopHorizonRow> PostStopFromEntry,
    IReadOnlyList<PostStopHorizonRow> PostStopFromStop,
    IReadOnlyList<StopVariantComparison> StopVariants,
    IReadOnlyList<EntryVariantComparison> EntryVariants,
    DirectionQualityReport DirectionQuality,
    IReadOnlyList<RegimeBreakdownRow> MarketRegimes,
    StabilityReport Stability,
    IReadOnlyList<ControlCaseAudit> ControlCases,
    IReadOnlyList<SignalChartPayload> ChartPayloads);
