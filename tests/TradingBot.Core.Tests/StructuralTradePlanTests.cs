using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class StructuralTradePlanTests
{
    private static readonly UtcTimestamp At = new(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
    private static readonly ResearchVenueRules Venue = new("BINANCE_USDM", 0.1m);
    private static readonly decimal[] Closes = [100m, 102m, 99m, 104m, 101m, 106m, 103m, 108m, 105m, 110m, 107m, 112m];
    private static readonly SignalEconomicsPolicy Policy = new("fixture-only-not-a-trading-recommendation", true,
        0.5m, 1m, 5m, 0.05m, 0.05m, 0.02m, 0.01m, 0.01m, 0.01m,
        FundingCostApplicability.NotApplicable, null, null);

    [Theory]
    [InlineData(Direction.Long, 98, 110)]
    [InlineData(Direction.Short, 102, 90)]
    public void PlansUseSignedStructuralPricesAndExitNominalCosts(Direction direction, int stop, int target)
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(direction, stop, target);
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(direction, 100m, local, higher, Policy, Venue);
        Assert.Equal(TradePlanState.Ready, result.State);
        Assert.Equal(stop, result.StopLoss);
        Assert.Equal(target, result.TakeProfit);
        TradePlanEconomics economics = Assert.IsType<TradePlanEconomics>(result.Economics);
        Assert.Equal(2m, economics.RiskDistancePercent);
        Assert.Equal(10m, economics.GrossPotentialPercent);
        decimal targetCost = 0.09m + 0.05m * target / 100m;
        decimal stopCost = 0.09m + 0.05m * stop / 100m;
        Assert.Equal(targetCost, economics.TargetRoundTripCostsPercent);
        Assert.Equal(stopCost, economics.StopRoundTripCostsPercent);
        Assert.Equal(10m - targetCost, economics.NetPotentialPercent);
        Assert.Equal((10m - targetCost) / (2m + stopCost), economics.NetRiskReward);
        Assert.Equal(StructuralTradePlanEvaluator.ReturnBasis, economics.ReturnBasis);
        Assert.False(result.AutomaticExecutionAllowed);
    }

    [Fact]
    public void NearerHtfObstacleCannotBeSkippedToManufactureReward()
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        higher = higher with { ActiveZones = new([Zone(PriceContextLevelRole.Resistance, 100.1m, 100.3m, "1h")]) };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, Policy, Venue);
        Assert.Equal(100.1m, result.TakeProfit);
        Assert.Equal(TradePlanState.Rejected, result.State);
        Assert.Equal("1h", result.TargetLevel!.Timeframe);
        Assert.Contains("target-does-not-cover-costs", result.Reasons);
    }

    [Theory]
    [InlineData(99, 101)]
    [InlineData(100, 101)]
    public void TargetTouchingOrStraddlingEntryIsRejected(int lower, int upper)
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        local = local with { ActiveZones = new([local.ActiveZones[0], Zone(PriceContextLevelRole.Resistance, lower, upper, "15m")]) };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, Policy, Venue);
        Assert.Equal(TradePlanState.Rejected, result.State);
        Assert.Contains("structural-target-wrong-side-or-touching", result.Reasons);
        Assert.Null(result.Economics);
    }

    [Fact]
    public void TickRoundingCannotIncreaseRewardOrUnderstateStopRisk()
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        local = local with { ActiveZones = new([Zone(PriceContextLevelRole.Support, 98.03m, 98.4m, "15m"), Zone(PriceContextLevelRole.Resistance, 110.07m, 110.4m, "15m")]) };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, Policy, Venue);
        Assert.Equal(98m, result.StopLoss);
        Assert.Equal(110m, result.TakeProfit);
        Assert.Equal(TradePlanState.Ready, result.State);
        Assert.Equal(TradePlanState.Rejected, StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100.01m, local, higher, Policy, Venue).State);
    }

    [Theory]
    [InlineData("fee")]
    [InlineData("funding")]
    [InlineData("approval")]
    [InlineData("threshold")]
    [InlineData("venue")]
    public void MissingEconomicInputsCannotBecomeReady(string missing)
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        SignalEconomicsPolicy policy = missing switch
        {
            "fee" => Policy with { ExitFeePercent = null },
            "funding" => Policy with { FundingApplicability = FundingCostApplicability.Applicable },
            "approval" => Policy with { ResearchApproved = false },
            "threshold" => Policy with { MinimumNetRiskReward = null },
            _ => Policy
        };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, policy,
            missing == "venue" ? Venue with { TickSize = null } : Venue);
        Assert.Equal(TradePlanState.Unknown, result.State);
        Assert.False(result.AutomaticExecutionAllowed);
        if (missing is "approval" or "threshold") Assert.NotNull(result.Economics);
    }

    [Fact]
    public void ApplicableFundingAndStopExitCostsAreIncludedSeparately()
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        SignalEconomicsPolicy policy = Policy with
        {
            FundingApplicability = FundingCostApplicability.Applicable,
            TargetFundingCostPercent = 0.2m,
            StopFundingCostPercent = 0.1m,
            StopExitSlippagePercent = 0.1m
        };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, policy, Venue);
        Assert.Equal(0.345m, result.Economics!.TargetRoundTripCostsPercent);
        Assert.Equal(0.329m, result.Economics.StopRoundTripCostsPercent);
    }

    [Fact]
    public void FutureRoleReversalIsNotAnAvailableTarget()
    {
        (MarketStructureEvidence local, MarketStructureEvidence higher) = Structure(Direction.Long, 98m, 110m);
        local = local with { ActiveZones = new([local.ActiveZones[0], local.ActiveZones[1] with { RoleAvailableAt = new(At.Value.AddSeconds(1)) }]) };
        StructuralTradePlan result = StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m, local, higher, Policy, Venue);
        Assert.Equal(TradePlanState.Unknown, result.State);
        Assert.Contains("structural-target-unavailable", result.Reasons);
    }

    [Fact]
    public void ResearchGeometryUsesFamilyInvalidationWithoutInventingVenueRules()
    {
        var (local, higher) = Structure(Direction.Long, 98m, 110m);
        StructuralZone specific = Zone(PriceContextLevelRole.Support, 96m, 96.4m, "15m");
        StructuralTradeGeometry observed = StructuralTradePlanEvaluator.ObserveGeometry(Direction.Long, 100m, local, higher, specific);
        Assert.Equal(TradePlanState.Ready, observed.State);
        Assert.Equal(96m, observed.StopLoss);
        Assert.False(observed.IsVenueValidated);
        Assert.False(observed.AutomaticExecutionAllowed);
        Assert.Equal(TradePlanState.Unknown, StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m,
            local, higher, Policy, new("BINANCE_USDM", null), specific).State);
        Assert.Equal(96m, StructuralTradePlanEvaluator.Evaluate(Direction.Long, 100m,
            local, higher, Policy, Venue, specific).StopLoss);
        StructuralZone future = specific with { AvailableAt = new(At.Value.AddSeconds(1)) };
        Assert.Equal(TradePlanState.Unknown, StructuralTradePlanEvaluator.ObserveGeometry(Direction.Long, 100m, local, higher, future).State);
        StructuralZone foreignTimeframe = specific with { Timeframe = "1h" };
        Assert.Equal(TradePlanState.Unknown, StructuralTradePlanEvaluator.ObserveGeometry(
            Direction.Long, 100m, local, higher, foreignTimeframe).State);
    }

    private static (MarketStructureEvidence Local, MarketStructureEvidence Higher) Structure(Direction direction, decimal stop, decimal target)
    {
        PriceContextFeatureConfiguration config = new("15m", "1h", new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 1, 2, PriceContextMovingAverageKind.Ema, 1, null, null, null);
        ScreenerBar[] localBars = Bars("15m", 15), higherBars = Bars("1h", 60);
        PriceContextFeatureInput input = new("fixture", new("TESTUSDT"), "15m", localBars[0].Bar.OpenTime,
            localBars, "1h", higherBars[0].Bar.OpenTime, higherBars, []);
        CausalEventCursor cut = new(At, 1000);
        MarketStructureEvidence local = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, false));
        MarketStructureEvidence higher = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, true));
        PriceContextLevelRole stopRole = direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance;
        PriceContextLevelRole targetRole = direction == Direction.Long ? PriceContextLevelRole.Resistance : PriceContextLevelRole.Support;
        local = local with
        {
            ActiveZones = new([
            Zone(stopRole, direction == Direction.Long ? stop : stop - 0.4m, direction == Direction.Long ? stop + 0.4m : stop, "15m"),
            Zone(targetRole, direction == Direction.Long ? target : target - 0.4m, direction == Direction.Long ? target + 0.4m : target, "15m")])
        };
        return (local, higher with { ActiveZones = new([]) });
    }

    private static StructuralZone Zone(PriceContextLevelRole role, decimal lower, decimal upper, string timeframe) =>
        new($"fixture-{timeframe}-{role}", "fixture", "fixture", timeframe, role, (lower + upper) / 2m, lower, upper,
            new(At.Value.AddHours(-5)), new(At.Value.AddHours(-4)), new(At.Value.AddHours(-4)), 1,
            new(At.Value.AddHours(-4)), 1, true, "fixture-closed-structural-invalidation");

    private static ScreenerBar[] Bars(string timeframe, int minutes) =>
        Closes.Select((price, index) =>
            {
                UtcTimestamp open = new(At.Value.AddMinutes((index - 12) * minutes));
                UtcTimestamp close = new(open.Value.AddMinutes(minutes));
                Bar bar = new($"{timeframe}-{index}", new("TESTUSDT"), close, open, close,
                    new(price), new(price + 0.2m), new(price - 0.2m), new(price), new(10m));
                return new ScreenerBar("fixture", bar, 100m, close, close, index + 1);
            }).ToArray();
}
