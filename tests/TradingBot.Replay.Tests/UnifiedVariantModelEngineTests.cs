using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class UnifiedVariantModelEngineTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AllTwentyApprovedSymbolsHavePositiveOkxTickSizes()
    {
        Assert.Equal(20, FourHourUniverse.AllSymbols.Count);
        foreach (string symbol in FourHourUniverse.AllSymbols)
        {
            Assert.True(FourHourSignalEngine.TryGetTickSize(symbol, out decimal tick), $"Missing tick for {symbol}.");
            Assert.True(tick > 0m, $"Invalid tick {tick} for {symbol}.");
        }
        Assert.False(FourHourSignalEngine.TryGetTickSize("PEPEUSDT", out _));
    }

    [Fact]
    public void EngineIsDeterministicNonOverlappingAndProducesValidAlternatives()
    {
        var bars = BuildTrendingHourlyBars("DOGEUSDT", count: 260);
        DateTimeOffset observed = bars[^1].CloseTime.Value.AddSeconds(1);

        var first = UnifiedVariantModelEngine.Evaluate("DOGEUSDT", bars, observed, TestContext.Current.CancellationToken);
        var second = UnifiedVariantModelEngine.Evaluate("DOGEUSDT", bars, observed, TestContext.Current.CancellationToken);

        Assert.Equal(first.Count, second.Count);
        Assert.Equal(first.Select(static t => t.SignalId), second.Select(static t => t.SignalId));
        Assert.Equal(first.Count, first.Select(static t => t.SignalId).Distinct(StringComparer.Ordinal).Count());
        Assert.NotEmpty(first);

        foreach (var group in first.GroupBy(static t => t.Variant, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(static t => t.DecisionUtc).ToArray();
            for (int i = 1; i < ordered.Length; i++)
            {
                DateTimeOffset prevEnd = ordered[i - 1].State == "Closed" && ordered[i - 1].ExitUtc.HasValue
                    ? ordered[i - 1].ExitUtc!.Value
                    : ordered[i - 1].State == "Expired"
                        ? ordered[i - 1].ExpiresUtc
                        : ordered[i - 1].DecisionUtc;
                if (ordered[i - 1].State is "Active" or "Pending" or "Ambiguous")
                    Assert.Fail($"Variant {group.Key} emitted a trade after an open/pending trade.");
                Assert.True(ordered[i].DecisionUtc > prevEnd,
                    $"Variant {group.Key} overlapped at {ordered[i].DecisionUtc:O} <= {prevEnd:O}.");
            }
        }

        foreach (UnifiedVariantTrade trade in first)
        {
            Assert.Equal("DOGEUSDT", trade.Symbol);
            Assert.True(trade.InitialStop > 0m);
            Assert.True(trade.CurrentStop > 0m);
            Assert.NotEmpty(trade.Stops);
            Assert.Equal(trade.InitialStop, trade.Stops[0].Price);
            Assert.Equal(trade.CurrentStop, trade.Stops[^1].Price);
            if (trade.State is "Active" or "Closed")
            {
                Assert.Equal(5, trade.ExitAlternatives.Count);
                Assert.Equal(
                    ["fixed-tp-1pct", "fixed-tp-2pct", "fixed-tp-3pct", "fixed-tp-5pct", "time-exit-48h"],
                    trade.ExitAlternatives.Select(static a => a.Model).Order(StringComparer.Ordinal).ToArray());
            }
        }
    }

    private static List<ScreenerBar> BuildTrendingHourlyBars(string symbol, int count)
    {
        var instrument = new InstrumentId(symbol);
        var list = new List<ScreenerBar>(count);
        decimal price = 0.10000m;
        for (int i = 0; i < count; i++)
        {
            DateTimeOffset open = Origin.AddHours(i);
            DateTimeOffset close = open.AddHours(1);
            decimal delta = i < 160 ? 0.00010m : (i < 190 ? 0.00120m : (i < 220 ? -0.00030m : 0.00080m));
            decimal next = Math.Max(0.05000m, price + delta);
            decimal hi = Math.Max(price, next) + 0.00040m;
            decimal lo = Math.Min(price, next) - 0.00040m;
            decimal vol = i >= 160 ? 5000m : 1000m;
            var bar = new Bar($"bar:{i}", instrument, new(close), new(open), new(close),
                new(price), new(hi), new(lo), new(next), new(vol));
            list.Add(new($"okx:{symbol}:1h", bar, vol * next, new(close), new(close), i + 1));
            price = next;
        }
        return list;
    }
}
