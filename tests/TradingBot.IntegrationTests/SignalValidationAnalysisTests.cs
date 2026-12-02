using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalValidationAnalysisTests
{
    private static readonly SignalValidationCost Cost = new("synthetic-nonzero-cost", 4m, 4m, 1m, 1m, 0m);

    [Theory]
    [InlineData(Direction.Long, 1, 0.8794)]
    [InlineData(Direction.Short, 1, 0.8806)]
    [InlineData(Direction.Long, -1, -1.1194)]
    [InlineData(Direction.Short, -1, -1.1206)]
    public void CostsUseSignedExitNotional(Direction direction, int gross, double expected) =>
        Assert.Equal((decimal)expected, SignalValidationAnalysis.ModeledNet(direction, gross, Cost));

    [Fact]
    public void UnknownFundingAndAmbiguousPathsCannotBecomeProfitableClosedSamples()
    {
        SignalResearchObservation row = Row("one", 1m);
        SignalResearchObservation ambiguous = row with
        {
            OpportunityId = "ambiguous",
            HoldingOutcomes = new([row.HoldingOutcomes[0] with
            { State = ResearchHoldingState.Ambiguous, GrossPriceReturnPercent = null }])
        };
        SignalValidationMetrics known = SignalValidationAnalysis.Calculate([row, ambiguous, row with { Repeated = true }], "exit", Cost);
        Assert.Equal(2, known.Opportunities);
        Assert.Equal(1, known.Closed);
        Assert.Equal(1, known.Ambiguous);
        Assert.Equal(0.8794m, known.ModeledNetExpectancyPercent);
        SignalValidationMetrics unknown = SignalValidationAnalysis.Calculate([row], "exit", Cost with { FundingCostPercent = null });
        Assert.Equal(1, unknown.UnknownNet);
        Assert.Null(unknown.ModeledNetExpectancyPercent);
    }

    [Fact]
    public void NegativeNetPotentialAndMissingPoliciesRemainVisible()
    {
        SignalValidationMetrics result = SignalValidationAnalysis.Calculate([Row("small", 0.05m), Row("loss", -1m)], "exit", Cost);
        Assert.True(result.ModeledNetExpectancyPercent < 0m);
        Assert.Equal(0m, result.WinRate);
        Assert.Equal(0m, result.ModeledNetProfitFactor);
        Assert.Equal(1, SignalValidationAnalysis.Calculate([Row("missing", 1m)], "other-exit", Cost).MissingPath);
        Assert.Throws<ArgumentException>(() => SignalValidationAnalysis.ModeledNet(Direction.Long, 1m, Cost with { EntryFeeBps = -1m }));
    }

    private static SignalResearchObservation Row(string id, decimal gross)
    {
        UtcTimestamp at = new(new DateTimeOffset(2023, 8, 13, 12, 0, 0, TimeSpan.Zero));
        return new("narrow-range", "oos-viewed-development", "BTCUSDT", "30m", "1h", "baseline-FlowAtrRecovery-v1",
            SetupType.FlowAtrRecovery, Direction.Long, id, false, new(at.Value.AddHours(-1)), at, MarketRegime.Range,
            StructuralDirection.Up, 100m, 98m, 104m, TradePlanState.Ready, new([]), null, null, null,
            new([new("exit", ResearchHoldingState.Closed, at, new(at.Value.AddHours(1)), 100m, 98m, gross, null, -1m, 2m, 1m, "synthetic")]));
    }
}
