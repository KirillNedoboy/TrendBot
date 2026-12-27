using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public class FilledSignalExitModelsTests
{
    private static readonly int[] FirstTwo = [1, 2];
    private static readonly int[] FirstThree = [1, 2, 3];
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(Direction.Long, 1)]
    [InlineData(Direction.Short, 1)]
    [InlineData(Direction.Long, 2)]
    [InlineData(Direction.Short, 2)]
    [InlineData(Direction.Long, 3)]
    [InlineData(Direction.Short, 3)]
    [InlineData(Direction.Long, 5)]
    [InlineData(Direction.Short, 5)]
    public void ConfirmedFillUsesOwnEntryAndTickAndFixedInitialStop(Direction side, int pct)
    {
        decimal entry = 100.03m, initial = side == Direction.Long ? 94m : 108m;
        var r = Run($"fixed-tp-{pct}pct", side, entry, initial,
            [Bar(0, 100.03m, side == Direction.Long ? 106m : 100.05m, side == Direction.Long ? 99m : 94m, 100m)]);
        decimal raw = entry * (1m + (side == Direction.Long ? pct : -pct) / 100m);
        decimal expected = (side == Direction.Long ? decimal.Ceiling(raw * 10m) : decimal.Floor(raw * 10m)) / 10m;
        Assert.Equal(ResearchHoldingState.Closed, r.Holding.State);
        Assert.Equal(initial, r.Holding.LastStop);
        Assert.Equal(expected, r.ExitPrice);
        Assert.Equal(expected, r.Target);
        Assert.Equal(100m * (side == Direction.Long ? expected - entry : entry - expected) / entry,
            decimal.Round(r.Holding.GrossPriceReturnPercent!.Value, 20), 18);
        Assert.Contains(pct, r.ReachedPercent);
        Assert.Null(r.MarkPrice);
        Assert.Null(r.Holding.NetPriceReturnPercent); // Costs are applied by the caller using its existing cost profile.
    }

    [Theory]
    [InlineData("time-exit-48h", 48)]
    [InlineData("fixed-tp-5pct", 96)]
    public void TimeExitRequiresFirstAvailableOpeningAndIsNotExpiredOrLastClose(string key, int hours)
    {
        var bars = Enumerable.Range(0, hours).Select(i => Bar(i, 100, 101, 99, 100)).ToList();
        var active = Run(key, Direction.Long, 100, 95, bars);
        Assert.Equal(ResearchHoldingState.Censored, active.Holding.State);
        Assert.Null(active.ExitPrice);
        Assert.Equal(0m, active.MarkGrossPercent);
        bars.Add(Bar(hours, 102, 105, 92, 95));
        var closed = Run(key, Direction.Long, 100, 95, bars);
        Assert.Equal(ResearchHoldingState.Closed, closed.Holding.State);
        Assert.Equal(102m, closed.ExitPrice);
        Assert.Equal(Start.AddHours(hours), closed.Holding.ExitedAt!.Value);
        Assert.Equal("time-exit-first-eligible-open", closed.Holding.Reason);
        Assert.Equal(2m, closed.Holding.MaximumFavorablePercent);
    }

    [Fact]
    public void StopGapsBeforeDeadlinePriceAndOldBarsCannotPolluteNewEntry()
    {
        var r = Run("time-exit-48h", Direction.Long, 100, 95,
            [Bar(-1, 100, 250, 3, 100), Bar(0, 100, 102, 99, 101), Bar(1, 94, 150, 90, 100)]);
        Assert.Equal(94m, r.ExitPrice);
        Assert.Equal(Start.AddHours(1), r.Holding.ExitedAt!.Value);
        Assert.Equal(-6m, r.Holding.GrossPriceReturnPercent);
        Assert.Equal(FirstTwo, r.ReachedPercent);
        Assert.Empty(r.UnknownPercent);
    }

    [Fact]
    public void UnknownIntrabarOrderIsNeverAWinAndNoDuplicateTouchCredit()
    {
        var r = Run("fixed-tp-3pct", Direction.Short, 100, 104, [Bar(0, 100, 105, 97, 100)]);
        Assert.Equal(ResearchHoldingState.Ambiguous, r.Holding.State);
        Assert.Null(r.ExitPrice);
        Assert.Null(r.Holding.GrossPriceReturnPercent);
        Assert.Empty(r.ReachedPercent);
        Assert.Equal(FirstThree, r.UnknownPercent);
        Assert.DoesNotContain(5, r.UnknownPercent);
    }

    [Fact]
    public void NoFictitiousTickOrZeroOrPostExitExcursion()
    {
        var px = new[] { Bar(0, 100, 102, 88, 100) };
        var r = Run("fixed-tp-1pct", Direction.Long, 100, 95, px, tick: null);
        Assert.Equal(ResearchHoldingState.MissingPath, r.Holding.State);
        Assert.Null(r.Target);
        var gap = Run("fixed-tp-3pct", Direction.Short, 100, 105, [Bar(0, 100, 102, 99, 100), Bar(2, 100, 106, 95, 100)]);
        Assert.Equal(ResearchHoldingState.MissingPath, gap.Holding.State);
        var invalid = Run("time-exit-48h", Direction.Long, 100, 101, px);
        Assert.Equal(ResearchHoldingState.Rejected, invalid.Holding.State);
        Assert.Null(invalid.Holding.Entry);
        Assert.Null(invalid.ExitPrice);
    }

    [Fact]
    public void FutureEvidenceExcludedAndReevaluationAfterRestartPreservesResult()
    {
        var bars = new[] { Bar(0, 100, 100.5m, 99, 100.25m), Bar(1, 100, 105, 99, 104, extraDelay: 1) };
        var prefix = Run("fixed-tp-2pct", Direction.Long, 100, 95, bars, asOf: Start.AddHours(2));
        Assert.Equal(ResearchHoldingState.Censored, prefix.Holding.State);
        Assert.Equal(.25m, prefix.MarkGrossPercent);
        Assert.Null(prefix.Holding.GrossPriceReturnPercent);
        var full = Run("fixed-tp-2pct", Direction.Long, 100, 95, bars, asOf: Start.AddHours(3));
        var repeated = Run("fixed-tp-2pct", Direction.Long, 100, 95, bars.ToArray(), asOf: Start.AddHours(3));
        Assert.Equal(102m, full.ExitPrice);
        Assert.Equal(full.Holding, repeated.Holding);
        Assert.Equal(full.ReachedPercent.ToArray(), repeated.ReachedPercent.ToArray());
        Assert.Equal(2m, full.Holding.MaximumFavorablePercent);
    }

    [Theory]
    [InlineData(94, 94, "gap-through-initial-stop")]
    [InlineData(108, 105, "target-open-conservative-reference")]
    [InlineData(102, 102, "time-exit-first-eligible-open")]
    public void RestingProtectionThenRestingTargetPrecedeClockOnExactDeadlineOpen(int open, int price, string reason)
    {
        var bars = Enumerable.Range(0, 96).Select(i => Bar(i, 100, 101, 99, 100)).ToList();
        bars.Add(Bar(96, open, open + 1, open - 1, open));
        var r = Run("fixed-tp-5pct", Direction.Long, 100, 95, bars);
        Assert.Equal(reason, r.Holding.Reason);
        Assert.Equal((decimal)price, r.ExitPrice);
        Assert.Equal(Start.AddHours(96), r.Holding.ExitedAt!.Value);
    }

    private static FilledSignalExitResult Run(string key, Direction d, decimal entry, decimal stop,
        IReadOnlyList<ScreenerBar> bars, decimal? tick = .1m, DateTimeOffset? asOf = null) =>
        FilledSignalExitModels.Observe(key, d, entry, new(Start), stop, tick, bars, new(asOf ?? Start.AddDays(10)));

    private static ScreenerBar Bar(int hour, decimal open, decimal high, decimal low, decimal close, int extraDelay = 0)
    {
        UtcTimestamp a = new(Start.AddHours(hour)), b = new(Start.AddHours(hour + 1)), available = new(b.Value.AddHours(extraDelay));
        Bar bar = new($"s-{hour}", new("FIXTURE"), b, a, b, new(open), new(high), new(low), new(close), new(1));
        return new("fixture", bar, 100m, available, available, hour + 10);
    }
}
