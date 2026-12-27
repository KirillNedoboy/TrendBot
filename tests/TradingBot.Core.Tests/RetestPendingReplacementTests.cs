using Xunit;

namespace TradingBot.Core.Tests;

public sealed class RetestPendingReplacementTests
{
    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void FreshRetestBreakoutReplacesAnOtherwiseConfirmablePendingSetup(Direction side)
    {
        const int start = 180;
        var bars = Enumerable.Range(0, start).Select(i =>
        {
            decimal close = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
            return BarAt(i, close, close - wick, close + wick);
        }).ToList();
        bars.Add(BarAt(start, 120m, 119m, 122m));
        bars.Add(BarAt(start + 1, 119.5m, 118.9m, 120m));
        Assert.Equal("awaiting-confirmation", Evaluate(bars)[^1].State);

        // Above the old trigger (120), but below the current channel high (122).
        bars.Add(BarAt(start + 2, 121m, 120m, 121.5m, 12m));
        var control = Evaluate(bars)[^1];
        Assert.Equal(side, control.Signal);
        Assert.Equal(start, control.SetupIndex);

        // Same time and volume; now also breaks the current channel, so replace first.
        bars[^1] = BarAt(start + 2, 123m, 122.5m, 125m, 12m);
        var replacement = Evaluate(bars)[^1];
        Assert.Equal("awaiting-retest", replacement.State);
        Assert.Null(replacement.Signal);

        bars.Add(BarAt(start + 3, 122.5m, 122m, 123m));
        bars.Add(BarAt(start + 4, 124m, 123m, 124.5m, 12m));
        var signal = Assert.Single(Evaluate(bars), frame => frame.Signal.HasValue);
        Assert.Equal(side, signal.Signal);
        Assert.Equal(start + 2, signal.SetupIndex);

        static IReadOnlyList<ConfirmedBreakoutFrame> Evaluate(List<ScreenerBar> path) =>
            ConfirmedBreakoutStrategy.Evaluate(path, ConfirmedBreakoutMode.Retest);

        ScreenerBar BarAt(int index, decimal close, decimal low, decimal high, decimal volume = 10m)
        {
            if (side == Direction.Short)
                (close, low, high) = (300m - close, 300m - high, 300m - low);
            UtcTimestamp open = new(DateTimeOffset.UnixEpoch.AddHours(index * 4));
            UtcTimestamp end = new(open.Value.AddHours(4));
            Bar bar = new($"fixture-{index}", new("TEST"), end, open, end, new(close),
                new(high), new(low), new(close), new(volume));
            return new("fixture", bar, close * volume, end, end, index);
        }
    }
}
