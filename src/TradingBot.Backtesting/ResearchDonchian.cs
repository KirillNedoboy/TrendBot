using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum DonchianResearchStatus { Ready, Warmup, NotVisible, InvalidHistory }
public enum DonchianBreakoutKind { Accepted, Failed, OppositeSideClose }
public enum DonchianResearchTrackState { Active, Returned, Invalidated, NotVisible, InvalidHistory, NoEvent }

/// <summary>A wick break observed at close, not an order. Its direction describes the break, not a reversal trade.</summary>
public sealed record DonchianResearchEvent(
    string SourceId,
    InstrumentId Instrument,
    TimeSpan Duration,
    string BarId,
    string AnchorBarId,
    UtcTimestamp ClosedAt,
    UtcTimestamp AvailableAt,
    long StableSequence,
    Direction Direction,
    DonchianBreakoutKind Kind,
    decimal Level,
    decimal OppositeLevel,
    decimal Extreme,
    bool IsOutsideBar,
    decimal? Efficiency,
    decimal? CloseLocation,
    decimal? BaseVolumeRatio)
{
    /// <summary>Research label only; dual-sided wick bars lack an observable intrabar order.</summary>
    public Direction? FailedBreakoutReversalSide => Kind == DonchianBreakoutKind.Failed && !IsOutsideBar
        ? Direction == Direction.Long ? Direction.Short : Direction.Long
        : null;
}

public sealed record DonchianResearchCut(
    DonchianResearchStatus Status,
    IReadOnlyList<DonchianResearchEvent> Events,
    decimal? Efficiency = null,
    decimal? CloseLocation = null,
    decimal? BaseVolumeRatio = null);

public sealed record DonchianResearchTrack(
    DonchianResearchTrackState State,
    DonchianResearchEvent? Event = null,
    int? AgeBars = null,
    decimal? Extreme = null,
    int? FirstRetestAgeBars = null,
    UtcTimestamp? ObservedAt = null, UtcTimestamp? AvailableAt = null);

public sealed record DonchianGateArms(bool? WickOnly, bool? VolumeOnly, bool? FlowOnly, bool? VolumeAndFlow);

public sealed record DonchianGateStudy(
    DonchianResearchStatus CutStatus,
    DonchianFlowSignalState? FlowState,
    decimal? ExistingVolumeMean,
    decimal? FastFlowWma,
    decimal? SlowFlowWma,
    DonchianGateArms LongArms,
    DonchianGateArms ShortArms,
    string? UnknownReason);

/// <summary>Offline 1H/4H event projection; does not invoke Flow, signal delivery or trade execution.</summary>
public static class ResearchDonchian
{
    public const int Lookback = 55;
    public const int VolumeLookback = 20;
    public const string Version = "donchian-event-research-v1";

    /// <summary>At eventIndex, only the preceding 55 contiguous bars define the channel.</summary>
    public static DonchianResearchCut Detect(IReadOnlyList<ScreenerBar> bars, CausalEventCursor cursor, int eventIndex)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentOutOfRangeException.ThrowIfNegative(eventIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(eventIndex, bars.Count);
        if (eventIndex < Lookback)
            return new(DonchianResearchStatus.Warmup, []);

        ScreenerBar current = bars[eventIndex];
        TimeSpan duration = Duration(current);
        if (duration.Ticks != TimeSpan.TicksPerHour && duration.Ticks != 4 * TimeSpan.TicksPerHour
            || current.Bar.OpenTime.Value.Ticks % duration.Ticks != 0)
            return new(DonchianResearchStatus.InvalidHistory, []);

        // The decision cannot change merely because the caller supplied a later cursor:
        // a historical repair entering after the original close decision is not a valid prior input.
        if (!current.IsEligible(cursor))
            return new(DonchianResearchStatus.NotVisible, []);
        CausalEventCursor eventCut = new(current.ClosedValueAvailableAt, current.StableSequence);
        for (int i = eventIndex - Lookback; i < eventIndex; ++i)
        {
            ScreenerBar prior = bars[i];
            if (prior.SourceId != current.SourceId || prior.InstrumentId != current.InstrumentId || Duration(prior) != duration
                || prior.CloseTime != bars[i + 1].Bar.OpenTime)
                return new(DonchianResearchStatus.InvalidHistory, []);
            if (!prior.IsEligible(eventCut))
                return new(DonchianResearchStatus.NotVisible, []);
        }
        (decimal? lower, decimal? upper) = DonchianFlowSignalEvaluator.PriorChannel(
            bars, eventIndex, Lookback, eventCut);
        if (lower is not { } low || upper is not { } high)
            return new(DonchianResearchStatus.InvalidHistory, []);

        decimal barHigh = current.Bar.High.Value;
        decimal barLow = current.Bar.Low.Value;
        decimal close = current.Close.Value;
        decimal range = barHigh - barLow;
        decimal? efficiency = range > 0m ? Math.Abs(close - current.Bar.Open.Value) / range : null;
        // Translate to the candle low before subtraction to avoid 2 * Close overflow.
        decimal? clv = range > 0m ? (close - barLow) / range * 2m - 1m : null;
        decimal? volumeRatio = CalculateVolumeRatio(bars, eventIndex);
        bool breaksUp = barHigh > high;
        bool breaksDown = barLow < low;
        List<DonchianResearchEvent> events = new(2);
        if (breaksUp)
            events.Add(Make(Direction.Long, close > high, close < low, high, low, barHigh));
        if (breaksDown)
            events.Add(Make(Direction.Short, close < low, close > high, low, high, barLow));
        return new(DonchianResearchStatus.Ready, events.AsReadOnly(), efficiency, clv, volumeRatio);

        DonchianResearchEvent Make(Direction side, bool accepted, bool crossedOpposite, decimal level,
            decimal opposite, decimal extreme)
        {
            int anchor = eventIndex - Lookback;
            while ((side == Direction.Long ? bars[anchor].Bar.High.Value : bars[anchor].Bar.Low.Value) != level)
                ++anchor; // PriorChannel proved that an anchor exists in the bounded prefix.
            return new(current.SourceId, current.InstrumentId, duration, current.Bar.EventId,
                bars[anchor].Bar.EventId, current.CloseTime, current.ClosedValueAvailableAt,
                current.StableSequence, side,
                accepted ? DonchianBreakoutKind.Accepted
                    : crossedOpposite ? DonchianBreakoutKind.OppositeSideClose : DonchianBreakoutKind.Failed,
                level, opposite, extreme, breaksUp && breaksDown, efficiency, clv, volumeRatio);
        }
    }

    /// <summary>Evaluate existing 1H LiquidityFlow and Volume Gate as separate diagnostic arms.</summary>
    /// <remarks>The existing gate includes the event bar in its mean; this is not BaseVolumeRatio.</remarks>
    public static DonchianGateStudy StudyGates(IReadOnlyList<ScreenerBar> bars, CausalEventCursor cursor,
        int eventIndex, decimal bodyFloor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bodyFloor);
        bool? volume = null;
        DonchianResearchCut cut = Detect(bars, cursor, eventIndex);
        if (cut.Status != DonchianResearchStatus.Ready)
            return Unknown(cut.Status, "causal-cut-unavailable");
        ScreenerBar bar = bars[eventIndex];
        if (Duration(bar) != TimeSpan.FromHours(1))
            return Unknown(cut.Status, "legacy-flow-not-qualified-at-4h");

        ScreenerBar[] prefix = bars.Skip(eventIndex - Lookback).Take(Lookback + 1).ToArray();
        CausalEventCursor eventCut = new(bar.ClosedValueAvailableAt, bar.StableSequence);
        var flow = DonchianFlowSignalEvaluator.EvaluateVariant(prefix, eventCut,
            new(Version, DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak, bodyFloor, 21));
        // A zero Flow denominator is not grounds to erase observable Volume Gate evidence.
        decimal? mean = flow.VolumeMean ?? DonchianFlowSignalEvaluator.EvaluateVariant(prefix, eventCut,
            new(Version, DonchianTrendModel.PriceWma, DonchianEntryTrigger.WickBreak, bodyFloor, 21)).VolumeMean;
        volume = mean is { } m ? bar.Bar.Volume.Value > 1.5m * m : null;
        bool? longFlow = flow.FastWma is { } fast && flow.SlowWma is { } slow ? fast > slow : null;
        bool? shortFlow = flow.FastWma is { } fastShort && flow.SlowWma is { } slowShort ? fastShort < slowShort : null;
        return new(cut.Status, flow.State, mean, flow.FastWma, flow.SlowWma,
            Arms(Direction.Long, longFlow), Arms(Direction.Short, shortFlow), flow.UnknownReason);

        DonchianGateStudy Unknown(DonchianResearchStatus status, string reason)
            => new(status, null, null, null, null, Arms(Direction.Long, null), Arms(Direction.Short, null), reason);

        DonchianGateArms Arms(Direction side, bool? trend)
        {
            bool? wick = cut.Status == DonchianResearchStatus.Ready
                ? cut.Events.Any(item => item.Direction == side) && cut.Events.Count == 1
                : null;
            return new(wick, wick & volume, wick & trend, wick & volume & trend);
        }
    }

    /// <summary>Fixed original boundary; return is only eligible after the break bar.</summary>
    public static DonchianResearchTrack Track(
        IReadOnlyList<ScreenerBar> bars, CausalEventCursor cursor, int eventIndex, int observedIndex, Direction direction)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentOutOfRangeException.ThrowIfLessThan(observedIndex, eventIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(observedIndex, bars.Count);
        if (direction is not (Direction.Long or Direction.Short))
            throw new ArgumentOutOfRangeException(nameof(direction));

        DonchianResearchCut cut = Detect(bars, cursor, eventIndex);
        if (cut.Status == DonchianResearchStatus.NotVisible)
            return new(DonchianResearchTrackState.NotVisible);
        if (cut.Status == DonchianResearchStatus.InvalidHistory)
            return new(DonchianResearchTrackState.InvalidHistory);
        DonchianResearchEvent? initial = cut.Events.SingleOrDefault(x => x.Direction == direction);
        if (initial is null)
            return new(DonchianResearchTrackState.NoEvent);

        bool up = direction == Direction.Long;
        int? firstRetest = null;
        decimal extreme = initial.Extreme;
        UtcTimestamp available = initial.AvailableAt;
        if (initial.Kind == DonchianBreakoutKind.OppositeSideClose)
            return new(DonchianResearchTrackState.Invalidated, initial, 0, extreme, null, initial.ClosedAt, initial.AvailableAt);
        for (int i = eventIndex + 1; i <= observedIndex; ++i)
        {
            ScreenerBar bar = bars[i];
            if (!bar.IsEligible(cursor))
                return new(DonchianResearchTrackState.NotVisible, initial);
            if (bar.SourceId != initial.SourceId || bar.InstrumentId != initial.Instrument
                || Duration(bar) != initial.Duration || bar.Bar.OpenTime != bars[i - 1].CloseTime)
                return new(DonchianResearchTrackState.InvalidHistory, initial);

            if (bar.ClosedValueAvailableAt.Value > available.Value)
                available = bar.ClosedValueAvailableAt;

            decimal close = bar.Close.Value;
            if (up ? close < initial.OppositeLevel : close > initial.OppositeLevel)
            {
                // OHLC cannot order a same-bar new extreme/touch before the invalidating move.
                return new(DonchianResearchTrackState.Invalidated, initial, i - eventIndex, extreme, firstRetest,
                    bar.CloseTime, available);
            }
            extreme = up ? Math.Max(extreme, bar.Bar.High.Value) : Math.Min(extreme, bar.Bar.Low.Value);
            if (firstRetest is null && bar.Bar.Low.Value <= initial.Level && bar.Bar.High.Value >= initial.Level)
                firstRetest = i - eventIndex;
        }
        return new(firstRetest is null ? DonchianResearchTrackState.Active : DonchianResearchTrackState.Returned,
            initial, observedIndex - eventIndex, extreme, firstRetest, bars[observedIndex].CloseTime, available);
    }

    private static TimeSpan Duration(ScreenerBar bar) => bar.CloseTime.Value - bar.Bar.OpenTime.Value;

    private static decimal? CalculateVolumeRatio(IReadOnlyList<ScreenerBar> bars, int index)
    {
        decimal total = 0m;
        try
        {
            for (int i = index - VolumeLookback; i < index; ++i)
                total += bars[i].Bar.Volume.Value;
            return total > 0m ? bars[index].Bar.Volume.Value / (total / VolumeLookback) : null;
        }
        catch (Exception exception) when (exception is OverflowException or DivideByZeroException)
        {
            // Unknown diagnostics do not affect the independent event decision.
            return null;
        }
    }
}
