using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchCostStressEvaluatorTests
{
    private static readonly DateTimeOffset BaseTime = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MandatoryStressSuiteRuns10x15x20xAndDegradesMonotonically()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 112m, 99m, 110m)
        ];
        decimal?[] atrs = [2m, 2m];
        ResearchExecutionCostProfile baseProfile = new(
            "vip0-base-v1", 2m, 5m, 1.5m, new ResearchVolatilitySlippageModel(1m, 0.1m),
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        ResearchSymbolFilters filters = new(0.001m, 0.001m, 0.001m, 5m);
        ResearchSizingPolicy sizing = new(10_000m, 0.01m, 5_000m);
        ResearchFundingSeries funding = new("BTCUSDT", new(["2024-03"]), new([]));
        ResearchHoldingPolicy holding = new("net-v2-FixedTarget", ResearchHoldingExit.FixedTarget, TimeSpan.FromHours(24), 0.5m, null);

        ImmutableValueList<ResearchNetHoldingOutcome> outcomes = ResearchCostStressEvaluator.EvaluateStressSuite(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, atrs, holding, baseProfile, filters,
            sizing, funding, IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal([1.0m, 1.5m, 2.0m], outcomes.Select(o => o.StressMultiplier).ToArray());

        ResearchCostStressSuiteSummary summary = ResearchCostStressEvaluator.Summarize(outcomes);
        Assert.Equal(3, summary.Profiles.Count);
        Assert.True(summary.StressMonotonicityVerified);
        Assert.Equal("MODELED_NET_COMPLETE_NO_EXECUTION_AUTHORITY", summary.OverallEconomicState);

        ResearchNetStressMetrics m10 = summary.Profiles[0];
        ResearchNetStressMetrics m15 = summary.Profiles[1];
        ResearchNetStressMetrics m20 = summary.Profiles[2];
        Assert.Equal(1.0m, m10.StressMultiplier);
        Assert.Equal(1.5m, m15.StressMultiplier);
        Assert.Equal(2.0m, m20.StressMultiplier);
        Assert.True(m10.NetExpectancyPercent > m15.NetExpectancyPercent);
        Assert.True(m15.NetExpectancyPercent > m20.NetExpectancyPercent);
        Assert.Equal(m10.TotalGrossQuotePnl - m10.TotalCosts.Total, m10.TotalNetQuotePnl);
        Assert.Equal(m15.TotalGrossQuotePnl - m15.TotalCosts.Total, m15.TotalNetQuotePnl);
        Assert.Equal(m20.TotalGrossQuotePnl - m20.TotalCosts.Total, m20.TotalNetQuotePnl);
    }

    [Fact]
    public void MissingRequiredStressMultiplierIsRejectedFailClosed()
    {
        Assert.Throws<ArgumentException>(() => ResearchCostStressEvaluator.ValidateMultipliers([1.0m, 1.5m]));
        Assert.Throws<ArgumentException>(() => ResearchCostStressEvaluator.ValidateMultipliers([1.0m, 2.0m]));
        Assert.Throws<ArgumentException>(() => ResearchCostStressEvaluator.ValidateMultipliers([1.5m, 2.0m]));
    }

    [Fact]
    public void AnyUnknownOutcomeCausesFailClosedUnknownEconomicState()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 112m, 99m, 110m)
        ];
        decimal?[] atrs = [2m, 2m];
        ResearchExecutionCostProfile baseProfile = new(
            "vip0-base-v1", 2m, 5m, 1.5m, new ResearchVolatilitySlippageModel(1m, 0.1m),
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
        ResearchSymbolFilters filters = new(0.001m, 0.001m, 0.001m, 5m);
        ResearchSizingPolicy sizing = new(10_000m, 0.01m, 5_000m);
        ResearchFundingSeries uncoveredFunding = new("BTCUSDT", new([]), new([]));
        ResearchHoldingPolicy holding = new("net-v2-FixedTarget", ResearchHoldingExit.FixedTarget, TimeSpan.FromHours(24), 0.5m, null);

        ImmutableValueList<ResearchNetHoldingOutcome> outcomes = ResearchCostStressEvaluator.EvaluateStressSuite(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, atrs, holding, baseProfile, filters,
            sizing, uncoveredFunding, IntrabarCollisionPolicy.PessimisticStopFirst);

        ResearchCostStressSuiteSummary summary = ResearchCostStressEvaluator.Summarize(outcomes);
        Assert.StartsWith("UNKNOWN", summary.OverallEconomicState, StringComparison.Ordinal);
        Assert.All(summary.Profiles, p =>
        {
            Assert.Equal(1, p.Unknown);
            Assert.Equal(1, p.UnknownFunding);
            Assert.Null(p.NetExpectancyPercent);
        });
    }

    private static ScreenerBar Bar(int index, decimal open, decimal high, decimal low, decimal close)
    {
        UtcTimestamp start = new(BaseTime.AddHours(index));
        UtcTimestamp end = new(start.Value.AddHours(1));
        Bar bar = new($"stress-bar-{index}", new("BTCUSDT"), end, start, end, new(open), new(high), new(low), new(close), new(10m));
        return new("fixture", bar, 1000m, end, end, index + 1);
    }
}
