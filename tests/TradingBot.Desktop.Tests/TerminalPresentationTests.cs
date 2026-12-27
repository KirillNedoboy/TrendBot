using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class TerminalPresentationTests
{
    [Theory]
    [InlineData("DonchianFlowBreakout", "1h", false, true, "Нет фикс. TP · трейл. 21")]
    [InlineData("DonchianFlowBreakout", "1h", false, false, "Нет фикс. TP")]
    [InlineData("DonchianFlowBreakout", "1h", true, true, "120.00")]
    [InlineData("DonchianFlowBreakout", "30m", false, true, "Unknown")]
    [InlineData("VolatilityCompressionExpansion", "1h", false, true, "Unknown")]
    public void SignalTargetExplainsOnlyHourlyDonchianMissingStructuralTarget(string family,
        string timeframe, bool hasTarget, bool activeTrailing, string expected)
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        string id = new('b', 64);
        const string at = "2026-12-01T01:00:00Z";
        SignalOnlyInputReferenceView input = new("Setup", timeframe, "fixture", "v1", "bar:0",
            new('c', 64), at, at, 1);
        SignalOnlySignalCard signal = new(id, id, id, "BTCUSDT", "OKX", "Long", family, timeframe,
            "frozen", "frozen", "Confirmed", "Saved", "Experimental", "Unknown", new(timeframe, at, at),
            at, new(at, 1), null, new("anchor", input), new("Closed", "fixture", "v1", "bar:0", at, 100m),
            new("Ready", "v1", "v1", 14, 1m, 90m, hasTarget ? 120m : null, null, null),
            [input], hasTarget ? [] : ["model-target:unknown"], null, null, null, null, null);
        frame = frame with
        {
            View = frame.View with
            {
                Signals = [signal],
                ExitScenarios = [new(activeTrailing ? "Active" : "Closed",
                    DesktopFixtures.Scenario("trailing21", closed: !activeTrailing))]
            }
        };

        Assert.Equal(expected, Assert.Single(TerminalPresentation.Signals(frame)).DisplayTarget);
        if (family == "DonchianFlowBreakout" && timeframe == "1h")
        {
            SignalOnlySignalCard continuation = signal with
            {
                QualityReasons = [.. signal.QualityReasons, "donchian-continuation-v1"]
            };
            SignalRow followUp = Assert.Single(TerminalPresentation.Signals(frame with
            {
                View = frame.View with { Signals = [continuation], ExitScenarios = [] }
            }));
            Assert.Equal("Продолжение", followUp.State);
            Assert.Equal("Unknown", followUp.StatusKey);
            Assert.True(followUp.IsContinuation);
        }
    }


    [Fact]
    public void PerformanceExcludesContinuationButItsExitRemainsVisible()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        var modeledExit = DesktopFixtures.Scenario("fixed-target", closed: true);
        frame = frame with { View = frame.View with { ExitScenarios = [new("Closed", modeledExit)] } };
        DesktopStreamJournal stream = new(frame.Selection, frame.Snapshot, frame.View, null, null, null);
        DesktopJournalState journal = new(DesktopScope.Local, [stream], [], DesktopFixtures.Origin, null);
        SignalRow row = new(modeledExit.SignalId, "", StrategyPerformance.Donchian, "Long", "", "", "", "")
        {
            Timeframe = "1h",
            Sample = StrategyPerformance.Observed
        };
        Assert.Single(TerminalPresentation.Exits(frame));
        StrategyPerformance Performance(SignalRow value) => Assert.Single(StrategyPerformance.Project(journal, [value]),
            p => p.Family == StrategyPerformance.Donchian);
        Assert.Equal(19m, Performance(row).NetPoints);
        StrategyPerformance excluded = Performance(row with { IsContinuation = true });
        Assert.Equal(0, excluded.Signals);
        Assert.Equal(0, excluded.Completed);
        Assert.Null(excluded.NetPoints);
    }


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
