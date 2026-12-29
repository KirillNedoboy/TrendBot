using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class CompressionV4ReplayTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BaselineV2MatchesUnifiedVariantModelEngineCompression()
    {
        var bars = BuildCleanBoxBreakoutBars("BTCUSDT", count: 160);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);
        CancellationToken ct = TestContext.Current.CancellationToken;

        var engineTrades = UnifiedVariantModelEngine.Evaluate("BTCUSDT", bars, observed, ct)
            .Where(static t => t.Variant == "fixed-box-breakout")
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        var v2Policy = new CompressionV4Policy(
            "fixed-box-breakout",
            PriceContextFeatureCalculator.CurrentAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral));
        var (replayTrades, _) = CompressionV4Replay.EvaluateSymbol("BTCUSDT", bars, v2Policy, ct);
        var orderedReplay = replayTrades.OrderBy(static t => t.DecisionUtc).ToArray();

        Assert.Equal(engineTrades.Length, orderedReplay.Length);
        for (int i = 0; i < engineTrades.Length; i++)
        {
            UnifiedVariantTrade e = engineTrades[i];
            CompressionTrade r = orderedReplay[i];
            Assert.Equal(e.SignalId, r.SignalId);
            Assert.Equal(e.DecisionUtc, r.DecisionUtc);
            Assert.Equal(e.Side, r.Side);
            Assert.Equal(e.EntryPrice, r.EntryPrice);
            Assert.Equal(e.InitialStop, r.InitialStop);
            Assert.Equal(e.ExitUtc, r.ExitUtc);
            Assert.Equal(e.NetPercent, r.NetPercent);
            Assert.Equal(e.NetR, r.NetR);
            Assert.Equal(e.State, r.State);
            Assert.Equal(e.Reason, r.Reason);
        }
    }

    [Fact]
    public void BranchRecoveryV4RecoversHtfOnMultiPhaseOscillation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var bars = BuildOscillatingBars("ETHUSDT", count: 420);

        var v4Policy = new CompressionV4Policy(
            "v4-fixed-box-breakout",
            PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral));

        var (_, diag) = CompressionV4Replay.EvaluateSymbol("ETHUSDT", bars, v4Policy, ct);
        Assert.True(diag.ReadyHtfHours > 0, "Expected price-context-v4 to produce ready 4H regime hours.");

        var map = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal)
        {
            ["ETHUSDT"] = bars,
        };
        var first = CompressionV4Replay.RunStudy("det", map, [v4Policy], ct);
        var second = CompressionV4Replay.RunStudy("det", map, [v4Policy], ct);
        Assert.Equal(first.Arms[0].Diagnostics, second.Arms[0].Diagnostics);
        Assert.Equal(first.Arms[0].EqualWeight, second.Arms[0].EqualWeight);
    }

    [Fact]
    public void PriceContextV2LatchesAtrWarmupOnEarlyPivotWhileV4Recovers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Reuse BuildOscillatingBars curve with one strict early pivot Low below the entire oscillation band
        // (i=10, inside 4H bar 2, during 56h ATR(14) warmup) and one post-warmup pivot Low (i=238, 4H bar 59):
        // v2 latches atrWarmup permanently while v4 replaces Support with known L1 without branching.
        var bars = BuildOscillatingBars("BTCUSDT", count: 420,
            injectEarlyWarmupPivotAndPostWarmupTrough: true);

        var v2Policy = new CompressionV4Policy(
            "v2-fixed-box-breakout",
            PriceContextFeatureCalculator.CurrentAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral));
        var v4Policy = new CompressionV4Policy(
            "v4-fixed-box-breakout",
            PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral));

        var (_, v2Diag) = CompressionV4Replay.EvaluateSymbol("BTCUSDT", bars, v2Policy, ct);
        var (_, v4Diag) = CompressionV4Replay.EvaluateSymbol("BTCUSDT", bars, v4Policy, ct);

        Assert.Equal(0, v2Diag.ReadyHtfHours);
        Assert.Equal(v2Diag.TotalHourlyBars, v2Diag.UnknownHours);
        Assert.True(v4Diag.ReadyHtfHours > 0, "Expected price-context-v4 to recover after early ATR warmup pivot.");
    }

    [Fact]
    public void CompressionV4IsStrictlyCausalPrefixInvariant()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var bars = BuildOscillatingBars("ETHUSDT", count: 420);
        var v4Policy = new CompressionV4Policy(
            "v4-fixed-box-breakout",
            PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral));

        var (full, _) = CompressionV4Replay.EvaluateSymbol("ETHUSDT", bars, v4Policy, ct);
        int prefixLength = 280;
        DateTimeOffset prefixClose = bars[prefixLength - 1].CloseTime.Value;
        var (prefix, _) = CompressionV4Replay.EvaluateSymbol("ETHUSDT", bars.Take(prefixLength).ToArray(), v4Policy, ct);

        var fullInPrefix = full.Where(t => t.DecisionUtc <= prefixClose).OrderBy(static t => t.DecisionUtc).ToArray();
        var orderedPrefix = prefix.OrderBy(static t => t.DecisionUtc).ToArray();
        Assert.Equal(fullInPrefix.Length, orderedPrefix.Length);
        for (int i = 0; i < orderedPrefix.Length; i++)
        {
            CompressionTrade f = fullInPrefix[i];
            CompressionTrade p = orderedPrefix[i];
            Assert.Equal(f.SignalId, p.SignalId);
            Assert.Equal(f.DecisionUtc, p.DecisionUtc);
            Assert.Equal(f.Side, p.Side);
            Assert.Equal(f.InitialStop, p.InitialStop);
            if (p.EntryPrice.HasValue)
                Assert.Equal(f.EntryPrice, p.EntryPrice);
            if (p.State == "Closed" && p.ExitUtc <= prefixClose)
            {
                Assert.Equal(f.ExitUtc, p.ExitUtc);
                Assert.Equal(f.ExitPrice, p.ExitPrice);
                Assert.Equal(f.NetPercent, p.NetPercent);
                Assert.Equal(f.NetR, p.NetR);
            }
        }
    }

    private static List<ScreenerBar> BuildCleanBoxBreakoutBars(string symbol, int count)
    {
        var bars = new List<ScreenerBar>(count);
        for (int i = 0; i < count; i++)
        {
            var (o, h, l, c, v) = i switch
            {
                120 => (100m, 101m, 99m, 100m, 10m),
                121 => (100m, 111m, 98m, 108m, 10m),
                122 => (108m, 112m, 104m, 109m, 10m),
                123 => (109m, 116m, 107m, 114m, 60m),
                124 or 125 => (114m, 116m, 113m, 115m, 10m),
                126 => (115m, 116m, 90m, 92m, 10m),
                _ => (100m, 105m, 95m, 100m, 10m)
            };
            AppendBar(bars, o, h, l, c, v, symbol);
        }
        return bars;
    }

    private static List<ScreenerBar> BuildOscillatingBars(string symbol, int count,
        bool injectEarlyWarmupPivotAndPostWarmupTrough = false)
    {
        var bars = new List<ScreenerBar>(count);
        decimal price = 2000m;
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
            if (injectEarlyWarmupPivotAndPostWarmupTrough)
            {
                if (i == 10) lo -= unit * 50m;
                if (i == 238) lo -= unit * 5m;
            }
            AppendBar(bars, price, hi, lo, next, i >= 100 ? 4000m : 1000m, symbol);
            price = next;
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
