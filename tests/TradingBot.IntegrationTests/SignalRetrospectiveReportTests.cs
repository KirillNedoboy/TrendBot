using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalRetrospectiveReportTests
{
    [Fact]
    public void UnknownCostsAndAmbiguousPathsCannotBecomeZeroReturnsOrAccountPnl()
    {
        const string exit = "fixture-exit";
        SignalResearchObservation[] rows = [Row(ResearchHoldingState.Closed, 4m), Row(ResearchHoldingState.Closed, -2m),
            Row(ResearchHoldingState.Ambiguous, null), Row(ResearchHoldingState.Censored, null)];
        SignalResearchMetrics result = SignalRetrospectiveReport.Calculate(rows, exit);
        Assert.Equal(4, result.Unique);
        Assert.Equal(2, result.Closed);
        Assert.Equal(1m, result.GrossExpectancyPercent);
        Assert.Equal(2m, result.GrossProfitFactor);
        Assert.Equal(0.5m, result.GrossWinRate);
        Assert.Equal(1, result.Ambiguous);
        Assert.Equal(1, result.Censored);
        Assert.Equal(0.25m, result.AmbiguousPathFraction);
        Assert.Equal(0.5m, result.UnknownPathFraction);
        Assert.Equal(0m, result.UnknownGeometryFraction);
        Assert.Null(result.NetExpectancyPercent);
        Assert.Null(result.NetPnl);
        Assert.Null(result.MaximumNetDrawdownPercent);
    }

    [Fact]
    public void KnownNetPriceReturnsDoNotInventAccountPnlOrPortfolioDrawdown()
    {
        SignalResearchMetrics result = SignalRetrospectiveReport.Calculate(
            [Row(ResearchHoldingState.Closed, 4m, 3.75m), Row(ResearchHoldingState.Closed, -2m, -2.25m)], "fixture-exit");
        Assert.Equal(0.75m, result.NetExpectancyPercent);
        Assert.Null(result.NetPnl);
        Assert.Null(result.MaximumNetDrawdownPercent);
    }

    [Fact]
    public void PartialCostCoverageCannotBecomeAFullSampleNetExpectation()
    {
        SignalResearchMetrics result = SignalRetrospectiveReport.Calculate(
            [Row(ResearchHoldingState.Closed, 4m, 3.75m), Row(ResearchHoldingState.Closed, -2m)], "fixture-exit");
        Assert.Null(result.NetExpectancyPercent);
        Assert.Equal(1m, result.GrossExpectancyPercent);
    }

    private static SignalResearchObservation Row(ResearchHoldingState state, decimal? gross, decimal? net = null)
    {
        UtcTimestamp time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return new("fixture", "oos", "BTCUSDT", "15m", "1h", "fixture", SetupType.FlowAtrRecovery, Direction.Long,
            "fixture-" + state + "-" + gross, false, time, time, MarketRegime.Unknown, StructuralDirection.Unknown,
            100m, 98m, 110m, TradePlanState.Ready, new([]), 0.5m, 1m, null,
            new([new("fixture-exit", state, time, time, 100m, 98m, gross, net, -2m, 4m, 1m, "fixture")]));
    }
}
