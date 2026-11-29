namespace TradingBot.Core;

public enum SwingClassification
{
    InitialHigh, InitialLow, HigherHigh, HigherLow, LowerHigh, LowerLow, EqualHigh, EqualLow
}

public enum StructuralDirection { Unknown, Up, Down, Range, Transition }
public enum StructureEventKind { Break, Bos, Choch, RoleReversal, Reclaim, Retest }

public sealed record PriceContextStructureFrame(ScreenerBar Bar,
    PriceContextStructuralLevel? SupportBefore, PriceContextStructuralLevel? ResistanceBefore,
    PriceContextStructuralLevel? SupportAfter, PriceContextStructuralLevel? ResistanceAfter,
    bool CertainBefore, bool CertainAfter);

public sealed record PriceContextChannelPoint(string SourceEventId, UtcTimestamp ClosedAt,
    UtcTimestamp AvailableAt, long StableSequence, decimal Center, decimal Lower, decimal Upper,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] decimal? Atr = null);

public sealed record PriceContextStructureTimeline(InstrumentId InstrumentId, string Timeframe,
    string PriceContextVersion, CausalEventCursor Cursor, PriceContextFeatureState State,
    PriceContextChannel Channel, ImmutableValueList<PriceContextChannelPoint> ChannelTrace,
    ImmutableValueList<PriceContextStructureFrame> Frames,
    ImmutableValueList<PriceContextPivotEvidence> Pivots, ImmutableValueList<string> Reasons);

public sealed record StructuralSwing(PriceContextPivotEvidence Pivot, SwingClassification Classification);

public sealed record StructuralZone(string LevelId, string SourceId, string FormulaVersion,
    string Timeframe, PriceContextLevelRole Role, decimal Anchor, decimal Lower, decimal Upper,
    UtcTimestamp ExtremeAt, UtcTimestamp ConfirmedAt, UtcTimestamp AvailableAt,
    long AvailableSequence, UtcTimestamp RoleAvailableAt, long RoleAvailableSequence,
    bool Active, string InvalidationRule);

public sealed record StructuralEvent(string EventId, StructureEventKind Kind, Direction Direction,
    string LevelId, string SourceEventId, UtcTimestamp OccurredAt, UtcTimestamp AvailableAt,
    long StableSequence, decimal Price);

public sealed record DonchianChannelEvidence(int Period, decimal? Lower, decimal? Upper,
    string? LowerSourceEventId, string? UpperSourceEventId, UtcTimestamp? AvailableAt,
    long? AvailableSequence, string? UnknownReason);

public sealed record DonchianChannelStep(string SourceEventId, UtcTimestamp AvailableAt,
    long StableSequence, ImmutableValueList<DonchianChannelEvidence> Channels);

public sealed record MarketStructureEvidence(string FormulaVersion,
    PriceContextStructureTimeline Timeline, ImmutableValueList<StructuralSwing> Swings,
    ImmutableValueList<StructuralZone> ActiveZones, ImmutableValueList<StructuralEvent> Events,
    ImmutableValueList<DonchianChannelEvidence> Donchian, ImmutableValueList<DonchianChannelStep> DonchianTrace,
    StructuralDirection Direction,
    decimal? Atr, decimal? NormalizedAtr, decimal? ChannelCenter, decimal? ChannelLower,
    decimal? ChannelUpper, decimal? NormalizedChannelWidth, decimal? CenterSlope,
    decimal? CloseLocation, decimal? CandleRangeAtr);

/// <summary>Derives named structure events from the existing causal structural timeline.</summary>
public static class MarketStructureEvaluator
{
    public const string FormulaVersion = "market-structure-evidence-v1";
    private static readonly int[] ChannelPeriods = [13, 21, 34, 55, 89, 144];

    public static MarketStructureEvidence Evaluate(PriceContextStructureTimeline timeline) => Evaluate(timeline, true);

    public static MarketStructureEvidence EvaluateCurrent(PriceContextStructureTimeline timeline) => Evaluate(timeline, false);

    internal static MarketStructureEvidence SliceCurrent(PriceContextStructureTimeline timeline, MarketStructureEvidence history) =>
        Evaluate(timeline, false, history);

    private static MarketStructureEvidence Evaluate(PriceContextStructureTimeline timeline, bool includeHistoricalChannels,
        MarketStructureEvidence? history = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        PriceContextChannel channel = timeline.Channel;
        List<StructuralSwing> swings = [];
        PriceContextPivotEvidence? priorHigh = null, priorLow = null;
        if (history is null)
        {
            foreach (PriceContextPivotEvidence pivot in timeline.Pivots)
            {
                PriceContextPivotEvidence? prior = pivot.Kind == PriceContextPivotKind.High ? priorHigh : priorLow;
                SwingClassification classification = pivot.Kind == PriceContextPivotKind.High
                    ? prior is null ? SwingClassification.InitialHigh
                        : pivot.Anchor > prior.Anchor ? SwingClassification.HigherHigh
                        : pivot.Anchor < prior.Anchor ? SwingClassification.LowerHigh : SwingClassification.EqualHigh
                    : prior is null ? SwingClassification.InitialLow
                        : pivot.Anchor > prior.Anchor ? SwingClassification.HigherLow
                        : pivot.Anchor < prior.Anchor ? SwingClassification.LowerLow : SwingClassification.EqualLow;
                swings.Add(new StructuralSwing(pivot, classification));
                if (pivot.Kind == PriceContextPivotKind.High) priorHigh = pivot;
                else priorLow = pivot;
            }
        }
        if (history is not null)
            swings.AddRange(history.Swings.Where(swing => swing.Pivot.ConfirmationTime.Value <= timeline.Cursor.AsOf.Value
                && swing.Pivot.ConfirmationSequence <= timeline.Cursor.MaxStableSequence));

        List<StructuralEvent> events = [];
        Dictionary<string, (Direction Direction, string BreakEvent, bool Retested)> broken = new(StringComparer.Ordinal);
        Dictionary<string, string> levelIds = new(StringComparer.Ordinal);
        if (history is null)
        {
            foreach (PriceContextStructureFrame frame in timeline.Frames)
            {
                if (!frame.CertainBefore) continue;
                StructuralDirection bias = Classify(swings, frame.Bar.Bar.OpenTime, frame.Bar.StableSequence);
                ProcessRetest(frame.SupportBefore, frame);
                ProcessRetest(frame.ResistanceBefore, frame);
                ProcessLevel(frame.ResistanceBefore, Direction.Long, frame, bias);
                ProcessLevel(frame.SupportBefore, Direction.Short, frame, bias);
            }
        }
        if (history is not null)
            events.AddRange(history.Events.Where(item => item.AvailableAt.Value <= timeline.Cursor.AsOf.Value
                && item.StableSequence <= timeline.Cursor.MaxStableSequence));

        void ProcessRetest(PriceContextStructuralLevel? level, PriceContextStructureFrame frame)
        {
            if (level is null) return;
            string id = GetLevelId(level);
            if (!broken.TryGetValue(id, out var episode)
                || episode.BreakEvent == frame.Bar.Bar.EventId) return;
            decimal low = level.Anchor - level.FrozenBuffer;
            decimal high = level.Anchor + level.FrozenBuffer;
            bool holds = episode.Direction == Direction.Long
                ? frame.Bar.Close.Value >= level.Anchor : frame.Bar.Close.Value <= level.Anchor;
            if (!episode.Retested && frame.Bar.Bar.Low.Value <= high && frame.Bar.Bar.High.Value >= low && holds)
            {
                Add(StructureEventKind.Retest, episode.Direction, id, frame, level.Anchor);
                broken[id] = (episode.Direction, episode.BreakEvent, true);
            }
            else if (episode.Direction == Direction.Long
                ? frame.Bar.Close.Value < low : frame.Bar.Close.Value > high)
            {
                Add(StructureEventKind.Reclaim,
                    episode.Direction == Direction.Long ? Direction.Short : Direction.Long,
                    id, frame, level.Anchor);
                broken.Remove(id);
            }
        }

        List<StructuralZone> zones = [];
        PriceContextStructureFrame? latest = timeline.Frames.Count == 0 ? null : timeline.Frames[^1];
        if (timeline.State == PriceContextFeatureState.Ready && latest?.CertainAfter == true)
        {
            AddZone(latest.SupportAfter);
            AddZone(latest.ResistanceAfter);
        }
        decimal? close = latest?.Bar.Close.Value;
        List<DonchianChannelStep> donchianTrace = [];
        for (int index = includeHistoricalChannels ? 0 : timeline.Frames.Count; index < timeline.Frames.Count; index++)
        {
            ScreenerBar bar = timeline.Frames[index].Bar;
            donchianTrace.Add(new(bar.Bar.EventId, bar.ClosedValueAvailableAt, bar.StableSequence,
                new(ChannelPeriods.Select(period => CalculateChannel(timeline, period, index)))));
        }
        decimal? atr = channel.IsReady ? channel.Atr : null;
        decimal? range = latest is null ? null : latest.Bar.Bar.High.Value - latest.Bar.Bar.Low.Value;
        return new MarketStructureEvidence(FormulaVersion, timeline, new(swings), new(zones), new(events),
            timeline.Frames.Count == 0 ? new([]) : donchianTrace.Count != 0 ? donchianTrace[^1].Channels
                : new(ChannelPeriods.Select(period => CalculateChannel(timeline, period, timeline.Frames.Count - 1))),
            new(donchianTrace),
            Classify(swings, timeline.Cursor.AsOf, timeline.Cursor.MaxStableSequence), atr,
            close is > 0m && atr is not null ? atr / close : null,
            channel.Center, channel.Lower, channel.Upper,
            channel.Center is > 0m && channel.Width is not null ? channel.Width / channel.Center : null,
            channel.Center - channel.PriorCenter,
            range is > 0m ? (close - latest!.Bar.Bar.Low.Value) / range : null,
            atr is > 0m ? range / atr : null);

        void ProcessLevel(PriceContextStructuralLevel? level, Direction direction,
            PriceContextStructureFrame frame, StructuralDirection bias)
        {
            if (level is null) return;
            bool crossed = direction == Direction.Long
                ? frame.Bar.Close.Value > level.Anchor + level.FrozenBuffer
                : frame.Bar.Close.Value < level.Anchor - level.FrozenBuffer;
            if (!crossed) return;
            string id = GetLevelId(level);
            StructureEventKind kind = bias == StructuralDirection.Unknown || bias == StructuralDirection.Range
                || bias == StructuralDirection.Transition ? StructureEventKind.Break
                : (bias == StructuralDirection.Up) == (direction == Direction.Long)
                    ? StructureEventKind.Bos : StructureEventKind.Choch;
            Add(kind, direction, id, frame, level.Anchor);
            PriceContextStructuralLevel? reversed = direction == Direction.Long ? frame.SupportAfter : frame.ResistanceAfter;
            if (frame.CertainAfter && reversed is not null && GetLevelId(reversed) == id)
                Add(StructureEventKind.RoleReversal, direction, id, frame, level.Anchor);
            broken[id] = (direction, frame.Bar.Bar.EventId, false);
        }
        void Add(StructureEventKind kind, Direction direction, string levelId,
            PriceContextStructureFrame frame, decimal price)
        {
            string id = SignalContractHash.Compute(new
            {
                FormulaVersion,
                timeline.Timeframe,
                Level = levelId,
                Source = frame.Bar.Bar.EventId,
                Kind = kind,
                direction
            });
            UtcTimestamp available = frame.Bar.ClosedValueAvailableAt;
            events.Add(new StructuralEvent(id, kind, direction, levelId, frame.Bar.Bar.EventId,
                frame.Bar.CloseTime, available, frame.Bar.StableSequence, price));
        }
        void AddZone(PriceContextStructuralLevel? level)
        {
            if (level is null || level.Anchor - level.FrozenBuffer <= 0m) return;
            PriceContextPivotEvidence pivot = level.Pivot;
            UtcTimestamp roleAt = pivot.ConfirmationTime;
            long roleSequence = pivot.ConfirmationSequence;
            bool wasActive = false;
            foreach (PriceContextStructureFrame frame in timeline.Frames)
            {
                PriceContextStructuralLevel? current = level.Role == PriceContextLevelRole.Support
                    ? frame.SupportAfter : frame.ResistanceAfter;
                bool active = frame.CertainAfter && current is not null
                    && current.Pivot.PivotBar.Bar.EventId == pivot.PivotBar.Bar.EventId;
                if (active && !wasActive)
                {
                    roleAt = frame.Bar.ClosedValueAvailableAt;
                    if (roleAt.Value < pivot.ConfirmationTime.Value) roleAt = pivot.ConfirmationTime;
                    roleSequence = Math.Max(frame.Bar.StableSequence, pivot.ConfirmationSequence);
                }
                wasActive = active;
            }
            zones.Add(new StructuralZone(GetLevelId(level), pivot.PivotBar.SourceId,
                timeline.PriceContextVersion, timeline.Timeframe, level.Role, level.Anchor,
                level.Anchor - level.FrozenBuffer, level.Anchor + level.FrozenBuffer,
                pivot.PivotBar.Bar.OpenTime, pivot.ClosedBarTime, pivot.ConfirmationTime,
                pivot.ConfirmationSequence, roleAt, roleSequence, true, level.Role == PriceContextLevelRole.Support
                    ? "closed-close-strictly-below-lower-boundary" : "closed-close-strictly-above-upper-boundary"));
        }
        string GetLevelId(PriceContextStructuralLevel level)
        {
            string key = level.Pivot.PivotBar.Bar.EventId;
            if (!levelIds.TryGetValue(key, out string? id))
            {
                id = LevelId(timeline, level);
                levelIds.Add(key, id);
            }
            return id;
        }
    }

    private static string LevelId(PriceContextStructureTimeline timeline, PriceContextStructuralLevel level) =>
        SignalContractHash.Compute(new
        {
            timeline.InstrumentId,
            timeline.Timeframe,
            timeline.PriceContextVersion,
            Pivot = level.Pivot.PivotBar.Bar.EventId
        });

    private static StructuralDirection Classify(List<StructuralSwing> swings, UtcTimestamp asOf, long sequence)
    {
        SwingClassification? high = null, low = null;
        for (int index = swings.Count - 1; index >= 0 && (high is null || low is null); index--)
        {
            StructuralSwing swing = swings[index];
            if (swing.Pivot.ConfirmationTime.Value > asOf.Value || swing.Pivot.ConfirmationSequence > sequence) continue;
            if (swing.Pivot.Kind == PriceContextPivotKind.High) high ??= swing.Classification;
            else low ??= swing.Classification;
        }
        if (high is null or SwingClassification.InitialHigh || low is null or SwingClassification.InitialLow)
            return StructuralDirection.Unknown;
        if (high == SwingClassification.HigherHigh && low == SwingClassification.HigherLow)
            return StructuralDirection.Up;
        if (high == SwingClassification.LowerHigh && low == SwingClassification.LowerLow)
            return StructuralDirection.Down;
        return high == SwingClassification.EqualHigh || low == SwingClassification.EqualLow
            || high == SwingClassification.HigherHigh && low == SwingClassification.LowerLow
            || high == SwingClassification.LowerHigh && low == SwingClassification.HigherLow
                ? StructuralDirection.Range : StructuralDirection.Transition;
    }

    private static DonchianChannelEvidence CalculateChannel(PriceContextStructureTimeline timeline, int period, int end)
    {
        if (end < period || timeline.State != PriceContextFeatureState.Ready)
            return new(period, null, null, null, null, null, null, "channel-history-unavailable");
        ScreenerBar lower = timeline.Frames[end - period].Bar;
        ScreenerBar upper = lower;
        UtcTimestamp available = lower.ClosedValueAvailableAt;
        long sequence = lower.StableSequence;
        for (int index = end - period; index < end; index++)
        {
            ScreenerBar bar = timeline.Frames[index].Bar;
            if (timeline.Frames[index].Bar.CloseTime.Value != timeline.Frames[index + 1].Bar.Bar.OpenTime.Value)
                return new(period, null, null, null, null, null, null, "channel-history-out-of-order");
            if (bar.Bar.Low.Value < lower.Bar.Low.Value) lower = bar;
            if (bar.Bar.High.Value > upper.Bar.High.Value) upper = bar;
            UtcTimestamp barAvailable = bar.ClosedValueAvailableAt;
            if (barAvailable.Value > available.Value) available = barAvailable;
            sequence = Math.Max(sequence, bar.StableSequence);
        }
        return new(period, lower.Bar.Low.Value, upper.Bar.High.Value, lower.Bar.EventId,
            upper.Bar.EventId, available, sequence, null);
    }
}
