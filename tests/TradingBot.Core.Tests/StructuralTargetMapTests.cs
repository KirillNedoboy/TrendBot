using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class StructuralTargetMapTests
{
    [Theory]
    [InlineData(Direction.Long, 98, 101, 110)]
    [InlineData(Direction.Short, 102, 99, 90)]
    public void HigherObjectiveDoesNotEraseAnInterveningObstacle(Direction direction, int stop, int obstacle, int primary)
    {
        var (local, higher) = Structure(direction, stop, obstacle, primary);
        StructuralTargetMap map = StructuralTargetMapEvaluator.Observe(direction, 100m, local, higher);
        Assert.Equal(TradePlanState.Rejected, map.State);
        Assert.Equal(obstacle, map.NearestObstacle!.Anchor);
        Assert.Equal(primary, map.PrimaryObjective!.Anchor);
        Assert.Equal(stop, map.InitialStop);
        Assert.False(map.AutomaticExecutionAllowed);
        Assert.Equal(TradePlanState.Ready, StructuralTradePlanEvaluator.ObserveGeometry(direction, 100m, local, higher).State);
    }

    [Fact]
    public void FutureHigherRolesCannotBecomeEarlierTargets()
    {
        var (local, higher) = Structure(Direction.Long, 98, 105, 110);
        higher = higher with
        {
            ActiveZones = new(higher.ActiveZones.Select(zone => zone with
            { RoleAvailableAt = new(local.Timeline.Cursor.AsOf.Value.AddSeconds(1)) }))
        };
        StructuralTargetMap map = StructuralTargetMapEvaluator.Observe(Direction.Long, 100m, local, higher);
        Assert.Null(map.HigherObjective);
        Assert.Equal(105m, map.PrimaryObjective!.Anchor);
        Assert.Equal(TradePlanState.Ready, map.State);
        Assert.Equal(map, StructuralTargetMapEvaluator.Observe(Direction.Long, 100m, local, higher));
    }

    [Theory]
    [InlineData(100, 105)]
    [InlineData(102, 105)]
    [InlineData(98, 99)]
    public void WrongSideStopOrTargetCannotBeRepairedByDistantObjective(int stop, int obstacle)
    {
        var (local, higher) = Structure(Direction.Long, stop, obstacle, obstacle < 100 ? obstacle : 110);
        Assert.Equal(TradePlanState.Rejected, StructuralTargetMapEvaluator.Observe(Direction.Long, 100m, local, higher).State);
    }

    private static (MarketStructureEvidence Local, MarketStructureEvidence Higher) Structure(Direction direction, int stop, int obstacle, int primary)
    {
        UtcTimestamp at = new(new DateTimeOffset(2023, 8, 13, 12, 0, 0, TimeSpan.Zero));
        PriceContextFeatureConfiguration config = new("15m", "1h", new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 1, 2, PriceContextMovingAverageKind.Ema, 1, null, null, null);
        ScreenerBar[] setup = Bars(15), htf = Bars(60);
        PriceContextFeatureInput input = new("synthetic", new("TESTUSDT"), "15m", setup[0].Bar.OpenTime,
            setup, "1h", htf[0].Bar.OpenTime, htf, []);
        CausalEventCursor cut = new(at, 100);
        MarketStructureEvidence local = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, false));
        MarketStructureEvidence higher = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, true));
        PriceContextLevelRole stopRole = direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance;
        PriceContextLevelRole goalRole = direction == Direction.Long ? PriceContextLevelRole.Resistance : PriceContextLevelRole.Support;
        return (local with { ActiveZones = new([Zone(stop, stopRole, "15m"), Zone(obstacle, goalRole, "15m")]), Donchian = new([]) },
            higher with { ActiveZones = new([Zone(primary, goalRole, "1h")]) });

        StructuralZone Zone(decimal price, PriceContextLevelRole role, string timeframe) => new(price + timeframe, "synthetic", "synthetic",
            timeframe, role, price, price, price, new(at.Value.AddHours(-8)), new(at.Value.AddHours(-7)), new(at.Value.AddHours(-7)), 1,
            new(at.Value.AddHours(-7)), 1, true, "closed-structure");
        ScreenerBar[] Bars(int minutes) => Enumerable.Range(0, 12).Select(index =>
        {
            UtcTimestamp open = new(at.Value.AddMinutes((index - 12) * minutes)), close = new(open.Value.AddMinutes(minutes));
            decimal price = 100m + index % 3;
            Bar bar = new(minutes + "-" + index, new("TESTUSDT"), close, open, close, new(price), new(price + 1), new(price - 1), new(price), new(1m));
            return new ScreenerBar("synthetic", bar, 100m, close, close, index + 1);
        }).ToArray();
    }
}
