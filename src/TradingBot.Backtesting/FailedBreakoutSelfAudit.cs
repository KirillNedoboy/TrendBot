using System.Globalization;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Independent self-audit calculations supplementing FailedBreakoutDeepResearch:
/// exact split reconciliation, 4-scenario execution cost/slippage realism audit
/// (plus empirical 1m SL-touch slippage benchmark), deduplicated AAVEUSDT control
/// attribution, and definitive 36-month OKX &amp; Binance pure-direction predictive
/// power tests with 15m/1m ambiguous-bar resolution and correlation-aware CIs.
/// </summary>
public static class FailedBreakoutSelfAudit
{
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long DayMs = 86_400_000L;
    private const int BootstrapSeed = 20261231;
    private const int BootstrapResamples = 2000;
    private const int ControlsPerSignal = 5;

    private static readonly int[] DirectionHorizonsHours = [1, 2, 4, 6, 12, 24, 48, 72];
    private static readonly decimal[] SymBarriersPct = [0.5m, 1.0m, 1.5m, 2.0m];
    private static readonly decimal[] SymBarriersAtr = [1.0m, 2.0m];

    public static SelfAuditBundle RunSelfAudit(
        DeepExchangeDataset okx36m,
        DeepExchangeDataset? okxRecent1m,
        DeepExchangeDataset? binance36m,
        DeepResearchReport baseReport,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(okx36m);
        ArgumentNullException.ThrowIfNull(baseReport);

        var okxRaw = FailedBreakoutDeepResearch.ExtractRawEvents(okx36m, ct);
        var binRaw = binance36m is not null ? FailedBreakoutDeepResearch.ExtractRawEvents(binance36m, ct) : [];

        // 1. Exact split reconciliation (Discovery + Validation + OOS + Recent == Full).
        var splitRec = new List<SplitReconciliationRow>();
        foreach (string ds in new[] { "OKX-36m", "Binance-36m" })
        {
            foreach (decimal thr in new[] { 0.00m, 1.50m })
            {
                var rows = baseReport.NaturalSlSweep.Where(r => r.Dataset == ds && r.MinSlAtr == thr).ToArray();
                var full = rows.FirstOrDefault(r => r.Split == "Full");
                if (full is null) continue;
                var d = rows.FirstOrDefault(r => r.Split == "Discovery");
                var v = rows.FirstOrDefault(r => r.Split == "Validation");
                var o = rows.FirstOrDefault(r => r.Split == "OOS");
                var rc = rows.FirstOrDefault(r => r.Split == "Recent");
                int sumN = (d?.Closed ?? 0) + (v?.Closed ?? 0) + (o?.Closed ?? 0) + (rc?.Closed ?? 0);
                decimal sumR = (d?.EqNetR ?? 0m) + (v?.EqNetR ?? 0m) + (o?.EqNetR ?? 0m) + (rc?.EqNetR ?? 0m);
                var sepRec = baseReport.NaturalSlSweep.FirstOrDefault(r => r.Dataset == "OKX-Recent58d" && r.Split == "Recent" && r.MinSlAtr == thr);
                splitRec.Add(new(ds, thr,
                    d?.Closed ?? 0, d?.EqNetR ?? 0m,
                    v?.Closed ?? 0, v?.EqNetR ?? 0m,
                    o?.Closed ?? 0, o?.EqNetR ?? 0m,
                    rc?.Closed ?? 0, rc?.EqNetR ?? 0m,
                    sumN, sumR, full.Closed, full.EqNetR,
                    sumN - full.Closed, sumR - full.EqNetR,
                    ds == "OKX-36m" ? sepRec?.Closed : null,
                    ds == "OKX-36m" ? sepRec?.EqNetR : null));
            }
        }

        // 2. 4-scenario execution cost & slippage realism audit + empirical 1m SL-touch benchmark.
        var costScenarios = new List<CostScenarioRow>();
        foreach (decimal thr in new[] { 0.00m, 1.50m })
        {
            var okxT = FailedBreakoutDeepResearch.RunBaselineSequential(okx36m, okxRaw, thr, ct);
            costScenarios.AddRange(EvaluateCostScenarios("OKX-36m", thr, okxT));
            if (binance36m is not null)
            {
                var binT = FailedBreakoutDeepResearch.RunBaselineSequential(binance36m, binRaw, thr, ct);
                costScenarios.AddRange(EvaluateCostScenarios("Binance-36m", thr, binT));
            }
        }
        var empSlip = okxRecent1m is not null ? ComputeEmpiricalSlippageBenchmark(okxRecent1m, ct) : new EmpiricalSlippageBenchmark(0, 0m, 0m, 0m, 0m, 0m, 0m);

        // 3. Deduplicated AAVEUSDT 2026-12-29 attribution (01:00Z Live, 02:00Z blocked, 03:00Z Live).
        var aaveDedup = BuildAaveDeduplicatedAttribution(baseReport.AaveControlUpdated);

        // 4. Definitive 36-month pure-direction predictive power test (OKX & Binance, Baseline & SL >= 1.50 ATR).
        var dirHorizons = new List<Direction36mHorizonRow>();
        var dirBarriers = new List<Direction36mBarrierRow>();

        var okxBaseTrades = FailedBreakoutDeepResearch.RunBaselineSequential(okx36m, okxRaw, 0.00m, ct);
        var okx15Trades = FailedBreakoutDeepResearch.RunBaselineSequential(okx36m, okxRaw, 1.50m, ct);
        Compute36mDirectionForSample(okx36m, okxBaseTrades, "OKX-36m", "Baseline", dirHorizons, dirBarriers, ct);
        Compute36mDirectionForSample(okx36m, okx15Trades, "OKX-36m", "SL>=1.5ATR", dirHorizons, dirBarriers, ct);

        if (binance36m is not null)
        {
            var binBaseTrades = FailedBreakoutDeepResearch.RunBaselineSequential(binance36m, binRaw, 0.00m, ct);
            var bin15Trades = FailedBreakoutDeepResearch.RunBaselineSequential(binance36m, binRaw, 1.50m, ct);
            Compute36mDirectionForSample(binance36m, binBaseTrades, "Binance-36m", "Baseline", dirHorizons, dirBarriers, ct);
            Compute36mDirectionForSample(binance36m, bin15Trades, "Binance-36m", "SL>=1.5ATR", dirHorizons, dirBarriers, ct);
        }

        // 5. Funding coverage verification for OKX-36m and Binance-36m.
        var fundingCov = new List<ExchangeFundingCoverageRow>();
        fundingCov.AddRange(BuildExchangeFundingCoverage("OKX-36m", okx36m));
        if (binance36m is not null)
            fundingCov.AddRange(BuildExchangeFundingCoverage("Binance-36m", binance36m));

        return new(splitRec, costScenarios, empSlip, aaveDedup, dirHorizons, dirBarriers, fundingCov);
    }

    private static List<ExchangeFundingCoverageRow> BuildExchangeFundingCoverage(string label, DeepExchangeDataset ds)
    {
        var list = new List<ExchangeFundingCoverageRow>();
        foreach (var kv in ds.HourlyBySymbol.OrderBy(static x => x.Key, StringComparer.Ordinal))
        {
            if (kv.Value.Count == 0) continue;
            var first = kv.Value[0].Bar.OpenTime.Value;
            var last = kv.Value[^1].CloseTime.Value;
            var f = ds.FundingBySymbol.GetValueOrDefault(kv.Key) ?? [];
            int expected8h = Math.Max(1, (int)((last - first).TotalHours / 8.0));
            decimal cov = (decimal)f.Length / expected8h * 100m;
            DateTimeOffset? fMin = f.Length > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(f[0].TimeMs) : null;
            DateTimeOffset? fMax = f.Length > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(f[^1].TimeMs) : null;
            list.Add(new(label, kv.Key, expected8h, f.Length, Math.Max(0, expected8h - f.Length), cov, fMin, fMax));
        }
        return list;
    }

    private static List<CostScenarioRow> EvaluateCostScenarios(string dataset, decimal minSlAtr, List<DeepTradeRecord> trades)
    {
        var closed = trades.Where(static t => t.State == "Closed" && t.ExitRefPrice.HasValue && t.RiskPct > 0m).ToArray();
        var scenarios = new (string Name, decimal EntryFeeBps, decimal EntrySlipHalfSpreadBps, bool EntryVolSlip,
            decimal TargetFeeBps, decimal TargetSlipHalfSpreadBps, bool TargetVolSlip,
            decimal StopFeeBps, decimal StopSlipHalfSpreadBps, bool StopVolSlip)[]
        {
            ("Gross-ZeroCost", 0m, 0m, false, 0m, 0m, false, 0m, 0m, false),
            ("Current-Engine(2m/5t+1.5hs+var)", 2m, 0m, false, 5m, 1.5m, true, 5m, 1.5m, true),
            ("Realistic-VIP0(5t+1.5hs+var/2mTP)", 5m, 1.5m, true, 2m, 0m, false, 5m, 1.5m, true),
            ("Optimistic-LowSlip(5t+2bp/2mTP)", 5m, 2.0m, false, 2m, 0m, false, 5m, 2.0m, false)
        };

        var rows = new List<CostScenarioRow>(scenarios.Length);
        foreach (var sc in scenarios)
        {
            decimal grossR = 0m, eFeeR = 0m, xFeeR = 0m, sprSlipR = 0m, roundR = 0m, fundR = 0m, netNoFundR = 0m;
            decimal gp = 0m, gl = 0m;
            int wins = 0;

            foreach (var t in closed)
            {
                bool isTp = t.Reason.Contains("target", StringComparison.Ordinal);
                decimal riskPct = t.RiskPct;
                decimal atrPctBps = t.SlDistAtr > 0m ? (riskPct / t.SlDistAtr) * 100m : 50m; // ATR/Price in bps
                decimal varSlipBps = 1m + 0.05m * atrPctBps;

                decimal eFee = sc.EntryFeeBps / 100m / riskPct;
                decimal eSlip = (sc.EntrySlipHalfSpreadBps + (sc.EntryVolSlip ? varSlipBps : 0m)) / 100m / riskPct;
                decimal xFee = (isTp ? sc.TargetFeeBps : sc.StopFeeBps) / 100m / riskPct;
                decimal xSlip = ((isTp ? sc.TargetSlipHalfSpreadBps : sc.StopSlipHalfSpreadBps)
                    + ((isTp ? sc.TargetVolSlip : sc.StopVolSlip) ? varSlipBps : 0m)) / 100m / riskPct;
                decimal rnd = sc.Name == "Gross-ZeroCost" ? 0m : t.Costs.RoundingR;

                decimal gr = t.Costs.GrossR;
                decimal nr = sc.Name == "Current-Engine(2m/5t+1.5hs+var)"
                    ? t.Costs.NetRNoFunding
                    : gr - eFee - xFee - eSlip - xSlip - rnd;

                grossR += gr;
                eFeeR += eFee;
                xFeeR += xFee;
                sprSlipR += eSlip + xSlip;
                roundR += rnd;
                fundR += t.Costs.FundingR;
                netNoFundR += nr;
                if (nr > 0m) { wins++; gp += nr; } else gl += -nr;
            }

            rows.Add(new(dataset, minSlAtr, sc.Name, closed.Length,
                closed.Length > 0 ? (decimal)wins / closed.Length * 100m : 0m,
                grossR, -eFeeR, -xFeeR, -sprSlipR, -roundR, fundR,
                netNoFundR, netNoFundR + fundR,
                gl > 0m ? gp / gl : (gp > 0m ? 999m : 0m)));
        }
        return rows;
    }

    private static EmpiricalSlippageBenchmark ComputeEmpiricalSlippageBenchmark(DeepExchangeDataset recent, CancellationToken ct)
    {
        var raw = FailedBreakoutDeepResearch.ExtractRawEvents(recent, ct);
        var trades = FailedBreakoutDeepResearch.RunBaselineSequential(recent, raw, 0.00m, ct);
        var slTrades = trades.Where(static t => t.State == "Closed" && t.Reason == "intrabar-stop" && t.ExitUtc.HasValue).ToArray();

        var modelBps = new List<decimal>(slTrades.Length);
        var minRangeBps = new List<decimal>(slTrades.Length);
        var overshootBps = new List<decimal>(slTrades.Length);

        foreach (var t in slTrades)
        {
            if (recent.MinuteBarsBySymbol is null || !recent.MinuteBarsBySymbol.TryGetValue(t.Symbol, out var mins)) continue;
            int idx = FailedBreakoutDeepResearch.LowerBound(mins, t.ExitUtc!.Value.ToUnixTimeMilliseconds());
            if (idx >= mins.Length) continue;
            var m = mins[idx];
            bool buy = t.Side == "Long";
            decimal adv = buy ? Math.Max(0m, t.StopPrice - m.Low) : Math.Max(0m, m.High - t.StopPrice);
            decimal rng = Math.Max(0m, m.High - m.Low);
            if (t.StopPrice <= 0m) continue;
            modelBps.Add((t.Costs.HalfSpreadR + t.Costs.SlippageR) * t.RiskPct * 100m);
            minRangeBps.Add(rng / t.StopPrice * 10_000m);
            overshootBps.Add(adv / t.StopPrice * 10_000m);
        }

        static decimal Q(List<decimal> v, double q)
        {
            if (v.Count == 0) return 0m;
            var s = v.Order().ToArray();
            return s[Math.Min(s.Length - 1, Math.Max(0, (int)Math.Round(q * (s.Length - 1))))];
        }

        return new(modelBps.Count,
            Q(modelBps, 0.50), Q(modelBps, 0.90),
            Q(minRangeBps, 0.50), Q(minRangeBps, 0.90),
            Q(overshootBps, 0.50), Q(overshootBps, 0.90));
    }

    private static List<AaveDeduplicatedRow> BuildAaveDeduplicatedAttribution(List<AaveControlUpdate> updates)
    {
        var list = new List<AaveDeduplicatedRow>();
        var seenRuleEntry = new HashSet<(string Rule, DateTimeOffset EntryUtc)>();

        foreach (var u in updates.OrderBy(static x => x.DecisionUtc))
        {
            bool admittedInLive = u.DecisionUtc.Hour is 1 or 3;
            string blockedReason = admittedInLive
                ? "admitted-live"
                : "blocked-in-live:occupied-by-01:00Z-signal-closed-at-02:00:00Z (decision<=occupiedUntil)";
            var dedupedRules = new List<AaveRuleOutcome>();
            foreach (var r in u.Rules)
            {
                if (r.EntryUtc is { } eu && !seenRuleEntry.Add((r.Rule, eu)))
                {
                    dedupedRules.Add(r with { State = "Deduplicated", Reason = $"duplicate-fill-of-earlier-signal@{eu:HH:mm}Z", NetR = 0m });
                }
                else
                {
                    dedupedRules.Add(r);
                }
            }
            list.Add(new(u.SignalId, u.DecisionUtc, admittedInLive, blockedReason, u.EntryPrice, u.InitialStop, u.InitialTarget,
                u.FirstSl1sUtc, u.FirstTp1sUtc, u.PeakHighBeforeTp, u.MinLow, dedupedRules));
        }
        return list;
    }

    private static void Compute36mDirectionForSample(
        DeepExchangeDataset ds,
        List<DeepTradeRecord> trades,
        string dataset,
        string sampleName,
        List<Direction36mHorizonRow> outHorizons,
        List<Direction36mBarrierRow> outBarriers,
        CancellationToken ct)
    {
        var closed = trades.Where(static t => t.State == "Closed" && t.EntryPrice > 0m).ToArray();
        if (closed.Length == 0) return;

        var rng = new Random(BootstrapSeed + dataset.GetHashCode(StringComparison.Ordinal) + sampleName.GetHashCode(StringComparison.Ordinal));
        var hourIdxCache = ds.HourlyBySymbol.ToDictionary(
            static kv => kv.Key,
            static kv =>
            {
                var d = new Dictionary<DateTimeOffset, int>(kv.Value.Count);
                for (int i = 0; i < kv.Value.Count; i++) d[kv.Value[i].Bar.OpenTime.Value] = i;
                return d;
            }, StringComparer.Ordinal);
        var atrCache = ds.HourlyBySymbol.ToDictionary(
            static kv => kv.Key,
            static kv => SignalNetHoldingEvaluator.ComputeCausalRmaAtr(kv.Value),
            StringComparer.Ordinal);

        // Pre-match 5 random control entries per signal (same symbol, same side, same calendar year-month).
        var byMonthBySym = new Dictionary<(string Sym, int YM), List<int>>();
        foreach (var sym in ds.HourlyBySymbol.Keys)
        {
            var h = ds.HourlyBySymbol[sym];
            var a = atrCache[sym];
            for (int i = ResearchDonchian.Lookback; i < h.Count - 73; i++)
            {
                if (a[i] is not > 0m) continue;
                int ym = h[i].Bar.OpenTime.Value.UtcDateTime.Year * 100 + h[i].Bar.OpenTime.Value.UtcDateTime.Month;
                var key = (sym, ym);
                if (!byMonthBySym.TryGetValue(key, out var idxs)) byMonthBySym[key] = idxs = [];
                idxs.Add(i);
            }
        }

        var controls = new int[closed.Length][];
        var sigIdx = new int[closed.Length];
        for (int s = 0; s < closed.Length; s++)
        {
            var t = closed[s];
            sigIdx[s] = hourIdxCache[t.Symbol].GetValueOrDefault(t.EntryUtc, -1);
            int ym = t.EntryUtc.UtcDateTime.Year * 100 + t.EntryUtc.UtcDateTime.Month;
            var pool = byMonthBySym.GetValueOrDefault((t.Symbol, ym));
            var arr = new int[ControlsPerSignal];
            if (pool is { Count: > 0 })
            {
                for (int c = 0; c < ControlsPerSignal; c++)
                    arr[c] = pool[rng.Next(pool.Count)];
            }
            else Array.Fill(arr, -1);
            controls[s] = arr;
        }

        // A. 8 exact horizons: 1, 2, 4, 6, 12, 24, 48, 72h.
        foreach (int hHours in DirectionHorizonsHours)
        {
            ct.ThrowIfCancellationRequested();
            int sigN = 0, sigFav = 0, ctrlN = 0, ctrlFav = 0;
            decimal sumRetPct = 0m, sumRetAtr = 0m, sumMfePct = 0m, sumMaePct = 0m, sumInitAdvPct = 0m, sumCtrlRet = 0m;
            var rets = new List<decimal>(closed.Length);
            var revHours = new List<decimal>();
            var weeklyEdge = new Dictionary<long, (decimal SumDiff, int Count)>();

            for (int s = 0; s < closed.Length; s++)
            {
                int i = sigIdx[s];
                var t = closed[s];
                var hBars = ds.HourlyBySymbol[t.Symbol];
                if (i < 0 || i + hHours >= hBars.Count) continue;
                var atrArr = atrCache[t.Symbol];
                decimal atrVal = i > 0 && atrArr[i - 1] is > 0m ? atrArr[i - 1]!.Value : 0m;
                bool buy = t.Side == "Long";
                decimal Sign(decimal v) => buy ? v : -v;
                decimal ep = hBars[i].Bar.Open.Value;
                if (ep <= 0m) continue;

                decimal retPct = Sign(hBars[i + hHours - 1].Bar.Close.Value - ep) / ep * 100m;
                decimal mfe = 0m, mae = 0m, initAdv = 0m;
                bool sawFav = false;
                int? firstFavBar = null;
                for (int k = i; k < i + hHours; k++)
                {
                    var b = hBars[k].Bar;
                    decimal fp = Sign((buy ? b.High.Value : b.Low.Value) - ep) / ep * 100m;
                    decimal ap = Sign((buy ? b.Low.Value : b.High.Value) - ep) / ep * 100m;
                    if (fp > mfe) mfe = fp;
                    if (ap < mae) mae = ap;
                    if (!sawFav && ap < initAdv) initAdv = ap;
                    if (!sawFav && Sign(b.Close.Value - ep) > 0m) { sawFav = true; firstFavBar = k - i + 1; }
                }

                sigN++;
                if (retPct > 0m) sigFav++;
                sumRetPct += retPct;
                if (atrVal > 0m) sumRetAtr += (Sign(hBars[i + hHours - 1].Bar.Close.Value - ep) / atrVal);
                sumMfePct += mfe; sumMaePct += mae; sumInitAdvPct += initAdv;
                rets.Add(retPct);
                if (firstFavBar.HasValue) revHours.Add(firstFavBar.Value);

                decimal cSum = 0m; int cCnt = 0;
                foreach (int ci in controls[s])
                {
                    if (ci < 0 || ci + hHours >= hBars.Count) continue;
                    decimal cep = hBars[ci].Bar.Open.Value;
                    if (cep <= 0m) continue;
                    decimal cr = Sign(hBars[ci + hHours - 1].Bar.Close.Value - cep) / cep * 100m;
                    ctrlN++; if (cr > 0m) ctrlFav++;
                    sumCtrlRet += cr;
                    cSum += cr; cCnt++;
                }
                if (cCnt > 0)
                {
                    long wk = t.EntryUtc.ToUnixTimeMilliseconds() / (7L * DayMs);
                    var prev = weeklyEdge.GetValueOrDefault(wk);
                    weeklyEdge[wk] = (prev.SumDiff + (retPct - cSum / cCnt), prev.Count + 1);
                }
            }

            rets.Sort(); revHours.Sort();
            var (tStat, ciLo, ciHi) = WeeklyClusterStats(weeklyEdge);
            outHorizons.Add(new(dataset, sampleName, hHours, sigN,
                sigN > 0 ? (decimal)sigFav / sigN * 100m : 0m,
                sigN > 0 ? sumRetPct / sigN : 0m,
                rets.Count > 0 ? rets[rets.Count / 2] : 0m,
                sigN > 0 ? sumRetAtr / sigN : 0m,
                sigN > 0 ? sumMfePct / sigN : 0m,
                sigN > 0 ? sumMaePct / sigN : 0m,
                sigN > 0 ? sumInitAdvPct / sigN : 0m,
                revHours.Count > 0 ? revHours[revHours.Count / 2] : 0m,
                ctrlN,
                ctrlN > 0 ? (decimal)ctrlFav / ctrlN * 100m : 0m,
                ctrlN > 0 ? sumCtrlRet / ctrlN : 0m,
                (sigN > 0 ? (decimal)sigFav / sigN * 100m : 0m) - (ctrlN > 0 ? (decimal)ctrlFav / ctrlN * 100m : 0m),
                tStat, ciLo, ciHi));
        }

        // B. 7 symmetric barriers with 15m/1m sub-bar resolution on ambiguous 1H bars!
        var barrierDefs = new List<(string Label, Func<DeepTradeRecord, decimal, decimal> DistPct)>();
        foreach (decimal p in SymBarriersPct) barrierDefs.Add((string.Create(CultureInfo.InvariantCulture, $"±{p:0.0}%"), (_, _) => p));
        foreach (decimal a in SymBarriersAtr) barrierDefs.Add((string.Create(CultureInfo.InvariantCulture, $"±{a:0.0} ATR"), (t, atrP) => a * atrP));
        barrierDefs.Add(("±1.0×SL", (t, _) => t.RiskPct));

        foreach (var (label, distFn) in barrierDefs)
        {
            ct.ThrowIfCancellationRequested();
            int sWin = 0, sLoss = 0, sAmb = 0, sNone = 0, sResSub = 0;
            int cWin = 0, cLoss = 0, cAmb = 0;
            var wkBlocks = new Dictionary<long, (int SWin, int STot, int CWin, int CTot)>();

            for (int s = 0; s < closed.Length; s++)
            {
                int i = sigIdx[s];
                var t = closed[s];
                var hBars = ds.HourlyBySymbol[t.Symbol];
                if (i < 0 || i + 72 >= hBars.Count) continue;
                var atrArr = atrCache[t.Symbol];
                decimal ep = hBars[i].Bar.Open.Value;
                decimal atrPct = i > 0 && atrArr[i - 1] is > 0m && ep > 0m ? atrArr[i - 1]!.Value / ep * 100m : 0m;
                decimal dPct = distFn(t, atrPct);
                if (dPct <= 0m) continue;
                bool buy = t.Side == "Long";
                var sub = ds.MinuteBarsBySymbol?.GetValueOrDefault(t.Symbol) ?? ds.SubBars15mBySymbol?.GetValueOrDefault(t.Symbol);

                int res = FirstBarrierOutcome(hBars, sub, i, 72, buy, ep, dPct, out bool usedSub);
                if (usedSub) sResSub++;
                long wk = t.EntryUtc.ToUnixTimeMilliseconds() / (7L * DayMs);
                var wb = wkBlocks.GetValueOrDefault(wk);
                if (res == 1) { sWin++; wb.SWin++; wb.STot++; }
                else if (res == -1) { sLoss++; wb.STot++; }
                else if (res == 2) sAmb++;
                else sNone++;

                foreach (int ci in controls[s])
                {
                    if (ci < 0 || ci + 72 >= hBars.Count) continue;
                    decimal cep = hBars[ci].Bar.Open.Value;
                    decimal cAtrPct = ci > 0 && atrArr[ci - 1] is > 0m && cep > 0m ? atrArr[ci - 1]!.Value / cep * 100m : atrPct;
                    decimal cd = distFn(t, cAtrPct);
                    if (cd <= 0m) continue;
                    int cr = FirstBarrierOutcome(hBars, sub, ci, 72, buy, cep, cd, out _);
                    if (cr == 1) { cWin++; wb.CWin++; wb.CTot++; }
                    else if (cr == -1) { cLoss++; wb.CTot++; }
                    else if (cr == 2) cAmb++;
                }
                wkBlocks[wk] = wb;
            }

            int sTot = sWin + sLoss;
            int cTot = cWin + cLoss;
            decimal sPct = sTot > 0 ? (decimal)sWin / sTot * 100m : 0m;
            decimal cPct = cTot > 0 ? (decimal)cWin / cTot * 100m : 0m;

            // 7-day block bootstrap for barrier edge (2000 resamples).
            var blks = wkBlocks.Values.Where(static b => b.STot > 0 && b.CTot > 0).ToArray();
            var boot = new decimal[BootstrapResamples];
            int pos = 0;
            if (blks.Length > 0)
            {
                for (int b = 0; b < BootstrapResamples; b++)
                {
                    int bsw = 0, bst = 0, bcw = 0, bct = 0;
                    for (int k = 0; k < blks.Length; k++)
                    {
                        var x = blks[rng.Next(blks.Length)];
                        bsw += x.SWin; bst += x.STot; bcw += x.CWin; bct += x.CTot;
                    }
                    decimal e = (bst > 0 ? (decimal)bsw / bst * 100m : 0m) - (bct > 0 ? (decimal)bcw / bct * 100m : 0m);
                    boot[b] = e;
                    if (e > 0m) pos++;
                }
                Array.Sort(boot);
            }

            outBarriers.Add(new(dataset, sampleName, label, sWin, sLoss, sAmb, sNone, sResSub,
                sPct, cWin, cLoss, cAmb, cPct, sPct - cPct,
                blks.Length > 0 ? boot[(int)(0.025 * (BootstrapResamples - 1))] : 0m,
                blks.Length > 0 ? boot[BootstrapResamples / 2] : 0m,
                blks.Length > 0 ? boot[(int)(0.975 * (BootstrapResamples - 1))] : 0m,
                blks.Length > 0 ? (decimal)pos / BootstrapResamples * 100m : 0m));
        }
    }

    private static int FirstBarrierOutcome(
        IReadOnlyList<ScreenerBar> hBars, DeepBar[]? subBars, int startIdx, int maxHours, bool buy, decimal entry, decimal distPct, out bool resolvedBySub)
    {
        resolvedBySub = false;
        decimal Sign(decimal v) => buy ? v : -v;
        decimal up = entry * (1m + Sign(distPct / 100m));
        decimal dn = entry * (1m - Sign(distPct / 100m));

        for (int k = startIdx; k < startIdx + maxHours && k < hBars.Count; k++)
        {
            Bar b = hBars[k].Bar;
            bool hitWin = Sign((buy ? b.High.Value : b.Low.Value) - up) >= 0m;
            bool hitLoss = Sign((buy ? b.Low.Value : b.High.Value) - dn) <= 0m;
            if (hitWin && hitLoss)
            {
                if (subBars is { Length: > 0 })
                {
                    long hStart = b.OpenTime.Value.ToUnixTimeMilliseconds();
                    long hEnd = b.CloseTime.Value.ToUnixTimeMilliseconds();
                    int si = FailedBreakoutDeepResearch.LowerBound(subBars, hStart);
                    for (int m = si; m < subBars.Length && subBars[m].OpenMs < hEnd; m++)
                    {
                        bool sw = Sign((buy ? subBars[m].High : subBars[m].Low) - up) >= 0m;
                        bool sl = Sign((buy ? subBars[m].Low : subBars[m].High) - dn) <= 0m;
                        if (sw && sl) return 2; // still ambiguous inside sub-bar
                        if (sw) { resolvedBySub = true; return 1; }
                        if (sl) { resolvedBySub = true; return -1; }
                    }
                }
                return 2; // honest unresolved ambiguous
            }
            if (hitWin) return 1;
            if (hitLoss) return -1;
        }
        return 0;
    }

    private static (decimal TStat, decimal CiLo, decimal CiHi) WeeklyClusterStats(Dictionary<long, (decimal SumDiff, int Count)> weekly)
    {
        var vals = weekly.Values.Where(static w => w.Count > 0).Select(static w => w.SumDiff / w.Count).ToArray();
        if (vals.Length < 3) return (0m, 0m, 0m);
        double mean = vals.Average(static v => (double)v);
        double varSum = vals.Sum(v => Math.Pow((double)v - mean, 2));
        double se = Math.Sqrt(varSum / (vals.Length - 1) / vals.Length);
        if (se <= 0) return (0m, (decimal)mean, (decimal)mean);
        return ((decimal)(mean / se), (decimal)(mean - 1.96 * se), (decimal)(mean + 1.96 * se));
    }
}

public sealed record SplitReconciliationRow(
    string Dataset, decimal MinSlAtr,
    int DiscN, decimal DiscR, int ValN, decimal ValR, int OosN, decimal OosR, int RecN, decimal RecR,
    int SumN, decimal SumR, int FullN, decimal FullR, int DiffN, decimal DiffR,
    int? SeparateRecent58dN, decimal? SeparateRecent58dR);

public sealed record CostScenarioRow(
    string Dataset, decimal MinSlAtr, string Scenario, int Closed, decimal WinRatePct,
    decimal GrossR, decimal EntryFeeR, decimal ExitFeeR, decimal SpreadSlipR, decimal RoundingR, decimal FundingR,
    decimal NetRNoFunding, decimal NetRWithFunding, decimal ProfitFactor);

public sealed record EmpiricalSlippageBenchmark(
    int StoppedTradesSampled, decimal ModelSlipMedianBps, decimal ModelSlipP90Bps,
    decimal Actual1mRangeMedianBps, decimal Actual1mRangeP90Bps,
    decimal ActualOvershootMedianBps, decimal ActualOvershootP90Bps);

public sealed record AaveDeduplicatedRow(
    string SignalId, DateTimeOffset DecisionUtc, bool AdmittedInLive, string LiveStatusReason,
    decimal EntryPrice, decimal InitialStop, decimal InitialTarget,
    DateTimeOffset? FirstSl1sUtc, DateTimeOffset? FirstTp1sUtc,
    decimal PeakHighBeforeTp, decimal MinLow, List<AaveRuleOutcome> Rules);

public sealed record Direction36mHorizonRow(
    string Dataset, string Sample, int HorizonHours, int SigCount, decimal SigFavPct,
    decimal SigMeanPct, decimal SigMedPct, decimal SigMeanAtr,
    decimal SigMfePct, decimal SigMaePct, decimal SigInitAdvPct, decimal MedHoursToFirstFav,
    int CtrlCount, decimal CtrlFavPct, decimal CtrlMeanPct, decimal EdgeFavPct,
    decimal WeeklyTStat, decimal EdgeMeanCi95Lo, decimal EdgeMeanCi95Hi);

public sealed record Direction36mBarrierRow(
    string Dataset, string Sample, string Barrier,
    int SigWin, int SigLoss, int SigAmb, int SigNone, int ResolvedBySubBar, decimal SigWinPct,
    int CtrlWin, int CtrlLoss, int CtrlAmb, decimal CtrlWinPct, decimal EdgePct,
    decimal BootP025Pct, decimal BootP50Pct, decimal BootP975Pct, decimal BootProbPosPct);

public sealed record ExchangeFundingCoverageRow(
    string Dataset, string Symbol, int Expected8hEvents, int ActualEvents, int MissingEvents,
    decimal CoveragePct, DateTimeOffset? FirstUtc, DateTimeOffset? LastUtc);

public sealed record SelfAuditBundle(
    List<SplitReconciliationRow> SplitReconciliation,
    List<CostScenarioRow> CostScenarios,
    EmpiricalSlippageBenchmark EmpiricalSlippage,
    List<AaveDeduplicatedRow> AaveDeduplicated,
    List<Direction36mHorizonRow> Direction36mHorizons,
    List<Direction36mBarrierRow> Direction36mBarriers,
    List<ExchangeFundingCoverageRow> FundingCoverage);
