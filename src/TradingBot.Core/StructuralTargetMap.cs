namespace TradingBot.Core;

public sealed record StructuralTargetMap(string Version, TradePlanState State, decimal Entry,
    decimal? InitialStop, StructuralZone? NearestObstacle, StructuralZone? LocalObjective,
    StructuralZone? HigherObjective, StructuralZone? ChannelObjective, StructuralZone? PrimaryObjective,
    ImmutableValueList<string> Reasons)
{
    public bool AutomaticExecutionAllowed { get; }
}

/// <summary>Separates objectives from obstacles without authorizing a move through an unbroken level.</summary>
public static class StructuralTargetMapEvaluator
{
    public static StructuralTargetMap Observe(Direction direction, decimal entry,
        MarketStructureEvidence local, MarketStructureEvidence higher)
    {
        StructuralTradeGeometry geometry = StructuralTradePlanEvaluator.ObserveGeometry(direction, entry, local, higher);
        StructuralZone? localGoal = Select(local.ActiveZones), higherGoal = Select(higher.ActiveZones);
        StructuralZone? channelGoal = Select(StructuralTradePlanEvaluator.DonchianTargetObstacles(local, direction));
        StructuralZone? primary = higherGoal ?? channelGoal ?? localGoal;
        TradePlanState state = geometry.State;
        ImmutableValueList<string> reasons = geometry.Reasons;
        if (state == TradePlanState.Ready && primary is null)
        {
            state = TradePlanState.Unknown;
            reasons = new(["causal-primary-objective-unavailable"]);
        }
        else if (state == TradePlanState.Ready && geometry.Obstacle is { } obstacle && primary is not null
            && (direction == Direction.Long ? obstacle.Lower < primary.Lower : obstacle.Upper > primary.Upper))
        {
            state = TradePlanState.Rejected;
            reasons = new(["intervening-obstacle-requires-independent-break-confirmation"]);
        }
        return new("structural-target-hierarchy-research-v1", state, entry, geometry.StopLoss,
            geometry.Obstacle, localGoal, higherGoal, channelGoal, primary, reasons);

        StructuralZone? Select(ImmutableValueList<StructuralZone> zones)
        {
            StructuralZone? selected = null;
            foreach (StructuralZone zone in zones)
            {
                if (!zone.Active || !StructuralTradePlanEvaluator.IsZoneEligible(zone, local.Timeline.Cursor)
                    || zone.Timeframe != local.Timeline.Timeframe && zone.Timeframe != higher.Timeline.Timeframe
                    || (direction == Direction.Long ? zone.Role != PriceContextLevelRole.Resistance || zone.Lower <= entry
                        : zone.Role != PriceContextLevelRole.Support || zone.Upper >= entry)) continue;
                if (selected is null || (direction == Direction.Long ? zone.Lower < selected.Lower : zone.Upper > selected.Upper))
                    selected = zone;
            }
            return selected;
        }
    }
}
