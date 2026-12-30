using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class AmbiguousOccupancyRegressionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void UnifiedVariantModelEngineUnblocksSymbolAfterAmbiguousSameBarStopAndTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<ScreenerBar> bars = BuildTwoFailedBreakoutsWithAmbiguousFirst("TRXUSDT");
        DateTimeOffset observed = bars[^1].CloseTime.Value;

        IReadOnlyList<UnifiedVariantTrade> trades = UnifiedVariantModelEngine.Evaluate(
            "TRXUSDT", bars, observed, enableAcceptedBreakoutV2: false, ct);

        UnifiedVariantTrade[] fb = trades
            .Where(static t => t.Variant == "failed-breakout-reversal-candidate")
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();

        Assert.True(fb.Length >= 2, $"Expected at least 2 failed-breakout trades after Ambiguous bar close, got {fb.Length}.");
        Assert.Equal("Ambiguous", fb[0].State);
        Assert.Equal("same-bar-stop-and-target", fb[0].Reason);
        Assert.Null(fb[0].ExitUtc);
        Assert.Null(fb[0].ExitPrice);
        Assert.Null(fb[0].GrossPercent);
        Assert.Null(fb[0].NetPercent);
        Assert.True(fb[1].DecisionUtc > fb[0].DecisionUtc.AddHours(1));
        Assert.Equal(fb.Length, fb.Select(static t => t.SignalId).Distinct(StringComparer.Ordinal).Count());

        // Verify exact UnifiedVariantBook contract validation still accepts Ambiguous + subsequent Closed/Active trade.
        var stream = new FourHourSeries("TRXUSDT", "ready", null, observed, "warmup", "warmup", [], [])
        {
            LastSequence = bars[^1].StableSequence,
            PrefixHash = new string('A', 64)
        };
        var book = new FourHourBook(1, observed, "running", "okx", "none",
            new[] { stream }.Concat(FourHourUniverse.AllSymbols.Where(static s => s != "TRXUSDT")
                .Select(static s => new FourHourSeries(s, "error", "test", null, "warmup", "warmup", [], [])))
            .ToArray());
        string journalSha = new string('B', 64);
        var variantBook = UnifiedVariantBook.Create(journalSha, observed, fb);
        variantBook.Validate(book, journalSha);
    }

    [Fact]
    public void FailedBreakoutV2ReplayUnblocksSymbolAfterAmbiguousBarAndPreservesPrefixInvariance()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<ScreenerBar> bars = BuildTwoFailedBreakoutsWithAmbiguousFirst("TRXUSDT");
        var policy = new FailedBreakoutV2Policy("fb-test", null, null, null, null, null, null);

        IReadOnlyList<FailedBreakoutV2Trade> full = FailedBreakoutV2Replay.EvaluateSymbol(
            "TRXUSDT", bars, policy, ct);
        Assert.True(full.Count >= 2);
        Assert.Equal("Ambiguous", full[0].State);
        Assert.Equal("same-bar-stop-and-target", full[0].Reason);
        Assert.Null(full[0].ExitUtc);
        Assert.Equal(full.Count, full.Select(static t => t.SignalId).Distinct(StringComparer.Ordinal).Count());

        // Prefix invariance: decisions emitted strictly inside prefix [0..75] must not change when future bars are added.
        int cutLen = 76;
        IReadOnlyList<FailedBreakoutV2Trade> prefix = FailedBreakoutV2Replay.EvaluateSymbol(
            "TRXUSDT", bars.Take(cutLen).ToArray(), policy, ct);
        DateTimeOffset cutClose = bars[cutLen - 1].CloseTime.Value;
        Assert.Equal(prefix[0].SignalId, full[0].SignalId);
        Assert.Equal(prefix[0].InitialStop, full[0].InitialStop);
        Assert.Equal(prefix[0].Target, full[0].Target);
        Assert.All(full.Where(t => t.DecisionUtc <= cutClose),
            t => Assert.Contains(prefix, p => p.SignalId == t.SignalId));
    }

    [Fact]
    public void MissingHourlyBarGapDoesNotFabricateSignalAndPreservesValidState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<ScreenerBar> bars = BuildTwoFailedBreakoutsWithAmbiguousFirst("ADAUSDT");
        // Drop one bar right inside the first 55-bar Donchian lookback window.
        bars.RemoveAt(30);
        Assert.Throws<ArgumentException>(() => UnifiedVariantModelEngine.Evaluate(
            "ADAUSDT", bars, bars[^1].CloseTime.Value, enableAcceptedBreakoutV2: false, ct));
    }

    private static List<ScreenerBar> BuildTwoFailedBreakoutsWithAmbiguousFirst(string symbol)
    {
        var list = new List<ScreenerBar>(160);
        // 70 bars ranging [95, 105] (channel midpoint = 100).
        for (int i = 0; i < 70; i++)
            AppendBar(list, 100m, 105m, 95m, 100m, 1000m, symbol);

        // Bar 70: false breakdown below 95 (low=93), close back inside at 97 -> Long (SL ~92.99, TP=100).
        AppendBar(list, 98m, 98.5m, 93m, 97m, 3000m, symbol);
        // Bar 71 (entry open=97): hits BOTH SL (<92.99) AND TP (>=100) in the same 1H bar -> Ambiguous!
        AppendBar(list, 97m, 101m, 92m, 98m, 5000m, symbol);

        // 10 quiet bars inside range [95, 105].
        for (int i = 0; i < 10; i++)
            AppendBar(list, 99m, 101m, 98m, 99m, 1000m, symbol);

        // Bar 82: second false breakdown below 93 (current 55-bar low=92! Use low=90, close=96 -> Long).
        AppendBar(list, 97m, 97.5m, 90m, 96m, 3500m, symbol);
        // Bar 83: clean entry & TP hit (open=96, low=95, high=102, close=101).
        AppendBar(list, 96m, 102m, 95m, 101m, 2500m, symbol);

        for (int i = 0; i < 30; i++)
            AppendBar(list, 101m, 101.5m, 100.5m, 101m, 1000m, symbol);

        return list;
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
