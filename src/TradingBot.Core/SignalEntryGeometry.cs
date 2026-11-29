namespace TradingBot.Core;

/// <summary>Close location is 0..1; distances are multiples of setup ATR and retain their sign.</summary>
public sealed record SignalEntryGeometry(string MethodVersion, string? SourceEventId,
    UtcTimestamp? AvailableAt, long? StableSequence, decimal? DirectionalCloseLocation,
    decimal? CandleRangeAtr, string ReferenceKind, decimal? ReferencePrice,
    decimal? EntryDistanceAtr, decimal? InvalidationDistanceAtr, decimal? ObstacleDistanceAtr,
    ImmutableValueList<string> UnknownReasons);

/// <summary>Observations only; no learned thresholds, admission policy or execution authority.</summary>
public static class SignalEntryGeometryEvaluator
{
    public static SignalEntryGeometry Evaluate(SignalRecord baseline, MarketStructureEvidence local, StructuralTradePlan plan)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(plan);
        PriceContextStructureFrame? current = local.Timeline.Frames.Count == 0 ? null : local.Timeline.Frames[^1];
        decimal? reference = null, location = null, range = null, distance = null, invalidation = null, obstacle = null;
        string kind = "unknown";
        List<string> unknown = [];
        if (current is null || current.Bar.Bar.EventId != baseline.ReferencePrice.EventId
            || current.Bar.Close != baseline.ReferencePrice.Price || !current.Bar.IsEligible(local.Timeline.Cursor)
            || plan.Direction != baseline.Identity.Direction || plan.Entry != baseline.ReferencePrice.Price.Value)
        {
            unknown.Add("current-entry-bar-unavailable");
            return Result();
        }
        bool isLong = baseline.Identity.Direction == Direction.Long;
        decimal sign = isLong ? 1m : -1m;
        location = local.CloseLocation is { } value ? isLong ? value : 1m - value : null;
        if (location is null) unknown.Add("closed-candle-location-unavailable");
        switch (baseline.Identity.Family)
        {
            case SetupType.DonchianFlowBreakout:
                kind = "prior-donchian-55";
                foreach (DonchianChannelEvidence channel in local.Donchian)
                    if (channel.Period == 55 && channel.UnknownReason is null
                        && channel.AvailableAt is { } at && at.Value <= local.Timeline.Cursor.AsOf.Value
                        && channel.AvailableSequence <= local.Timeline.Cursor.MaxStableSequence)
                        reference = isLong ? channel.Upper : channel.Lower;
                break;
            case SetupType.CenterRetest:
                kind = "core-channel-center";
                reference = local.ChannelCenter;
                break;
            case SetupType.BoundaryRejection:
                kind = "atr-channel-boundary";
                reference = isLong ? local.ChannelLower : local.ChannelUpper;
                break;
            case SetupType.FlowAtrRecovery:
            case SetupType.FlowStochasticRecovery:
            case SetupType.FlowRsiRecovery:
                kind = isLong ? "pre-bar-support" : "pre-bar-resistance";
                if (current.CertainBefore)
                    reference = (isLong ? current.SupportBefore : current.ResistanceBefore)?.Anchor;
                break;
            case SetupType.FailedBreakoutReclaim:
            case SetupType.BreakoutRetestContinuation:
                kind = "frozen-setup-pivot";
                PriceContextPivotKind pivotKind = (baseline.Identity.Family == SetupType.FailedBreakoutReclaim ? isLong : !isLong)
                    ? PriceContextPivotKind.Low : PriceContextPivotKind.High;
                foreach (PriceContextPivotEvidence pivot in local.Timeline.Pivots)
                    if (pivot.Kind == pivotKind && pivot.PivotBar.Bar.EventId == baseline.Identity.SetupEventId
                        && pivot.ConfirmationTime.Value <= local.Timeline.Cursor.AsOf.Value
                        && pivot.ConfirmationSequence <= local.Timeline.Cursor.MaxStableSequence) reference = pivot.Anchor;
                break;
            case SetupType.VolatilityCompressionExpansion:
                kind = "compressed-bar-boundary";
                foreach (PriceContextStructureFrame frame in local.Timeline.Frames)
                    if (frame.Bar.Bar.EventId == baseline.Identity.SetupEventId && frame.Bar.IsEligible(local.Timeline.Cursor))
                        reference = isLong ? frame.Bar.Bar.High.Value : frame.Bar.Bar.Low.Value;
                break;
        }
        if (reference is null) unknown.Add("family-reference-level-unavailable");
        if (local.Atr is not > 0m)
        {
            unknown.Add("setup-atr-unavailable");
            return Result();
        }
        range = local.CandleRangeAtr;
        try
        {
            decimal atr = local.Atr.Value;
            decimal entry = baseline.ReferencePrice.Price.Value;
            if (reference is { } level) distance = checked(sign * (entry - level) / atr);
            if (plan.StopLoss is { } stop) invalidation = checked(sign * (entry - stop) / atr);
            else unknown.Add("structural-invalidation-unavailable");
            if (plan.TargetLevel is { } target)
                obstacle = checked(sign * ((isLong ? target.Lower : target.Upper) - entry) / atr);
            else unknown.Add("nearest-obstacle-unavailable");
        }
        catch (OverflowException)
        {
            distance = null; invalidation = null; obstacle = null;
            unknown.Add("entry-geometry-decimal-overflow");
        }
        return Result();

        SignalEntryGeometry Result() => new("signal-entry-geometry-v1", current?.Bar.Bar.EventId,
            current?.Bar.ClosedValueAvailableAt, current?.Bar.StableSequence, location, range,
            kind, reference, distance, invalidation, obstacle, new(unknown));
    }
}
