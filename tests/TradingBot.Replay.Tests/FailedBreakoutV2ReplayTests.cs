using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class FailedBreakoutV2ReplayTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BaselineArmMatchesUnifiedVariantModelEngineExactly()
    {
        var bars = BuildFailedBreakoutBars("DOGEUSDT", count: 260);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var engineTrades = UnifiedVariantModelEngine.Evaluate("DOGEUSDT", bars, observed, ct)
            .Where(static t => t.Variant == FailedBreakoutV2Replay.BaselineVariant)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        var baselinePolicy = new FailedBreakoutV2Policy(
            FailedBreakoutV2Replay.BaselineVariant, null, null, null, null, null, null);
        var replayTrades = FailedBreakoutV2Replay.EvaluateSymbol("DOGEUSDT", bars, baselinePolicy, ct)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        Assert.NotEmpty(engineTrades);
        Assert.Equal(engineTrades.Length, replayTrades.Length);

        for (int i = 0; i < engineTrades.Length; i++)
        {
            UnifiedVariantTrade e = engineTrades[i];
            FailedBreakoutV2Trade r = replayTrades[i];
            Assert.Equal(e.SignalId, r.SignalId);
            Assert.Equal(e.DecisionUtc, r.DecisionUtc);
            Assert.Equal(e.Side, r.Side);
            Assert.Equal(e.EntryPrice, r.EntryPrice);
            Assert.Equal(e.InitialStop, r.InitialStop);
            Assert.Equal(e.CurrentStop, r.CurrentStop);
            Assert.Equal(e.Target, r.Target);
            Assert.Equal(e.ExitUtc, r.ExitUtc);
            Assert.Equal(e.ExitPrice, r.ExitPrice);
            Assert.Equal(e.GrossPercent, r.GrossPercent);
            Assert.Equal(e.NetPercent, r.NetPercent);
            Assert.Equal(e.NetR, r.NetR);
            Assert.Equal(e.State, r.State);
            Assert.Equal(e.Reason, r.Reason);
        }
    }

    [Fact]
    public void StopBufferAndFloorPreventMicroStops()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Range [99..101] for 80 bars (ATR ~= 2.0), then sweep low to 98.9 and close at 99.05.
        // Baseline places stop 1 tick below 98.9 (distance ~0.16%). Buffered+floor pushes stop >= 1.0 ATR (~2.0) below close.
        var bars = BuildRangeThenSweepLow("SOLUSDT", closePrice: 99.05m);
        AppendBar(bars, 99.05m, 100.5m, 99.0m, 100.4m, 3000m, "SOLUSDT");

        var basePolicy = new FailedBreakoutV2Policy("base", null, null, null, null, null, null);
        var bufPolicy = new FailedBreakoutV2Policy("buf", 0.25m, 1.0m, null, null, null, null);

        var baseTrade = Assert.Single(FailedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", bars, basePolicy, ct));
        var bufTrade = Assert.Single(FailedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", bars, bufPolicy, ct));

        decimal baseDist = baseTrade.EntryPrice!.Value - baseTrade.InitialStop;
        decimal bufDist = bufTrade.EntryPrice!.Value - bufTrade.InitialStop;
        Assert.True(baseDist < 0.3m);
        Assert.True(bufDist >= 1.5m);
        Assert.True(bufTrade.InitialStop < baseTrade.InitialStop);
    }

    [Fact]
    public void CloseLocationFilterBlocksWeakReversals()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clocPolicy = new FailedBreakoutV2Policy("cloc", null, null, null, null, 0.50m, null);

        // Weak close: sweep low 98.5, high 100.5, close 99.05 (cloc = 0.55/2.0 = 0.275 < 0.50) -> blocked!
        var weakBars = BuildRange("ETHUSDT", 80);
        AppendBar(weakBars, 99.5m, 100.5m, 98.5m, 99.05m, 3000m, "ETHUSDT");
        AppendBar(weakBars, 99.05m, 100.0m, 99.0m, 99.8m, 2000m, "ETHUSDT");
        Assert.Empty(FailedBreakoutV2Replay.EvaluateSymbol("ETHUSDT", weakBars, clocPolicy, ct));

        // Strong hammer: sweep low 98.5, high 100.5, close 100.1 (cloc = 1.6/2.0 = 0.80 >= 0.50) -> accepted!
        var strongBars = BuildRange("ETHUSDT", 80);
        AppendBar(strongBars, 99.5m, 100.5m, 98.5m, 100.1m, 3000m, "ETHUSDT");
        AppendBar(strongBars, 100.1m, 100.2m, 99.8m, 99.9m, 2000m, "ETHUSDT");
        var accepted = FailedBreakoutV2Replay.EvaluateSymbol("ETHUSDT", strongBars, clocPolicy, ct);
        Assert.Single(accepted);
    }

    [Fact]
    public void BreakevenActivatesOnlyAfterBarClose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var bePolicy = new FailedBreakoutV2Policy("be", null, null, null, null, null, BreakevenTriggerR: 1.5m);
        var noBePolicy = new FailedBreakoutV2Policy("nobe", null, null, null, null, null, BreakevenTriggerR: null);

        // Case A: sweep low 99.5 -> range [99..101], wait target=100. Use wide range [96..104], sweep low 95.8, close 96.5 -> entry=96.5, stop=95.79 (risk=0.71=0.74%), target=100 (+3.6%).
        // Entry bar hits 98.5 (MFE=2.0% > 1.5*0.74%=1.11%) safely without hitting stop or target -> BE arms on close!
        // Next bar dumps to 95.0 -> hits BE stop (~96.65) instead of initial stop (95.79).
        var caseABars = BuildWideRange("SOLUSDT", 80, 96m, 104m);
        AppendBar(caseABars, 97.0m, 97.5m, 95.8m, 96.5m, 3000m, "SOLUSDT");
        AppendBar(caseABars, 96.5m, 98.5m, 96.2m, 98.0m, 3000m, "SOLUSDT");
        AppendBar(caseABars, 97.9m, 98.0m, 95.0m, 95.2m, 3000m, "SOLUSDT");

        var tBe = Assert.Single(FailedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseABars, bePolicy, ct));
        var tNoBe = Assert.Single(FailedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseABars, noBePolicy, ct));
        Assert.True(tBe.BreakevenTriggered);
        Assert.True(tBe.CurrentStop > tBe.EntryPrice!.Value);
        Assert.True(tBe.NetPercent > tNoBe.NetPercent);

        // Case B: SAME bar hits BOTH MFE >= 1.5R AND initial stop -> MUST hit initial stop, BE NOT triggered!
        var caseBBars = BuildWideRange("SOLUSDT", 80, 96m, 104m);
        AppendBar(caseBBars, 97.0m, 97.5m, 95.8m, 96.5m, 3000m, "SOLUSDT");
        AppendBar(caseBBars, 96.5m, 98.5m, 95.0m, 98.0m, 3000m, "SOLUSDT");
        var tSame = Assert.Single(FailedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseBBars, bePolicy, ct));
        Assert.False(tSame.BreakevenTriggered);
        Assert.Equal("intrabar-stop", tSame.Reason);
    }

    [Fact]
    public void StudyDeterminismAndClusterWeighting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var map = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = BuildFailedBreakoutBars("BTCUSDT", 260),
            ["ETHUSDT"] = BuildFailedBreakoutBars("ETHUSDT", 260),
        };
        var first = FailedBreakoutV2Replay.RunStudy("det", map, FailedBreakoutV2Replay.DefaultArms, ct);
        var second = FailedBreakoutV2Replay.RunStudy("det", map, FailedBreakoutV2Replay.DefaultArms, ct);

        Assert.Equal(first.Arms.Count, second.Arms.Count);
        for (int i = 0; i < first.Arms.Count; i++)
        {
            Assert.Equal(first.Arms[i].EqualWeight, second.Arms[i].EqualWeight);
            Assert.Equal(first.Arms[i].ClusterNormalized, second.Arms[i].ClusterNormalized);
        }
    }

    private static List<ScreenerBar> BuildRange(string symbol, int count) =>
        BuildWideRange(symbol, count, 99m, 101m);

    private static List<ScreenerBar> BuildWideRange(string symbol, int count, decimal low, decimal high)
    {
        var bars = new List<ScreenerBar>();
        decimal mid = (low + high) / 2m;
        for (int i = 0; i < count; i++)
        {
            AppendBar(bars, mid, high, low, mid, 1000m, symbol);
        }
        return bars;
    }

    private static List<ScreenerBar> BuildRangeThenSweepLow(string symbol, decimal closePrice)
    {
        var bars = BuildRange(symbol, 80);
        AppendBar(bars, 99.5m, 100.2m, 98.9m, closePrice, 3000m, symbol);
        return bars;
    }

    private static List<ScreenerBar> BuildFailedBreakoutBars(string symbol, int count)
    {
        var bars = new List<ScreenerBar>();
        decimal mid = symbol == "DOGEUSDT" ? 0.10000m : (symbol == "BTCUSDT" ? 50000m : 2000m);
        decimal rng = mid * 0.01m;
        for (int i = 0; i < count; i++)
        {
            if (i % 70 == 60)
            {
                // Clean sweep low then close back inside range.
                AppendBar(bars, mid, mid + rng * 0.4m, mid - rng * 1.4m, mid - rng * 0.2m, 3000m, symbol);
            }
            else if (i % 70 == 61)
            {
                // Rally to target.
                AppendBar(bars, mid - rng * 0.2m, mid + rng * 0.8m, mid - rng * 0.3m, mid + rng * 0.5m, 2500m, symbol);
            }
            else if (i % 70 == 35)
            {
                // Clean sweep high then close back inside range.
                AppendBar(bars, mid, mid + rng * 1.4m, mid - rng * 0.4m, mid + rng * 0.2m, 3000m, symbol);
            }
            else if (i % 70 == 36)
            {
                // Drop to target.
                AppendBar(bars, mid + rng * 0.2m, mid + rng * 0.3m, mid - rng * 0.8m, mid - rng * 0.5m, 2500m, symbol);
            }
            else
            {
                decimal wiggle = (i % 2 == 0 ? 1m : -1m) * rng * 0.1m;
                AppendBar(bars, mid + wiggle, mid + rng, mid - rng, mid - wiggle, 1000m, symbol);
            }
        }
        return bars;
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
