using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class MacroMarketMapTests
{
    private static GeometryBar[] Bars(BarInterval interval, int count, Func<int, decimal> price)
    {
        DateTimeOffset at = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero); // Monday, first day of the month
        return Enumerable.Range(0, count).Select(i =>
        {
            DateTimeOffset open = at;
            at = interval.EndExclusive(open);
            decimal value = price(i);
            return new GeometryBar(open, at, at, value + 1m, value - 1m, "bar-" + i, value);
        }).ToArray();
    }

    private static DailyMarketMap Map(BarInterval interval, GeometryBar[] bars, DateTimeOffset cut)
        => DailyMarketMap.Build(HistoryGeometry.Analyze(bars, interval, cut, 3, showLatestContext: true),
            bars, cut, true, interval);

    [Theory]
    [InlineData("1d", 366)]
    [InlineData("1w", 208)]
    [InlineData("1M", 96)]
    public void WindowsAreCountedInNativeBarsAndDoNotManufactureOtherLevels(string code, int window)
    {
        BarInterval interval = new(code);
        var bars = Bars(interval, window + 4, i => i == 3 ? 150m : 100m);
        var map = Map(interval, bars, bars[^2].EndUtc);
        Assert.Equal(bars[3].OpenUtc, Assert.Single(map.Zones).Anchor.OpenUtc);
        Assert.Empty(map.Paths);
        Assert.Empty(Map(interval, bars, bars[^1].EndUtc).Zones);
    }

    [Theory]
    [InlineData("1w")]
    [InlineData("1M")]
    public void AGapDuplicateOrDelayedBarResetsTheContinuousMacroWindow(string code)
    {
        BarInterval interval = new(code);
        var bars = Bars(interval, 70, i => i switch { 3 => 150m, 11 => 130m, _ => 100m });
        var cut = bars[^1].EndUtc;
        Assert.True(Assert.Single(Map(interval, bars, cut).Paths).Above);
        Assert.Empty(Map(interval, [.. bars, bars[60]], cut).Zones);
        Assert.Empty(Map(interval, bars.Where((_, i) => i != 60).ToArray(), cut).Zones);
        bars[60] = bars[60] with { AvailableUtc = cut.AddTicks(1) };
        Assert.Empty(Map(interval, bars, cut).Zones);
        Assert.True(Assert.Single(Map(interval, bars, cut.AddTicks(1)).Paths).Above);
    }

    [Fact]
    public void DailyContextUsesALongerButBoundedChannelWithoutExtendingPastTheCut()
    {
        BarInterval interval = new("1d");
        var bars = Bars(interval, 400, i => (i % 10) switch { 3 => 110m, 8 => 90m, _ => 100m });
        var cut = bars[^2].EndUtc;
        var result = HistoryGeometry.Analyze(bars, interval, cut, 3, showLatestContext: true);
        Assert.Equal(4, result.Lines.Count(l => l.Channel));
        Assert.All(result.Lines.Where(l => l.Channel), line =>
        {
            Assert.Equal(48, line.Anchors.Count);
            Assert.True(line.ContextStartUtc >= bars[^367].OpenUtc);
            Assert.Equal(bars[^2].OpenUtc, line.EndUtc);
            Assert.True(line.ContextStartUtc < line.StartUtc);
        });
    }
}
