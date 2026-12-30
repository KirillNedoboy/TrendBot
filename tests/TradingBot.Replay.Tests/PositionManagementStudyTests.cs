using TradingBot.Backtesting;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PositionManagementStudyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
    private const long MinMs = 60_000L;

    private static PmSignal MakeSignal(
        string id,
        string symbol,
        string strat,
        string side,
        DateTimeOffset decisionUtc,
        decimal entry,
        decimal sl,
        decimal? tp = null,
        PmSampleTier tier = PmSampleTier.StrictLiveBase,
        string state = "Closed",
        DateTimeOffset? exitUtc = null,
        decimal? journalNetR = null) =>
        new(
            id,
            "test",
            symbol,
            strat,
            strat,
            "1h",
            side,
            tier,
            tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew ? "Live" : "History",
            "test-proof",
            0.5,
            state,
            "test",
            tp.HasValue ? "fixed-target" : "trailing21",
            decisionUtc,
            decisionUtc,
            decisionUtc,
            decisionUtc,
            exitUtc,
            entry,
            sl,
            sl,
            tp,
            null,
            null,
            null,
            journalNetR,
            null,
            null,
            false,
            true,
            "OKX",
            []);

    private static PmBar[] BuildFlatThenPath(long startMs, decimal[] closes, decimal wickLowOffset = 0.05m, decimal wickHighOffset = 0.05m)
    {
        var bars = new PmBar[closes.Length];
        for (int i = 0; i < closes.Length; i++)
        {
            decimal prev = i == 0 ? closes[0] : closes[i - 1];
            decimal c = closes[i];
            decimal hi = Math.Max(prev, c) + wickHighOffset;
            decimal lo = Math.Min(prev, c) - wickLowOffset;
            bars[i] = new PmBar(startMs + i * MinMs, prev, hi, lo, c, 100m);
        }
        return bars;
    }

    private static PmStudyInput MakeInput(
        IReadOnlyList<PmSignal> sigs,
        IReadOnlyDictionary<string, PmBar[]> minsBySym,
        DateTimeOffset? baseCutoff = null,
        DateTimeOffset? asOf = null)
    {
        long maxClose = minsBySym.Values.Max(static arr => arr[^1].CloseMs);
        var specs = minsBySym.Keys.ToDictionary(k => k, k => new PmInstrumentSpec(k, 0.01m, 1m, 1m), StringComparer.Ordinal);
        var fund = minsBySym.Keys.ToDictionary(k => k, _ => Array.Empty<PmFunding>(), StringComparer.Ordinal);
        var secs = new Dictionary<string, IReadOnlyDictionary<long, PmSecondBar[]>>(StringComparer.Ordinal);
        DateTimeOffset resolvedAsOf = asOf ?? DateTimeOffset.FromUnixTimeMilliseconds(maxClose);
        return new PmStudyInput(
            sigs,
            [],
            minsBySym,
            fund,
            specs,
            secs,
            baseCutoff ?? new DateTimeOffset(2026, 12, 30, 9, 30, 0, TimeSpan.Zero),
            resolvedAsOf);
    }

    [Fact]
    public void BaselineSelfComparisonHasZeroLostWinnersAndZeroDelta()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        decimal[] closes = [100m, 102m, 104m, 106m, 108m, 111m, 109m, 106m, 103m, 100m];
        var mins = BuildFlatThenPath(sMs, closes, 0.05m, 0.05m);
        var s1 = MakeSignal("B1", "SOLUSDT", "accepted-close-breakout", "Long", T0, 100m, 95m, null);
        var s2 = MakeSignal("B2", "SOLUSDT", "Original Donchian Flow", "Long", T0.AddMinutes(2), 100m, 95m, 110m);

        var res = PositionManagementStudy.Run(
            MakeInput([s1, s2], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        var row = res.IndividualResults.Single(r =>
            r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == "M0_baseline");

        Assert.Equal(0, row.SavedStops);
        Assert.Equal(0, row.BeExits);
        Assert.Equal(0, row.LostWinners);
        Assert.Equal(0, row.WorsenedLosses);
        Assert.Equal(0m, row.DeltaRealizedVsBaseR);
        Assert.Equal(0m, row.DeltaEquityVsBaseR);
    }

    [Fact]
    public void AllModelsKeepMaxCumulativePositionRiskAtOrBelowOneR()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        var closes = new List<decimal>();
        for (int i = 0; i < 30; i++) closes.Add(100m + i * 0.45m); // rallies cleanly past +2.5R
        for (int i = 0; i < 30; i++) closes.Add(113.5m - i * 0.25m); // pulls back
        for (int i = 0; i < 30; i++) closes.Add(106m + i * 0.30m); // continues higher
        var mins = BuildFlatThenPath(sMs, closes.ToArray(), 0.1m, 0.1m);

        var sig1 = MakeSignal("R1", "SOLUSDT", "Original Donchian Flow", "Long", T0, 100m, 95m, 112m);
        var sig2 = MakeSignal("R2", "SOLUSDT", "Retest", "Long", T0.AddMinutes(15), 104m, 98m, null);

        var res = PositionManagementStudy.Run(
            MakeInput([sig1, sig2], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        foreach (var row in res.IndividualResults.Where(r => r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL"))
        {
            Assert.True(row.MaxPlannedRiskR <= 1.005m, $"{row.ModelId} MaxPlannedRiskR={row.MaxPlannedRiskR}");
            Assert.True(row.MaxCumulativeRiskR <= 1.005m, $"{row.ModelId} MaxCumulativeRiskR={row.MaxCumulativeRiskR}");
        }

        foreach (var row in res.UnifiedManagerResults.Where(r => r.TierLabel == "StrictLiveBase"))
        {
            Assert.True(row.MaxPlannedRiskR <= 1.005m, $"{row.ModelId} MaxPlannedRiskR={row.MaxPlannedRiskR}");
            Assert.True(row.MaxCumulativeRiskR <= 1.005m, $"{row.ModelId} MaxCumulativeRiskR={row.MaxCumulativeRiskR}");
        }
    }

    [Fact]
    public void ActivePositionSeparatesUnrealizedFromRealizedAndDoesNotInflateClosedMetrics()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        // Long entry 100, SL 95 (1R = 5). Price rises to 104 (+0.8R) and stays open — NEVER touches 1R (105) or SL (95)!
        var closes = Enumerable.Range(0, 40).Select(i => 100m + i * 0.10m).ToArray();
        var mins = BuildFlatThenPath(sMs, closes, 0.05m, 0.05m);
        var sig = MakeSignal("ACT1", "NEARUSDT", "Original Donchian Flow", "Long", T0, 100m, 95m, 110m, state: "Active");

        var res = PositionManagementStudy.Run(
            MakeInput([sig], new Dictionary<string, PmBar[]> { ["NEARUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        var partialD = res.IndividualResults.Single(r =>
            r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == "MD_atr050_25_25_50_trail");

        Assert.Equal(1, partialD.Opened);
        Assert.Equal(0, partialD.Closed);
        Assert.Equal(1, partialD.Active);
        Assert.Equal(0m, partialD.ProfitFactor);
        Assert.Equal(0m, partialD.ExpectancyR);
        Assert.Equal(0m, partialD.ClosedMaxDdR);
        Assert.True(partialD.UnrealizedR > 0m, $"Expected positive unrealized MTM, got {partialD.UnrealizedR}");
        Assert.Equal(partialD.RealizedNetR + partialD.UnrealizedR, partialD.TotalEquityR);
        // No 1R partial fill may be booked as realized profit before price reaches 1R.
        Assert.True(partialD.RealizedNetR <= 0m, $"Expected no realized profit before 1R hit, got {partialD.RealizedNetR}");
    }

    [Fact]
    public void IndividualStrategySumsMatchAllRowExactly()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        decimal[] solCloses = [100m, 99m, 98m, 97m, 95m, 94.5m, 96m, 99m, 104m, 108m];
        decimal[] ethCloses = [200m, 202m, 205m, 209m, 212m, 215m, 214m, 213m, 211m, 210m];

        var s1 = MakeSignal("S1", "SOLUSDT", "Original Donchian Flow", "Long", T0, 100m, 95m, 110m);
        var s2 = MakeSignal("S2", "ETHUSDT", "Retest", "Long", T0, 200m, 195m, 212m);

        var res = PositionManagementStudy.Run(
            MakeInput([s1, s2], new Dictionary<string, PmBar[]>
            {
                ["SOLUSDT"] = BuildFlatThenPath(sMs, solCloses, 0.05m, 0.05m),
                ["ETHUSDT"] = BuildFlatThenPath(sMs, ethCloses, 0.05m, 0.05m)
            }),
            TestContext.Current.CancellationToken);

        foreach (string modelId in new[] { "M0_baseline", "MA_atr050", "MD_atr050_25_25_50_trail" })
        {
            var allRow = res.IndividualResults.Single(r =>
                r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == modelId);
            var perStrat = res.IndividualResults.Where(r =>
                r.TierLabel == "StrictLiveBase" && r.Strategy != "ALL" && r.ModelId == modelId).ToArray();

            Assert.Equal(allRow.RealizedNetR, perStrat.Sum(static r => r.RealizedNetR));
            Assert.Equal(allRow.UnrealizedR, perStrat.Sum(static r => r.UnrealizedR));
            Assert.Equal(allRow.TotalEquityR, perStrat.Sum(static r => r.TotalEquityR));
            Assert.Equal(allRow.Closed, perStrat.Sum(static r => r.Closed));
        }
    }

    [Fact]
    public void SoftCloseWithHardCapSurvivesBriefWickAndPreservesPrefixInvariance()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        decimal[] prefix = new decimal[40];
        for (int i = 0; i < 40; i++)
            prefix[i] = i < 15 ? 96.5m : 96.5m + (i - 15) * 0.65m;
        var minsShort = BuildFlatThenPath(sMs, prefix, 0.05m, 0.05m);
        // Brief intrabar wick below initial SL 95, closes back at 95.8 well inside 15m close!
        minsShort[3] = new PmBar(sMs + 3 * MinMs, 96.5m, 96.6m, 94.6m, 95.8m, 100m);

        var minsLong = minsShort
            .Concat(BuildFlatThenPath(sMs + 40 * MinMs, Enumerable.Repeat(80m, 40).ToArray(), 0.1m, 0.1m))
            .ToArray();

        var sig = MakeSignal("SP1", "SOLUSDT", "Original Donchian Flow", "Long", T0, 100m, 95m, 110m);
        var r1 = PositionManagementStudy.Run(MakeInput([sig], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = minsShort }), TestContext.Current.CancellationToken);
        var r2 = PositionManagementStudy.Run(MakeInput([sig], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = minsLong }), TestContext.Current.CancellationToken);

        var base1 = r1.IndividualResults.Single(r => r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == "M0_baseline");
        var mf2Short = r1.IndividualResults.Single(r => r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == "MF2_15m_hard_atr050");
        var mf2Long = r2.IndividualResults.Single(r => r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == "MF2_15m_hard_atr050");

        Assert.True(base1.RealizedNetR < -0.5m, $"Baseline should stop on intrabar wick: {base1.RealizedNetR}");
        Assert.True(mf2Short.RealizedNetR > 1.0m, $"MF2 15m soft-close should survive wick and hit TP: {mf2Short.RealizedNetR}");
        Assert.Equal(1, mf2Short.SavedStops);
        Assert.Equal(mf2Short.RealizedNetR, mf2Long.RealizedNetR);
    }

    [Fact]
    public void CompletedHorizonsAndCostSensitivityAndConcentrationWork()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        // 150 minutes = 2.5h: 1h and 2h complete, 4h..72h incomplete!
        var closes = Enumerable.Range(0, 150).Select(i => 100m + i * 0.1m).ToArray();
        var mins = BuildFlatThenPath(sMs, closes, 0.05m, 0.05m);
        var s1 = MakeSignal("H1", "SOLUSDT", "Original Donchian Flow", "Long", T0, 100m, 95m, 108m);
        var s2 = MakeSignal("H2", "ETHUSDT", "Retest", "Long", T0, 100m, 95m, 112m, tier: PmSampleTier.StrictLiveNew);

        var res = PositionManagementStudy.Run(
            MakeInput([s1, s2], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins, ["ETHUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        var h1 = res.CompletedHorizons.Single(h => h.Anchor == "FromEntry" && h.Label == "1h");
        var h4 = res.CompletedHorizons.Single(h => h.Anchor == "FromEntry" && h.Label == "4h");
        Assert.Equal(2, h1.CompletedCount);
        Assert.Equal(0, h1.IncompleteCount);
        Assert.Equal(0, h4.CompletedCount);
        Assert.Equal(2, h4.IncompleteCount);

        var cost15 = res.CostSensitivityResults.Single(r =>
            r.TierLabel == "StrictLiveAll" && r.ModelId == "M0_baseline" && r.CostMultiplier == 1.5m);
        var cost20 = res.CostSensitivityResults.Single(r =>
            r.TierLabel == "StrictLiveAll" && r.ModelId == "M0_baseline" && r.CostMultiplier == 2.0m);
        Assert.True(cost20.TotalCostsR >= cost15.TotalCostsR);

        var conc = res.ConcentrationResults.Single(c =>
            c.TierLabel == "StrictLiveAll" && c.Mode == "Individual" && c.ModelId == "M0_baseline");
        Assert.Equal(conc.TotalRealizedR - conc.Top1SignalR, conc.ExTop1R);
        Assert.DoesNotContain(",", conc.Top1SignalInfo, StringComparison.Ordinal);
        Assert.Contains(".", conc.Top1SignalInfo, StringComparison.Ordinal);
    }

    [Fact]
    public void AtrControlAndPartialAblationDoNotLeaveNoTargetTradesImmortal()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        // Need >24 hours of 1h bars so EMA21 trailing activates after a rally and reverses cleanly.
        var closes = new List<decimal>();
        for (int i = 0; i < 60 * 30; i++) closes.Add(100m); // 30h flat warmup
        for (int i = 0; i < 60 * 10; i++) closes.Add(100m + i * 0.04m); // 10h rally to 124
        for (int i = 0; i < 60 * 15; i++) closes.Add(124m - i * 0.04m); // 15h reversal down to 88
        var mins = BuildFlatThenPath(sMs, closes.ToArray(), 0.05m, 0.05m);
        var sig = MakeSignal("NT1", "SOLUSDT", "accepted-close-breakout", "Long", T0.AddHours(30), 100m, 95m, null);

        var res = PositionManagementStudy.Run(
            MakeInput([sig], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        foreach (string id in new[]
        {
            "MA_atr050", "MB_atr050_struct_be",
            "MF1_5m_hard_atr050", "MF2_15m_hard_atr050", "MF3_30m_hard_atr050", "MF4_1h_hard_atr050", "MF5_15m_hard_partial_trail",
            "MK_step3_plus_partial"
        })
        {
            var row = res.IndividualResults.Single(r =>
                r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == id);
            Assert.Equal(1, row.Closed);
            Assert.Equal(0, row.Active);
        }
    }

    [Fact]
    public void SoftCloseModelsExitAtRaisedTrailingStopAboveInitialSoftStop()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        var closes = new List<decimal>();
        for (int i = 0; i < 60 * 30; i++) closes.Add(100m); // 30h warmup
        for (int i = 0; i < 60 * 10; i++) closes.Add(100m + i * 0.05m); // rally to 130
        for (int i = 0; i < 60 * 10; i++) closes.Add(130m - i * 0.04m); // pull back to 106 (well ABOVE origSl=95!)
        for (int i = 0; i < 60 * 10; i++) closes.Add(106m); // stay above origSl=95
        var mins = BuildFlatThenPath(sMs, closes.ToArray(), 0.05m, 0.05m);
        var sig = MakeSignal("MFTR1", "SOLUSDT", "accepted-close-breakout", "Long", T0.AddHours(30), 100m, 95m, null);

        var res = PositionManagementStudy.Run(
            MakeInput([sig], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        foreach (string id in new[] { "MF1_5m_hard_atr050", "MF2_15m_hard_atr050", "MF3_30m_hard_atr050", "MF4_1h_hard_atr050" })
        {
            var row = res.IndividualResults.Single(r =>
                r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == id);
            Assert.Equal(1, row.Closed);
            Assert.Equal(0, row.Active);
        }
    }

    [Fact]
    public void ReEntryRespectsOneRBudgetAndClosesIfNotTriggered()
    {
        long sMs = T0.ToUnixTimeMilliseconds();
        // Ultra-tight SL (0.2%): stops out immediately and never reclaims origSl over 80 hours.
        var closes = new List<decimal>();
        closes.Add(100m);
        for (int i = 1; i < 60 * 80; i++) closes.Add(98m - (i % 10) * 0.05m);
        var mins = BuildFlatThenPath(sMs, closes.ToArray(), 0.02m, 0.02m);
        var sig = MakeSignal("RE1", "SOLUSDT", "accepted-close-breakout", "Long", T0, 100m, 99.8m, null);

        var res = PositionManagementStudy.Run(
            MakeInput([sig], new Dictionary<string, PmBar[]> { ["SOLUSDT"] = mins }),
            TestContext.Current.CancellationToken);

        foreach (string id in new[] { "MG1_reentry_reclaim15m", "MG2_reentry_struct1h", "MG3_reentry_bot_repeat", "MG4_reentry_other_strat" })
        {
            var row = res.IndividualResults.Single(r =>
                r.TierLabel == "StrictLiveBase" && r.Strategy == "ALL" && r.ModelId == id);
            Assert.True(row.MaxCumulativeRiskR <= 1.005m, $"{id} MaxCumulativeRiskR={row.MaxCumulativeRiskR}");
            Assert.Equal(1, row.Closed);
            Assert.Equal(0, row.Active);
        }
    }
}
