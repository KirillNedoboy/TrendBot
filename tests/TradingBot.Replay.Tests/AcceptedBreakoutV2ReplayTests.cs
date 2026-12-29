using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class AcceptedBreakoutV2ReplayTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BaselineArmMatchesUnifiedVariantModelEngineExactly()
    {
        var bars = BuildTrendingOscillatingBars("BTCUSDT", count: 360);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var engineTrades = UnifiedVariantModelEngine.Evaluate("BTCUSDT", bars, observed, ct)
            .Where(static t => t.Variant == AcceptedBreakoutV2Replay.BaselineVariant)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        var baselinePolicy = new AcceptedBreakoutV2Policy(
            AcceptedBreakoutV2Replay.BaselineVariant, AcceptedBreakoutHtfFilter.None, null);
        var replayTrades = AcceptedBreakoutV2Replay.EvaluateSymbol("BTCUSDT", bars, baselinePolicy, ct)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        Assert.NotEmpty(engineTrades);
        Assert.Equal(engineTrades.Length, replayTrades.Length);

        for (int i = 0; i < engineTrades.Length; i++)
        {
            UnifiedVariantTrade e = engineTrades[i];
            AcceptedBreakoutV2Trade r = replayTrades[i];
            Assert.Equal(e.SignalId, r.SignalId);
            Assert.Equal(e.DecisionUtc, r.DecisionUtc);
            Assert.Equal(e.Side, r.Side);
            Assert.Equal(e.EntryPrice, r.EntryPrice);
            Assert.Equal(e.InitialStop, r.InitialStop);
            Assert.Equal(e.CurrentStop, r.CurrentStop);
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
    public void CandidateIsStrictlyCausalPrefixInvariant()
    {
        var bars = BuildTrendingOscillatingBars("ETHUSDT", count: 400);
        CancellationToken ct = TestContext.Current.CancellationToken;
        var candidate = new AcceptedBreakoutV2Policy(
            AcceptedBreakoutV2Replay.CandidateVariant, AcceptedBreakoutHtfFilter.Own4hEma921Deadband, 1.5m);

        var full = AcceptedBreakoutV2Replay.EvaluateSymbol("ETHUSDT", bars, candidate, ct);
        Assert.NotEmpty(full);

        int prefixLength = 260;
        DateTimeOffset prefixClose = bars[prefixLength - 1].CloseTime.Value;
        var prefix = AcceptedBreakoutV2Replay.EvaluateSymbol("ETHUSDT", bars.Take(prefixLength).ToArray(), candidate, ct);

        var fullInPrefix = full.Where(t => t.DecisionUtc <= prefixClose).ToArray();
        Assert.Equal(fullInPrefix.Length, prefix.Count);

        for (int i = 0; i < prefix.Count; i++)
        {
            AcceptedBreakoutV2Trade f = fullInPrefix[i];
            AcceptedBreakoutV2Trade p = prefix[i];
            Assert.Equal(f.SignalId, p.SignalId);
            Assert.Equal(f.DecisionUtc, p.DecisionUtc);
            Assert.Equal(f.Side, p.Side);
            Assert.Equal(f.InitialStop, p.InitialStop);
            if (p.EntryPrice.HasValue)
            {
                Assert.Equal(f.EntryPrice, p.EntryPrice);
            }
            if (p.State == "Closed" && p.ExitUtc <= prefixClose)
            {
                Assert.Equal(f.ExitUtc, p.ExitUtc);
                Assert.Equal(f.ExitPrice, p.ExitPrice);
                Assert.Equal(f.NetPercent, p.NetPercent);
                Assert.Equal(f.NetR, p.NetR);
                Assert.Equal(f.BreakevenTriggered, p.BreakevenTriggered);
            }
        }
    }

    [Fact]
    public void BreakevenTakesEffectOnlyOnNextBarAfterClose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Flat base of 80 bars at 100, then accepted breakout bar closing at 102 (entry bar open=102).
        // Case A: entry bar hits +2.5% high (104.55) and closes at 103.5 (safe above stop).
        // Next bar drops to 99 -> must hit BE stop (~102.17), NOT initial stop (~99).
        var caseABars = BuildFlatThenBreakout("SOLUSDT", basePrice: 100m, flatCount: 80);
        // Bar 81 (entry bar): O=102, H=105, L=101.5, C=103.5 -> MFE=+2.94% >= 1.5%, BE arms on close!
        AppendBar(caseABars, 102m, 105m, 101.5m, 103.5m, 5000m);
        // Bar 82: O=103.4, H=103.5, L=98, C=98.5 -> hits BE stop (~102.17) before initial stop!
        AppendBar(caseABars, 103.4m, 103.5m, 98m, 98.5m, 5000m);

        var bePolicy = new AcceptedBreakoutV2Policy(
            "be-test", AcceptedBreakoutHtfFilter.None, BreakevenTriggerPercent: 1.5m);
        var noBePolicy = new AcceptedBreakoutV2Policy(
            "nobe-test", AcceptedBreakoutHtfFilter.None, BreakevenTriggerPercent: null);

        var tradeA = Assert.Single(AcceptedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseABars, bePolicy, ct));
        var tradeANoBe = Assert.Single(AcceptedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseABars, noBePolicy, ct));
        Assert.True(tradeA.BreakevenTriggered);
        Assert.Equal("Closed", tradeA.State);
        Assert.True(tradeA.CurrentStop > tradeA.EntryPrice!.Value);
        Assert.True(tradeA.NetPercent > tradeANoBe.NetPercent);

        // Case B: SAME bar hits BOTH +2.5% high AND initial stop (99) -> MUST hit initial stop, BE NOT triggered!
        var caseBBars = BuildFlatThenBreakout("SOLUSDT", basePrice: 100m, flatCount: 80);
        AppendBar(caseBBars, 102m, 105m, 98m, 103.5m, 5000m);
        var tradeB = Assert.Single(AcceptedBreakoutV2Replay.EvaluateSymbol("SOLUSDT", caseBBars, bePolicy, ct));
        Assert.False(tradeB.BreakevenTriggered);
        Assert.Equal("Closed", tradeB.State);
        Assert.Equal("intrabar-stop", tradeB.Reason);
        Assert.Equal(tradeB.InitialStop, tradeB.CurrentStop);
        Assert.True(tradeB.NetPercent < 0m);
    }

    [Fact]
    public void Own4hFilterBlocksCounterTrendBreakouts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Build a strong 4H downtrend (140 bars falling), then a quick 1H bounce breaking 55h high while 4H EMA9 < EMA21.
        var bars = new List<ScreenerBar>();
        decimal price = 200m;
        for (int i = 0; i < 160; i++)
        {
            decimal next = price - 0.5m;
            AppendBar(bars, price, price + 0.3m, next - 0.3m, next, 1000m);
            price = next;
        }
        // Flat base for 56 hours so 55h high is just above current price (~120.3).
        decimal baseP = price;
        for (int i = 0; i < 56; i++)
        {
            AppendBar(bars, baseP, baseP + 0.2m, baseP - 0.2m, baseP, 1000m);
        }
        // Sudden 1H breakout bar above 55h high while 4H EMA9 is still below EMA21!
        AppendBar(bars, baseP, baseP + 2.5m, baseP - 0.1m, baseP + 2.0m, 5000m);
        AppendBar(bars, baseP + 2.0m, baseP + 2.2m, baseP + 1.8m, baseP + 2.1m, 2000m);

        var baseline = new AcceptedBreakoutV2Policy("base", AcceptedBreakoutHtfFilter.None, null);
        var ema4h = new AcceptedBreakoutV2Policy("ema4h", AcceptedBreakoutHtfFilter.Own4hEma921Deadband, null);
        var core4h = new AcceptedBreakoutV2Policy("core4h", AcceptedBreakoutHtfFilter.Own4hCoreConfirmed, null);

        var baseLongs = AcceptedBreakoutV2Replay.EvaluateSymbol("BNBUSDT", bars, baseline, ct)
            .Where(static t => t.Side == "Long").ToArray();
        var emaLongs = AcceptedBreakoutV2Replay.EvaluateSymbol("BNBUSDT", bars, ema4h, ct)
            .Where(static t => t.Side == "Long").ToArray();
        var coreLongs = AcceptedBreakoutV2Replay.EvaluateSymbol("BNBUSDT", bars, core4h, ct)
            .Where(static t => t.Side == "Long").ToArray();

        Assert.NotEmpty(baseLongs);
        Assert.DoesNotContain(emaLongs, t => t.DecisionUtc == baseLongs[^1].DecisionUtc);
        Assert.DoesNotContain(coreLongs, t => t.DecisionUtc == baseLongs[^1].DecisionUtc);
    }

    [Fact]
    public void Own4hCoreConfirmedEmitsAlignedBreakouts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var bars = BuildTrendingOscillatingBars("BTCUSDT", count: 420);
        var core4h = new AcceptedBreakoutV2Policy(
            "accepted-close-breakout-v2-own4h-core", AcceptedBreakoutHtfFilter.Own4hCoreConfirmed, null);

        var trades = AcceptedBreakoutV2Replay.EvaluateSymbol("BTCUSDT", bars, core4h, ct);
        Assert.NotEmpty(trades);
    }

    [Fact]
    public void ClusterNormalizationWeightsSimultaneousSameSideTrades()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var map = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = BuildSimultaneousBreakout("BTCUSDT", 50000m, isLong: true),
            ["ETHUSDT"] = BuildSimultaneousBreakout("ETHUSDT", 2000m, isLong: true),
            ["SOLUSDT"] = BuildSimultaneousBreakout("SOLUSDT", 100m, isLong: true),
            ["BNBUSDT"] = BuildSimultaneousBreakout("BNBUSDT", 400m, isLong: true),
            ["XRPUSDT"] = BuildSimultaneousBreakout("XRPUSDT", 1m, isLong: false),
        };

        var policy = new AcceptedBreakoutV2Policy("cluster-test", AcceptedBreakoutHtfFilter.None, null);
        var report = AcceptedBreakoutV2Replay.RunStudy("synthetic-cluster", map, [policy], ct);
        ArmReport arm = Assert.Single(report.Arms);

        // 4 Longs closed together -> 1.0 effective cluster; 1 Short alone -> 1.0 effective cluster.
        Assert.Equal(5, arm.EqualWeight.ClosedTrades);
        Assert.Equal(2.0m, arm.ClusterNormalized.EffectiveClusters);
        Assert.Equal(1, arm.ClusterBuckets.Single(static b => b.Label == "Isolated (1)").EqualWeight.ClosedTrades);
        Assert.Equal(4, arm.ClusterBuckets.Single(static b => b.Label == "Large (4+)").EqualWeight.ClosedTrades);
        Assert.Equal(1.0m, arm.ClusterBuckets.Single(static b => b.Label == "Large (4+)").ClusterNormalized.EffectiveClusters);
    }

    [Fact]
    public void LiveEngineMatchesReplayExactlyForAcceptedBreakoutV2CoreBe15()
    {
        var bars = BuildTrendingOscillatingBars("BTCUSDT", count: 420);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var liveTrades = UnifiedVariantModelEngine.Evaluate("BTCUSDT", bars, observed, ct)
            .Where(static t => t.Variant == UnifiedVariantModelEngine.AcceptedBreakoutV2CoreBe15Variant)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        var replayTrades = AcceptedBreakoutV2Replay.EvaluateSymbol(
                "BTCUSDT", bars, StrategyValidationAudit.Strategy1Policy, ct)
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        Assert.NotEmpty(replayTrades);
        Assert.Equal(replayTrades.Length, liveTrades.Length);

        for (int i = 0; i < replayTrades.Length; i++)
        {
            UnifiedVariantTrade l = liveTrades[i];
            AcceptedBreakoutV2Trade r = replayTrades[i];
            Assert.Equal(r.SignalId, l.SignalId);
            Assert.Equal(r.DecisionUtc, l.DecisionUtc);
            Assert.Equal(r.Side, l.Side);
            Assert.Equal(r.EntryPrice, l.EntryPrice);
            Assert.Equal(r.InitialStop, l.InitialStop);
            Assert.Equal(r.CurrentStop, l.CurrentStop);
            Assert.Equal(r.ExitUtc, l.ExitUtc);
            Assert.Equal(r.ExitPrice, l.ExitPrice);
            Assert.Equal(r.GrossPercent, l.GrossPercent);
            Assert.Equal(r.NetPercent, l.NetPercent);
            Assert.Equal(r.NetR, l.NetR);
            Assert.Equal(r.State, l.State);
            Assert.Equal(r.Reason, l.Reason);
            Assert.Equal("be1.5pct-trailing21", l.ExitPolicy);
            Assert.Equal(l.InitialStop, l.Stops[0].Price);
            Assert.Equal(l.CurrentStop, l.Stops[^1].Price);
            if (l.State is "Active" or "Closed")
                Assert.Equal(5, l.ExitAlternatives.Count);
        }
    }

    [Fact]
    public void LiveEngineCanDisableAcceptedBreakoutV2ViaToggle()
    {
        var bars = BuildTrendingOscillatingBars("BTCUSDT", count: 420);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var enabled = UnifiedVariantModelEngine.Evaluate("BTCUSDT", bars, observed, enableAcceptedBreakoutV2: true, ct);
        var disabled = UnifiedVariantModelEngine.Evaluate("BTCUSDT", bars, observed, enableAcceptedBreakoutV2: false, ct);

        Assert.Contains(enabled, static t => t.Variant == UnifiedVariantModelEngine.AcceptedBreakoutV2CoreBe15Variant);
        Assert.DoesNotContain(disabled, static t => t.Variant == UnifiedVariantModelEngine.AcceptedBreakoutV2CoreBe15Variant);

        var v1Enabled = enabled.Where(static t => t.Variant == AcceptedBreakoutV2Replay.BaselineVariant).ToArray();
        var v1Disabled = disabled.Where(static t => t.Variant == AcceptedBreakoutV2Replay.BaselineVariant).ToArray();
        Assert.Equal(v1Enabled.Length, v1Disabled.Length);
        for (int i = 0; i < v1Enabled.Length; i++)
            Assert.Equal(v1Enabled[i].SignalId, v1Disabled[i].SignalId);
    }

    [Fact]
    public void EvaluateSymbolWithCacheMatchesUncachedExactly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var bars = BuildTrendingOscillatingBars("BTCUSDT", count: 420);
        var (obs, _, atr) = CompressionV4Replay.BuildObservations(
            bars, PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion, ct);
        ResearchCompressionHtf[] coreHtf = obs.Select(static o => o.Htf).ToArray();

        var uncached = AcceptedBreakoutV2Replay.EvaluateSymbol(
            "BTCUSDT", bars, StrategyValidationAudit.Strategy1Policy, ct);
        var cached = AcceptedBreakoutV2Replay.EvaluateSymbolWithCache(
            "BTCUSDT", bars, StrategyValidationAudit.Strategy1Policy, atr, coreHtf, ct);

        Assert.Equal(uncached.Count, cached.Count);
        for (int i = 0; i < uncached.Count; i++)
        {
            var u = uncached[i];
            var c = cached[i];
            Assert.Equal(u.SignalId, c.SignalId);
            Assert.Equal(u.DecisionUtc, c.DecisionUtc);
            Assert.Equal(u.EntryPrice, c.EntryPrice);
            Assert.Equal(u.ExitUtc, c.ExitUtc);
            Assert.Equal(u.NetPercent, c.NetPercent);
            Assert.Equal(u.NetR, c.NetR);
            Assert.Equal(u.State, c.State);
            Assert.Equal(u.Reason, c.Reason);
        }
    }

    [Theory]
    [InlineData(271, 896, "30.2")]
    [InlineData(45, 156, "28.8")]
    [InlineData(114, 263, "43.3")]
    [InlineData(27, 110, "24.5")]
    public void WinRateAvoidsDoubleRounding(int wins, int total, string expectedOneDecimal)
    {
        var summaries = Enumerable.Range(0, total)
            .Select(i =>
            {
                bool win = i < wins;
                decimal net = win ? 1m : -1m;
                DateTimeOffset t = Origin.AddHours(i);
                return new ReplayTradeSummary($"S{i:D6}", "BTCUSDT", "Long", t, t, t.AddHours(1),
                    win ? 1.1m : -0.9m, net, net, 1m, "Closed", 1, 1m);
            })
            .ToArray();

        PortfolioMetrics metrics = AcceptedBreakoutV2Replay.ComputeMetricsCore(summaries, clusterNormalized: false);
        decimal expectedExact = (decimal)wins / total * 100m;
        Assert.Equal(expectedExact, metrics.WinRatePercent);
        Assert.Equal(expectedOneDecimal, metrics.WinRatePercent.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(wins, metrics.Wins);
        Assert.Equal(total - wins, metrics.Losses);
    }

    [Fact]
    public void StudyDeterminism()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var map = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal)
        {
            ["BTCUSDT"] = BuildTrendingOscillatingBars("BTCUSDT", 320),
            ["ETHUSDT"] = BuildTrendingOscillatingBars("ETHUSDT", 320),
        };

        var first = AcceptedBreakoutV2Replay.RunStudy("det", map, AcceptedBreakoutV2Replay.DefaultArms, ct);
        var second = AcceptedBreakoutV2Replay.RunStudy("det", map, AcceptedBreakoutV2Replay.DefaultArms, ct);

        Assert.Equal(first.Arms.Count, second.Arms.Count);
        for (int i = 0; i < first.Arms.Count; i++)
        {
            Assert.Equal(first.Arms[i].EqualWeight, second.Arms[i].EqualWeight);
            Assert.Equal(first.Arms[i].ClusterNormalized, second.Arms[i].ClusterNormalized);
        }
    }

    private static List<ScreenerBar> BuildSimultaneousBreakout(string symbol, decimal basePrice, bool isLong)
    {
        var bars = new List<ScreenerBar>();
        decimal step = basePrice * 0.002m;
        for (int i = 0; i < 80; i++)
        {
            AppendBar(bars, basePrice, basePrice + step, basePrice - step, basePrice, 1000m, symbol);
        }
        decimal dir = isLong ? 1m : -1m;
        decimal brkClose = basePrice + dir * basePrice * 0.02m;
        decimal brkHi = isLong ? brkClose + step * 0.5m : basePrice + step * 0.5m;
        decimal brkLo = isLong ? basePrice - step * 0.5m : brkClose - step * 0.5m;
        AppendBar(bars, basePrice, brkHi, brkLo, brkClose, 5000m, symbol);
        // Next bar immediately stops out so trade is Closed.
        decimal stopOut = isLong ? basePrice - basePrice * 0.02m : basePrice + basePrice * 0.02m;
        decimal sHi = Math.Max(brkClose, stopOut) + step * 0.5m;
        decimal sLo = Math.Min(brkClose, stopOut) - step * 0.5m;
        AppendBar(bars, brkClose, sHi, sLo, stopOut, 4000m, symbol);
        return bars;
    }

    private static List<ScreenerBar> BuildFlatThenBreakout(string symbol, decimal basePrice, int flatCount)
    {
        var bars = new List<ScreenerBar>();
        for (int i = 0; i < flatCount; i++)
        {
            AppendBar(bars, basePrice, basePrice + 0.5m, basePrice - 0.5m, basePrice, 1000m, symbol);
        }
        // Breakout bar closing at 102 (above 55h high of 100.5).
        AppendBar(bars, basePrice, 102.2m, basePrice - 0.1m, 102m, 5000m, symbol);
        return bars;
    }

    private static List<ScreenerBar> BuildTrendingOscillatingBars(string symbol, int count)
    {
        var bars = new List<ScreenerBar>();
        decimal price = symbol == "BTCUSDT" ? 50000m : 2000m;
        decimal unit = price * 0.002m;
        for (int i = 0; i < count; i++)
        {
            decimal delta = i < 100
                ? unit * 0.2m
                : i < 150
                    ? unit * 2.5m
                    : i < 190
                        ? -unit * 1.2m
                        : i < 240
                            ? -unit * 2.2m
                            : i < 290
                                ? unit * 2.8m
                                : -unit * 1.8m;
            decimal next = Math.Max(price * 0.5m, price + delta);
            decimal hi = Math.Max(price, next) + unit * 0.8m;
            decimal lo = Math.Min(price, next) - unit * 0.8m;
            AppendBar(bars, price, hi, lo, next, i >= 100 ? 4000m : 1000m, symbol);
            price = next;
        }
        return bars;
    }

    private static void AppendBar(List<ScreenerBar> list, decimal o, decimal h, decimal l, decimal c, decimal v, string symbol = "BNBUSDT")
    {
        int i = list.Count;
        DateTimeOffset open = Origin.AddHours(i);
        DateTimeOffset close = open.AddHours(1);
        var bar = new Bar($"bar:{symbol}:{i}", new(symbol), new(close), new(open), new(close),
            new(o), new(h), new(l), new(c), new(v));
        list.Add(new($"okx:{symbol}:1h", bar, v * c, new(close), new(close), i + 1L));
    }
}
