using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class DailyMarketMapTests
{
    private static GeometryBar[] Bars()
    {
        int[] prices = [100, 105, 112, 130, 112, 105, 98, 85, 98, 105, 113, 120, 109, 102, 93,
            76, 94, 100, 108, 123, 112, 102, 94, 90, 96, 100, 102, 103, 105, 107];
        DateTimeOffset start = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        return prices.Select((p, i) => new GeometryBar(start.AddDays(i), start.AddDays(i + 1),
            start.AddDays(i + 1), p + 1m, p - 1m, "rev-" + i, p)).ToArray();
    }

    private static DailyMarketMap Replay(GeometryBar[] bars, DateTimeOffset cut)
        => DailyMarketMap.Build(HistoryGeometry.Analyze(bars, new("1d"), cut, 3), bars, cut, true);

    [Fact]
    public void FixedCutIgnoresBothAnUnclosedBarAndALateArrivalRegardlessOfInputOrder()
    {
        var bars = Bars();
        var cut = bars[^2].EndUtc;
        var expected = Replay(bars[..^2], cut);
        Assert.Equal(2, expected.Paths.Length);
        bars[^2] = bars[^2] with { High = 5000m, Close = 4999m, AvailableUtc = cut.AddTicks(1) };
        bars[^1] = bars[^1] with { Low = 1m, Close = 2m, AvailableUtc = cut };
        Array.Reverse(bars);
        var actual = Replay(bars, cut);
        Assert.Equal(expected.Zones, actual.Zones);
        Assert.Equal(expected.Paths, actual.Paths);
    }

    [Fact]
    public void OptInPathsRunFromTheBreakoutEdgeToTheNextFacingEdgeWithoutChangingZones()
    {
        var bars = Bars();
        var cut = bars[^2].EndUtc;
        var evidence = HistoryGeometry.Analyze(bars, new("1d"), cut, 3);
        var plain = DailyMarketMap.Build(evidence, bars, cut);
        Assert.Empty(plain.Paths);
        var map = DailyMarketMap.Build(evidence, bars, cut, true);
        Assert.Equal(plain.Zones, map.Zones);
        Assert.Equal(4, map.Zones.Length);
        Assert.All(map.Zones, zone => Assert.True(zone.Anchor.ConfirmedUtc <= cut));
        var up = Assert.Single(map.Paths, p => p.Above);
        var down = Assert.Single(map.Paths, p => !p.Above);
        Assert.Equal(121m, up.First.Anchor.Price);
        Assert.Equal(89m, down.First.Anchor.Price);
        Assert.Equal(up.First.Upper, up.Trigger);
        Assert.Equal(up.Next.Lower, up.Destination);
        Assert.Equal(down.First.Lower, down.Trigger);
        Assert.Equal(down.Next.Upper, down.Destination);
        Assert.True(up.First.Lower > 105m && up.Trigger < up.Destination);
        Assert.True(down.First.Upper < 105m && down.Trigger > down.Destination);
    }

    [Fact]
    public void SingleSupportHasNoDownsidePathEvenWhenTwoResistancesAreAvailable()
    {
        var bars = Bars();
        var cut = bars[14].EndUtc;
        var map = Replay(bars, cut);
        Assert.Single(map.Zones, z => !z.Anchor.High);
        Assert.True(Assert.Single(map.Paths).Above);
        Assert.Empty(Replay(bars, cut.AddTicks(-1)).Paths);
    }

    [Fact]
    public void ARecentGapDoesNotRecycleEarlierZonesIntoNewArrows()
    {
        var bars = Bars();
        var cut = bars[^2].EndUtc;
        Assert.NotEmpty(Replay(bars, cut).Paths);
        var gap = bars.Where((_, i) => i != 24).ToArray();
        var afterGap = Replay(gap, cut);
        Assert.Empty(afterGap.Zones);
        Assert.Empty(afterGap.Paths);
    }
}
