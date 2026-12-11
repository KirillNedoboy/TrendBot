using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class TerminalPresentationTests
{
    [Fact]
    public void SharedEntryAlternativesKeepTheirOwnStateProtectionAndModeledOutcome()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        frame = frame with
        {
            View = frame.View with
            {
                ExitScenarios = [new("Closed", DesktopFixtures.Scenario("fixed-target", closed: true)),
                new("Active", DesktopFixtures.Scenario("trailing21", closed: false))]
            }
        };
        IReadOnlyList<ExitRow> rows = TerminalPresentation.Exits(frame);
        Assert.Equal(2, rows.Count);
        Assert.Equal(rows[0].SignalId, rows[1].SignalId);
        Assert.Equal("Closed", rows[0].State);
        Assert.Equal("Active", rows[1].State);
        Assert.Equal("90", rows[1].InitialStop);
        Assert.Equal("95", rows[1].CurrentStop);
        Assert.Equal("Unknown", rows[1].NetBase);
        Assert.Equal("19.0000%", rows[0].NetBase);
    }

    [Fact]
    public void PolicyStatisticsAreNotSummedIntoAnIndependentTradePortfolio()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        SignalOnlyExitStatistics fixedTarget = new("DonchianFlowBreakout", "30m", "fixed-target", "frozen-v1",
            1, 1, new Dictionary<string, int>(), 0, 1, 1, 0, 0, 0, 0, 0, 0, 2m, 1.8m, 1.7m, 1.5m);
        frame = frame with
        {
            View = frame.View with
            {
                ExitStatistics = [fixedTarget,
            fixedTarget with { PolicyKey = "trailing21", MeanGrossPercent = -1m, MeanNetBasePercent = -1.2m, Profitable = 0, Losing = 1 }]
            }
        };
        IReadOnlyList<StatisticRow> rows = TerminalPresentation.Statistics(frame);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(1, row.Opportunities));
        Assert.Equal("1.8000%", rows[0].Base);
        Assert.Equal("-1.2000%", rows[1].Base);
        Assert.Equal(1, rows[0].Wins);
        Assert.Equal(1, rows[1].Losses);
    }

    [Fact]
    public void RefreshAndLayerChangesPreserveTheUsersSharedHorizontalViewport()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        using TerminalChartDocument chart = new();
        chart.Update(frame, new HashSet<string>(), null, resetView: true);
        double left = frame.Candles[5].ClosedAt.UtcDateTime.ToOADate();
        double right = frame.Candles[10].ClosedAt.UtcDateTime.ToOADate();
        chart.Plots[0].Axes.SetLimitsX(left, right);
        chart.Update(frame with { CommitHash = new string('e', 64) }, new HashSet<string> { "kemad" }, null, resetView: false);
        Assert.All(chart.Plots, plot =>
        {
            Assert.Equal(left, plot.Axes.GetLimits().Left);
            Assert.Equal(right, plot.Axes.GetLimits().Right);
        });
    }

    [Fact]
    public void PrependingHistoricalCandlesKeepsTheSameAbsoluteViewport()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        using TerminalChartDocument chart = new();
        chart.Update(frame, new HashSet<string>(), null, resetView: true);
        double left = frame.Candles[5].ClosedAt.UtcDateTime.ToOADate();
        double right = frame.Candles[10].ClosedAt.UtcDateTime.ToOADate();
        chart.Plots[0].Axes.SetLimitsX(left, right);
        DesktopCandle[] older = frame.Candles.Take(5).Select((c, i) => c with
        {
            EventId = "older:" + i,
            OpenAt = c.OpenAt - TimeSpan.FromDays(1),
            ClosedAt = c.ClosedAt - TimeSpan.FromDays(1),
            AvailableAt = c.AvailableAt - TimeSpan.FromDays(1)
        }).ToArray();
        DesktopFrame extended = frame with
        {
            Candles = older.Concat(frame.Candles).ToArray(),
            Overlays = older.Select(c => new SavedOverlayPoint(c.EventId, c.ClosedAt, null, null, [])).Concat(frame.Overlays).ToArray()
        };
        chart.Update(extended, new HashSet<string>(), null, resetView: false);
        Assert.All(chart.Plots, plot =>
        {
            Assert.Equal(left, plot.Axes.GetLimits().Left);
            Assert.Equal(right, plot.Axes.GetLimits().Right);
        });
    }

    [Fact]
    public void DesktopDoesNotReferenceAnAnalyticalOrExecutionApplication()
    {
        string?[] references = typeof(TerminalViewModel).Assembly.GetReferencedAssemblies()
            .Where(a => a.Name?.StartsWith("TradingBot.", StringComparison.Ordinal) == true).Select(a => a.Name).ToArray();
        Assert.Contains("TradingBot.Infrastructure", references);
        Assert.DoesNotContain("TradingBot.App", references);
        Assert.DoesNotContain("TradingBot.Backtesting", references);
    }

    [Fact]
    public void DisplayFormattingUsesConsistentPricePrecisionAndShortIdentifiers()
    {
        Assert.Equal("47292.70", DisplayText.Price(47292.7m));
        Assert.Equal("46656.96", DisplayText.Price(46656.9640m));
        Assert.Equal("59.98", DisplayText.Price(59.9787113m));
        Assert.Equal("1.235", DisplayText.Price(1.23456m));
        Assert.Equal("0.8102", DisplayText.Price(0.8102m));
        Assert.Equal("Unknown", DisplayText.Price(null));
        Assert.Equal("f62cb1e8…", DisplayText.ShortId("f62cb1e8505e428f14ba57f227352f23"));
        Assert.Equal("short-id", DisplayText.ShortId("short-id"));
        Assert.Equal("Unknown", DisplayText.ShortId(null));
    }
}
