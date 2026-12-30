using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class FailedBreakoutDeepResearchTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CandleGeometrySeparatesTrueUpperWickFromBreakoutPenetration()
    {
        // Exact AAVEUSDT 2026-12-29 02:00Z candle (signal at 03:00Z Short):
        // O=96.66, H=97.82, L=96.36, C=97.04, Donchian Upper Level=97.77.
        var list = new List<ScreenerBar>(60);
        for (int i = 0; i < 55; i++)
            AppendBar(list, 95m, 97.77m, 90.57m, 95m, 1000m, "AAVEUSDT");
        AppendBar(list, 96.66m, 97.82m, 96.36m, 97.04m, 2000m, "AAVEUSDT");

        var geom = FailedBreakoutDeepResearch.ComputeCandleGeometry(
            list, 55, Direction.Short,
            level: 97.77m, oppositeLevel: 90.57m, extreme: 97.82m,
            entryPrice: 97.03m, stopPrice: 97.83m, targetPrice: 94.17m,
            barAtr: 1.32m, volumeRatio: 1.17m);

        Assert.Equal(0.78m, geom.UpperWick);
        Assert.Equal(0.30m, geom.LowerWick);
        Assert.Equal(0.78m, geom.DirectionalWick);
        Assert.Equal(0.05m / 1.32m, geom.BreakoutPenetrationAtr);
        Assert.Equal(0.78m / 1.32m, geom.WickAtr);
        Assert.Equal(0.73m / 1.32m, geom.RejectionDistanceAtr);
        Assert.True(geom.WickToRangeRatio > 0.53m && geom.WickToRangeRatio < 0.54m);
        Assert.True(geom.WickToBodyRatio > 2.05m && geom.WickToBodyRatio < 2.06m);
        Assert.True(geom.CloseLocation > 0.53m && geom.CloseLocation < 0.54m);
    }

    [Fact]
    public void ExactCostBreakdownReconcilesWithoutDoubleCounting()
    {
        var filters = FourHourSignalEngine.GetFilters("AAVEUSDT");
        var cb = FailedBreakoutDeepResearch.ComputeExactCostBreakdown(
            Direction.Short,
            entryPrice: 96.23m,
            stopPrice: 97.57m,
            refExitPrice: 97.57m,
            ResearchFillRole.Stop,
            causalAtr: 1.25m,
            filters,
            fundingPct: 0.02m);

        decimal reconstructed = cb.GrossR - cb.EntryFeeR - cb.ExitFeeR - cb.HalfSpreadR - cb.SlippageR - cb.RoundingR;
        Assert.True(Math.Abs(cb.NetRNoFunding - reconstructed) < 0.0001m,
            $"Expected NetRNoFunding={cb.NetRNoFunding} == Gross-Costs={reconstructed}");
        Assert.Equal(cb.NetRNoFunding + cb.FundingR, cb.NetRWithFunding);
        Assert.True(cb.GrossR < 0m);
        Assert.True(cb.EntryFeeR > 0m);
        Assert.True(cb.ExitFeeR > 0m);
        Assert.True(cb.HalfSpreadR >= 0m);
        Assert.True(cb.SlippageR >= 0m);
    }

    [Fact]
    public void AggregateBarsAndSplitClassificationAreDeterministic()
    {
        var mins = new DeepBar[15];
        long baseMs = Origin.ToUnixTimeMilliseconds();
        for (int i = 0; i < 15; i++)
            mins[i] = new(baseMs + i * 60_000L, 100m + i, 102m + i, 99m + i, 101m + i, 10m);

        var agg5 = FailedBreakoutDeepResearch.AggregateBars(mins, 5 * 60_000L);
        Assert.Equal(3, agg5.Length);
        Assert.Equal(100m, agg5[0].Open);
        Assert.Equal(106m, agg5[0].High);
        Assert.Equal(99m, agg5[0].Low);
        Assert.Equal(105m, agg5[0].Close);
        Assert.Equal(50m, agg5[0].Volume);

        Assert.Equal("Discovery", FailedBreakoutDeepResearch.SplitOf(new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal("Validation", FailedBreakoutDeepResearch.SplitOf(new(2025, 10, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal("OOS", FailedBreakoutDeepResearch.SplitOf(new(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal("Recent", FailedBreakoutDeepResearch.SplitOf(new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void SelfAuditReconcilesSplitsDeduplicatesAaveAndRunsDirectionTests()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Build 260 hourly bars spanning Discovery/Validation/OOS/Recent boundaries with two failed breakouts.
        var hourly = new List<ScreenerBar>(260);
        var start = new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 60; i++)
            AppendBarAt(hourly, start, 100m, 105m, 95m, 100m, 1000m, "BTCUSDT");
        // Failed breakdown Long inside OOS (Oct 30 12:00Z).
        AppendBarAt(hourly, start, 98m, 98.5m, 93m, 97m, 3000m, "BTCUSDT");
        // Entry bar hits SL then rallies.
        AppendBarAt(hourly, start, 97m, 99m, 92m, 98m, 2500m, "BTCUSDT");
        for (int i = 62; i < 200; i++)
            AppendBarAt(hourly, start, 98m, 100m, 97m, 99m, 1000m, "BTCUSDT");

        var ds = new DeepExchangeDataset(
            "OKX-36m",
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["BTCUSDT"] = hourly },
            new Dictionary<string, DeepFunding[]>(StringComparer.Ordinal));

        var report = FailedBreakoutDeepResearch.RunFullStudy(ds, null, null, null, ct);
        var self = FailedBreakoutSelfAudit.RunSelfAudit(ds, null, null, report, ct);

        // Exact split reconciliation: Discovery + Validation + OOS + Recent == Full.
        Assert.NotEmpty(self.SplitReconciliation);
        foreach (var sr in self.SplitReconciliation)
        {
            Assert.Equal(0, sr.DiffN);
            Assert.True(Math.Abs(sr.DiffR) < 0.0001m, $"Expected zero split diff, got {sr.DiffR}");
        }

        // 4 cost scenarios per threshold (0.00 & 1.50) = 8 rows.
        Assert.Equal(8, self.CostScenarios.Count);
        var zeroCost = self.CostScenarios.First(static c => c.MinSlAtr == 0m && c.Scenario == "Gross-ZeroCost");
        Assert.Equal(zeroCost.GrossR, zeroCost.NetRNoFunding);

        // 8 direction horizons & 7 symmetric barriers calculated cleanly.
        Assert.Equal(8, self.Direction36mHorizons.Count(static h => h.Sample == "Baseline"));
        Assert.Equal(7, self.Direction36mBarriers.Count(static b => b.Sample == "Baseline"));
    }

    private static void AppendBarAt(List<ScreenerBar> list, DateTimeOffset origin, decimal o, decimal h, decimal l, decimal c, decimal v, string symbol)
    {
        int i = list.Count;
        DateTimeOffset open = origin.AddHours(i);
        DateTimeOffset close = open.AddHours(1);
        var bar = new Bar($"bar:{symbol}:{i}", new(symbol), new(close), new(open), new(close),
            new(o), new(h), new(l), new(c), new(v));
        list.Add(new($"okx:{symbol}:1h", bar, v * c, new(close), new(close), i + 1L));
    }

    private static void AppendBar(List<ScreenerBar> list, decimal o, decimal h, decimal l, decimal c, decimal v, string symbol)
    {
        int i = list.Count;
        DateTimeOffset open = Origin.AddHours(i);
        DateTimeOffset close = open.AddHours(1);
        var bar = new Bar($"bar:{symbol}:{i}", new(symbol), new(close), new(open), new(close),
            new(o), new(h), new(l), new(c), new(v));
        list.Add(new($"okx:{symbol}:1h", bar, v * c, new(close), new(close), i + 1L));
    }
}
