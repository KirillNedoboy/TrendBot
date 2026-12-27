using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistoryGeometryTests
{
    private static readonly DateTimeOffset Start = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static GeometryBar[] Bars(int[] prices, string code = "1d")
    {
        BarInterval interval = new(code);
        DateTimeOffset at = Start;
        return prices.Select((p, i) =>
        {
            DateTimeOffset open = at;
            at = interval.EndExclusive(open);
            return new GeometryBar(open, at, at, p + 1m, p - 1m, "rev-" + i);
        }).ToArray();
    }

    [Fact]
    public void MonthlyConfirmationWaitsForTheLatestAvailabilityInTheWindow()
    {
        var bars = Bars([10, 20, 12, 11], "1M");
        var delayed = bars[2].EndUtc.AddDays(1);
        bars[0] = bars[0] with { AvailableUtc = delayed };
        var interval = new BarInterval("1M");
        Assert.Empty(HistoryGeometry.Analyze(bars, interval, delayed.AddTicks(-1), 1).Pivots);
        var pivot = Assert.Single(HistoryGeometry.Analyze(bars, interval, delayed, 1).Pivots);
        Assert.Equal(bars[1].OpenUtc, pivot.OpenUtc);
        Assert.Equal(delayed, pivot.ConfirmedUtc);
        Assert.True(pivot.High);
    }

    [Fact]
    public void FutureMutationDoesNotChangeThePointInTimeEvidence()
    {
        var bars = Bars([10, 20, 12, 18, 13, 23, 12, 22, 14]);
        var cut = bars[5].EndUtc;
        var interval = new BarInterval("1d");
        var before = HistoryGeometry.Analyze(bars, interval, cut, 1);
        bars[6] = bars[6] with { High = 2000, Low = 1 };
        var after = HistoryGeometry.Analyze(bars, interval, cut, 1);
        Assert.NotEmpty(before.Pivots);
        Assert.Equal(before.Pivots, after.Pivots);
        Assert.Equal(before.Lines.Select(x => x with { Anchors = [] }), after.Lines.Select(x => x with { Anchors = [] }));
        Assert.Equal(before.Fibonacci, after.Fibonacci);
    }

    [Fact]
    public void FibUsesTheLastAlternatingConfirmedLegAndRetainsItsAnchors()
    {
        var bars = Bars([15, 10, 14, 21, 18, 17]);
        var result = HistoryGeometry.Analyze(bars, new("1d"), bars[^1].EndUtc, 1);
        var level = Assert.Single(result.Fibonacci, l => l.Ratio == 0.5m);
        Assert.True(level.EndAnchor.High);
        Assert.Equal(15.5m, level.Price);
        Assert.Equal(bars[4].EndUtc, level.EndAnchor.ConfirmedUtc);
    }

    [Fact]
    public void TiesAndMissingIntervalsDoNotCreatePivots()
    {
        var bars = Bars([10, 15, 15, 12, 11, 14, 30]);
        bars = bars.Where((_, i) => i != 5).ToArray();
        Assert.Empty(HistoryGeometry.Analyze(bars, new("1d"), bars[^1].EndUtc, 1).Pivots);
    }

    [Fact]
    public void ParallelFitsDescribeObservedChannelWithoutAProjectedIntersection()
    {
        var bars = Bars([15, 11, 21, 13, 23, 15, 25, 17, 27, 19, 22, 23, 23]);
        var result = HistoryGeometry.Analyze(bars, new("1d"), bars[^1].EndUtc, 1);
        Assert.Equal(2, result.Lines.Count(l => l.Channel && !l.Log));
        Assert.Equal(2, result.Lines.Count(l => l.Channel && l.Log));
        Assert.All(result.Lines, line =>
        {
            Assert.True(line.EndUtc < bars[^1].EndUtc);
            Assert.NotEmpty(line.Anchors);
            Assert.True(line.StartUtc <= line.EndUtc);
            Assert.True(line.StartPrice > 0 && line.EndPrice > 0);
        });
    }
}
