namespace TradingBot.Core;

/// <summary>Unrounded structural observations. Ready here never means venue-valid or executable.</summary>
public sealed record StructuralTradeGeometry(string MethodVersion, TradePlanState State, Direction Direction,
    decimal Entry, decimal? StopLoss, decimal? TakeProfit, StructuralZone? Invalidation,
    StructuralZone? Obstacle, ImmutableValueList<string> Reasons)
{
    public bool IsVenueValidated { get; }
    public bool AutomaticExecutionAllowed { get; }
}

public static partial class StructuralTradePlanEvaluator
{
    public static StructuralTradeGeometry ObserveGeometry(Direction direction, decimal entry,
        MarketStructureEvidence local, MarketStructureEvidence higher, StructuralZone? requiredInvalidation = null,
        ImmutableValueList<StructuralZone>? additionalObstacles = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(higher);
        ContractGuard.RequireDefined(direction, nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entry);
        StructuralZone? stop = null, target = null;
        if (local.Timeline.InstrumentId != higher.Timeline.InstrumentId
            || PublicSignalTimeframes.ContextForSetup(local.Timeline.Timeframe) != higher.Timeline.Timeframe
            || local.Timeline.Cursor != higher.Timeline.Cursor)
            return Result(TradePlanState.Unknown, "structure-partition-or-cut-mismatch");
        if (local.Timeline.State != PriceContextFeatureState.Ready || higher.Timeline.State != PriceContextFeatureState.Ready)
            return Result(TradePlanState.Unknown, "structure-quality-unavailable");
        stop = SelectInvalidation(direction, local, requiredInvalidation);
        if (stop is null) return Result(TradePlanState.Unknown, "local-invalidation-unavailable");
        decimal stopPrice = direction == Direction.Long ? stop.Lower : stop.Upper;
        if (stopPrice <= 0m || (direction == Direction.Long ? stopPrice >= entry : stopPrice <= entry))
            return Result(TradePlanState.Rejected, "structural-stop-wrong-side");
        target = SelectObstacle(direction, entry, local, higher, additionalObstacles, out bool wrongSide);
        if (target is null) return Result(wrongSide ? TradePlanState.Rejected : TradePlanState.Unknown,
            wrongSide ? "structural-target-wrong-side" : "structural-target-unavailable");
        decimal targetPrice = direction == Direction.Long ? target.Lower : target.Upper;
        if (targetPrice <= 0m || (direction == Direction.Long ? targetPrice <= entry : targetPrice >= entry))
            return Result(TradePlanState.Rejected, "structural-target-wrong-side-or-touching");
        return Result(TradePlanState.Ready);

        StructuralTradeGeometry Result(TradePlanState state, params string[] reasons) => new("structural-unrounded-geometry-v1",
            state, direction, entry, stop is null ? null : direction == Direction.Long ? stop.Lower : stop.Upper,
            target is null ? null : direction == Direction.Long ? target.Lower : target.Upper, stop, target, new(reasons));
    }

    public static ImmutableValueList<StructuralZone> DonchianTargetObstacles(MarketStructureEvidence local, Direction direction)
    {
        ArgumentNullException.ThrowIfNull(local);
        ContractGuard.RequireDefined(direction, nameof(direction));
        List<StructuralZone> zones = [];
        foreach (DonchianChannelEvidence channel in local.Donchian)
        {
            if (channel.Period is not (89 or 144) || channel.UnknownReason is not null
                || channel.AvailableAt is null || channel.AvailableSequence is null) continue;
            bool isLong = direction == Direction.Long;
            decimal? price = isLong ? channel.Upper : channel.Lower;
            string? sourceId = isLong ? channel.UpperSourceEventId : channel.LowerSourceEventId;
            if (price is not > 0m || sourceId is null) continue;
            foreach (PriceContextStructureFrame frame in local.Timeline.Frames)
            {
                if (frame.Bar.Bar.EventId != sourceId) continue;
                string id = SignalContractHash.Compute(new { channel.Period, sourceId, local.Timeline.Timeframe });
                zones.Add(new(id, frame.Bar.SourceId, "prior-donchian-target-v1", local.Timeline.Timeframe,
                    isLong ? PriceContextLevelRole.Resistance : PriceContextLevelRole.Support,
                    price.Value, price.Value, price.Value, frame.Bar.Bar.OpenTime, frame.Bar.CloseTime,
                    channel.AvailableAt, channel.AvailableSequence.Value, channel.AvailableAt, channel.AvailableSequence.Value,
                    true, "prior-channel-extremum-reference-not-a-fill"));
                break;
            }
        }
        return new(zones);
    }

    private static StructuralZone? SelectInvalidation(Direction direction, MarketStructureEvidence local, StructuralZone? required)
    {
        PriceContextLevelRole role = direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance;
        if (required is not null)
            return required.Active && required.Timeframe == local.Timeline.Timeframe && required.Role == role
                && IsZoneEligible(required, local.Timeline.Cursor) ? required : null;
        StructuralZone? selected = null;
        foreach (StructuralZone zone in local.ActiveZones)
            if (zone.Active && zone.Role == role && IsZoneEligible(zone, local.Timeline.Cursor)) selected = zone;
        return selected;
    }

    private static StructuralZone? SelectObstacle(Direction direction, decimal entry, MarketStructureEvidence local,
        MarketStructureEvidence higher, ImmutableValueList<StructuralZone>? additional, out bool wrongSide)
    {
        StructuralZone? selected = null;
        bool observedWrongSide = false;
        Scan(local.ActiveZones);
        Scan(higher.ActiveZones);
        if (additional is not null) Scan(additional);
        wrongSide = observedWrongSide;
        return selected;

        void Scan(ImmutableValueList<StructuralZone> zones)
        {
            PriceContextLevelRole stopRole = direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance;
            foreach (StructuralZone zone in zones)
            {
                if (!zone.Active || zone.Role == stopRole || !IsZoneEligible(zone, local.Timeline.Cursor)) continue;
                decimal boundary = direction == Direction.Long ? zone.Lower : zone.Upper;
                if (direction == Direction.Long ? zone.Upper < entry : zone.Lower > entry)
                { observedWrongSide = true; continue; }
                decimal current = selected is null ? 0m : direction == Direction.Long ? selected.Lower : selected.Upper;
                if (selected is null || (direction == Direction.Long ? boundary < current : boundary > current)) selected = zone;
            }
        }
    }
}
