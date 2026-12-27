using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum RetestReplacement { ReplaceLatest, KeepFirst, ConfirmFirst, Structural }
public enum RetestEntry { Current, MarketConfirmation, RetestClose, StopEntry, PassiveRetest }
public enum RetestFillState { Pending, UnknownCoverage, Expired, Cancelled, InvalidOpeningGeometry, Filled }
public enum RetestNoFillPath
{
    Pending, UnknownCoverage, ContinuationWithoutReturn, ReturnThenContinuation, ReturnThenInvalidation, ReturnWithoutResolution,
    Adverse, Ambiguous, Sideways
}

public sealed record RetestStudyOrder(InstrumentId Instrument, Direction Side, RetestEntry Entry,
    DateTimeOffset DecisionAt, DateTimeOffset ExpiresAt, decimal? Price, decimal InitialStop)
{
    /// <summary>Exact execution-series identity, not independent venue/product authentication.</summary>
    public string? SourceId { get; init; }
}

public sealed record RetestStudyFrame(string State, int? SetupIndex, Direction? Side,
    decimal? Level, decimal? Trigger, int TouchCount, decimal? MaxPenetrationAtr,
    decimal? FirstTouchRangeAtr, RetestStudyOrder? Order)
{
    public DateTimeOffset DecisionAt { get; init; }
    // A fresh breakout may survive even though the prior simultaneous confirmation
    // could not form an executable intent. Keep that prior setup in the denominator.
    public int? RejectedSetupIndex { get; init; }
    public string? RejectionReason { get; init; }
}

public sealed record RetestStudyFill(RetestFillState State, DateTimeOffset? EarliestBarOpen = null,
    DateTimeOffset? EvidenceAvailableAt = null, decimal? ModeledPrice = null);

/// <summary>
/// Offline hypothesis arms. No clock, feeds, orders, or live configuration. Setup input uses
/// the existing four-hour research engine's consecutive, at-close observations.
/// </summary>
public static class ResearchRetest
{
    private const int Channel = 20;
    private const int StopLookback = 13;
    private const int RetestBars = 6;
    private const int ConfirmationBars = 3;
    private const int WarmupAge = 72;
    private const int WarmupDays = 30;

    private sealed record Pending(int SetupIndex, Direction Side, decimal Level,
        decimal OriginalStop, decimal? Trigger, int Deadline,
        int TouchCount = 0, decimal? Penetration = null, decimal? FirstRange = null);

    public static IReadOnlyList<ConfirmedBreakoutFrame> Baseline(IReadOnlyList<ScreenerBar> fourHour) =>
        ConfirmedBreakoutStrategy.Evaluate(fourHour, ConfirmedBreakoutMode.Retest);

    /// <summary>
    /// A successful older confirmation wins a simultaneous breakout in ConfirmFirst;
    /// Structural replaces only if the existing level, stop, or daily regime is invalid.
    /// Early entry arms emit a distinct decision at the breakout or first valid retest close.
    /// No decision uses volume from an unopened or still-forming bar.
    /// </summary>
    public static IReadOnlyList<RetestStudyFrame> Run(IReadOnlyList<ScreenerBar> fourHour,
        RetestReplacement replacement, RetestEntry entry, string? executionSourceId = null, Func<int, decimal>? decisionTickAt = null)
    {
        return RunCore(fourHour, replacement, entry, executionSourceId, 0, decisionTickAt);
    }

    /// <summary>Prospective signal-only variant. Seed bars are a single verified snapshot known
    /// at batchKnownUtc, not a series of historical decisions. The caller must independently
    /// bind that exact snapshot to source and contract; these strings alone do not authenticate it.
    /// No fills are modeled. Only the latest timely live decision is returned.</summary>
    public static RetestStudyFrame LatestStartupV1(string contract, IReadOnlyList<ScreenerBar> seed,
        DateTimeOffset batchKnownUtc, Func<string, DateTimeOffset, IReadOnlyList<ScreenerBar>, bool> verifySeed,
        IReadOnlyList<ScreenerBar> live, DateTimeOffset asOf, RetestEntry entry, Func<int, decimal>? decisionTickAt = null)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(verifySeed);
        if (!ResearchUniverse.Catalog.Contains(contract, StringComparer.Ordinal) || seed.Count < WarmupDays * 6
            || live.Count == 0 || asOf.Offset != TimeSpan.Zero || batchKnownUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Require a catalog contract, 30 complete UTC seed days and fresh live input.");

        string symbol = contract[..contract.IndexOf('-', StringComparison.Ordinal)] + "USDT";
        string source = $"okx-usdt-swap:{symbol}";
        var step = TimeSpan.FromHours(4);
        var grace = TimeSpan.FromMinutes(5);
        var seedCopy = seed.ToArray();
        var observed = seedCopy.Concat(live).ToArray();
        var featureBars = new ScreenerBar[observed.Length];
        int completeDays = 0;
        for (int i = 0; i < observed.Length; i++)
        {
            var row = observed[i];
            var open = row.Bar.OpenTime.Value;
            var close = row.Bar.CloseTime.Value;
            var known = row.ClosedValueAvailableAt.Value;
            if (row.SourceId != source || row.InstrumentId.Value != symbol || row.Bar.EventTime.Value != close
                || open.UtcTicks % step.Ticks != 0 || close - open != step
                || (i > 0 && observed[i - 1].CloseTime.Value != open))
                throw new ArgumentException("Expected a contiguous, exact OKX USDT-SWAP 4H series.");
            if (i < seedCopy.Length)
            {
                if (row.ReceiveTime.Value > batchKnownUtc || row.AvailabilityTime.Value != batchKnownUtc || close > batchKnownUtc)
                    throw new ArgumentException("Seed must retain the single batch availability, not historical publication times.");
                if (i >= 5 && close.TimeOfDay == TimeSpan.Zero)
                    completeDays++;
            }
            else if (close <= batchKnownUtc || known > asOf || row.ReceiveTime.Value < close || known - close >= grace)
                throw new ArgumentException("Expected post-cutover, timely live receipts available at decision.");
            // Model-grid projection is private to feature computation; original receipts below
            // determine publication and TTL. Seed positions cannot transition the setup automaton.
            featureBars[i] = new(source, row.Bar, row.QuoteVolume, row.CloseTime, row.CloseTime, row.StableSequence);
        }
        if (completeDays < WarmupDays || asOf - observed[^1].CloseTime.Value >= grace
            || !verifySeed(contract, batchKnownUtc, Array.AsReadOnly(seedCopy)))
            throw new ArgumentException("Insufficient days, stale final decision or independently unverified seed.");
        var last = RunCore(featureBars, RetestReplacement.ConfirmFirst, entry, source, seedCopy.Length,
            decisionTickAt is null ? null : i => decisionTickAt(i - seedCopy.Length))[^1];
        var receipt = observed[^1].ClosedValueAvailableAt.Value;
        return last with
        {
            DecisionAt = receipt,
            Order = last.Order is { } intent ? intent with
            {
                DecisionAt = receipt,
                ExpiresAt = receipt + (intent.ExpiresAt - intent.DecisionAt)
            } : null
        };
    }

    private static System.Collections.ObjectModel.ReadOnlyCollection<RetestStudyFrame> RunCore(IReadOnlyList<ScreenerBar> fourHour,
        RetestReplacement replacement, RetestEntry entry, string? executionSourceId, int firstDecision, Func<int, decimal>? decisionTickAt)
    {
        ArgumentNullException.ThrowIfNull(fourHour);
        if (!Enum.IsDefined(replacement))
            throw new ArgumentOutOfRangeException(nameof(replacement));
        if (!Enum.IsDefined(entry))
            throw new ArgumentOutOfRangeException(nameof(entry));
        if (executionSourceId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(executionSourceId);
        var daily = PrizrakResearch.DailyFromFourHour(fourHour);
        var context = PrizrakResearch.C45FourHourFrames(fourHour, daily);
        var exits = PrizrakResearch.CFrames(fourHour, daily);
        var output = new RetestStudyFrame[fourHour.Count];
        Pending? pending = null;
        Direction? priorBreakout = null;
        for (int i = 0; i < fourHour.Count; i++)
        {
            Bar bar = fourHour[i].Bar;
            Direction? regime = context[i].Daily;
            (Direction? direction, decimal level) = AtBreakout(fourHour, i);
            bool fresh = direction.HasValue && direction == regime && direction != priorBreakout;
            priorBreakout = direction;
            if (i < firstDecision || i < WarmupAge || !exits[i - WarmupAge].Atr.HasValue
                || daily.Count < WarmupDays || daily[WarmupDays - 1].CloseTime.Value > bar.OpenTime.Value)
            {
                output[i] = Snapshot("warmup", null);
                continue;
            }

            bool valid = pending is not null && regime == pending.Side
                && Beyond(bar.Close.Value, pending.Level, pending.Side)
                && !Touches(bar, pending.OriginalStop, pending.Side);
            bool confirms = valid && pending!.Trigger is decimal trigger && i <= pending.Deadline
                && Beyond(bar.Close.Value, trigger, pending.Side) && context[i].HighVolume;
            RetestStudyOrder? order = confirms && (entry is RetestEntry.Current or RetestEntry.MarketConfirmation)
                ? Create(fourHour, i, pending!, exits[i].Atr, entry, decisionTickAt?.Invoke(i)) : null;
            bool replace = fresh && (pending is null || replacement switch
            {
                RetestReplacement.ReplaceLatest => true,
                RetestReplacement.ConfirmFirst => !confirms
                    || (order is null && (entry is RetestEntry.Current or RetestEntry.MarketConfirmation)),
                RetestReplacement.Structural => !valid || i > pending.Deadline,
                _ => false
            });
            if (replace)
            {
                int? rejected = replacement == RetestReplacement.ConfirmFirst && confirms && order is null
                    && entry is RetestEntry.Current or RetestEntry.MarketConfirmation ? pending!.SetupIndex : null;
                pending = new(i, direction!.Value, level, Stop(fourHour, i, direction.Value), null,
                    i + RetestBars);
                output[i] = Snapshot("awaiting-retest", pending,
                    entry == RetestEntry.PassiveRetest
                        ? Create(fourHour, i, pending, exits[i].Atr, entry) : null) with
                {
                    RejectedSetupIndex = rejected,
                    RejectionReason = rejected.HasValue ? "invalid-confirmation-geometry" : null
                };
                continue;
            }

            if (pending is null)
            {
                output[i] = Snapshot(regime.HasValue ? "watch" : "neutral", null);
                continue;
            }
            if (!valid)
            {
                output[i] = Snapshot("cancelled", pending);
                pending = null;
                continue;
            }

            bool touch = i <= pending.Deadline && Touches(bar, pending.Level, pending.Side);
            if (touch)
            {
                decimal? atr = exits[i].Atr;
                decimal? depth = atr is > 0m
                    ? (pending.Side == Direction.Long ? pending.Level - bar.Low.Value
                        : bar.High.Value - pending.Level) / atr.Value : null;
                decimal? range = atr is > 0m ? (bar.High.Value - bar.Low.Value) / atr.Value : null;
                pending = pending with
                {
                    TouchCount = pending.TouchCount + 1,
                    Penetration = depth.HasValue ? Math.Max(pending.Penetration ?? 0m, depth.Value) : pending.Penetration,
                    FirstRange = pending.TouchCount == 0 ? range : pending.FirstRange
                };
            }
            if (touch && !pending.Trigger.HasValue)
            {
                pending = pending with
                {
                    Trigger = pending.Side == Direction.Long ? bar.High.Value : bar.Low.Value,
                    Deadline = i + ConfirmationBars
                };
                output[i] = Snapshot("awaiting-confirmation", pending,
                    entry is RetestEntry.StopEntry or RetestEntry.RetestClose
                        ? Create(fourHour, i, pending, exits[i].Atr, entry) : null);
            }
            else if (confirms)
            {
                output[i] = Snapshot((entry is RetestEntry.Current or RetestEntry.MarketConfirmation) && order is null
                    ? "invalid-risk" : "confirmed", pending, order);
                pending = null;
            }
            else if (i >= pending.Deadline)
            {
                output[i] = Snapshot("expired", pending);
                pending = null;
            }
            else
            {
                output[i] = Snapshot(pending.Trigger.HasValue ? "awaiting-confirmation" : "awaiting-retest", pending);
            }
        }
        for (int i = 0; i < output.Length; i++)
            output[i] = output[i] with
            {
                DecisionAt = fourHour[i].ClosedValueAvailableAt.Value,
                Order = output[i].Order is { } order
                    ? order with { SourceId = executionSourceId ?? fourHour[i].SourceId } : null
            };
        return Array.AsReadOnly(output);
    }

    /// <summary>
    /// Apply setup cancellation or replacement to previously emitted early entry intents.
    /// Pending setup transitions are visible only at their decision close. A minute ending
    /// exactly at revocation is pre-revocation; no later OHLC can establish a fill.
    /// No portfolio, occupied-instrument logic, or execution-cost inference occurs here.
    /// </summary>
    public static RetestStudyFill ModelSetupFill(RetestStudyOrder order, IReadOnlyList<RetestStudyFrame> decisions,
        IReadOnlyList<ScreenerBar> minutes, DateTimeOffset observedThrough)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(decisions);
        for (int i = 1; i < decisions.Count; i++)
            if (decisions[i - 1].DecisionAt >= decisions[i].DecisionAt)
                throw new ArgumentException("Setup decisions must be strictly chronological and unique.", nameof(decisions));
        int? setup = null;
        foreach (RetestStudyFrame frame in decisions)
        {
            if (frame.DecisionAt > observedThrough || frame.DecisionAt >= order.ExpiresAt)
                break;
            if (frame.Order == order && frame.DecisionAt == order.DecisionAt)
            {
                setup = frame.SetupIndex;
                if (order.Entry is RetestEntry.Current or RetestEntry.MarketConfirmation)
                    break;
            }
            if (!setup.HasValue || frame.DecisionAt <= order.DecisionAt)
                continue;
            if (frame.SetupIndex == setup && frame.State == "confirmed")
                break;
            if (frame.SetupIndex != setup || frame.State is "cancelled" or "expired" or "invalid-risk")
            {
                RetestStudyFill result = ModelFill(order with { ExpiresAt = frame.DecisionAt }, minutes, observedThrough);
                return result.State == RetestFillState.Expired ? new(RetestFillState.Cancelled) : result;
            }
        }
        if (!setup.HasValue)
            throw new ArgumentException("The order is not visible in its originating decision series.", nameof(decisions));
        return ModelFill(order, minutes, observedThrough);
    }

    /// <summary>
    /// Synthetic/past-observed minute OHLC proxy, not queue-level evidence. Consume only
    /// selected instrument/source bars whose opens are strictly after the decision.
    /// For a boundary-stamped decision, the bar opening at that boundary is conservatively
    /// excluded because close-versus-open event ordering is unresolved. A gap before a
    /// potential fill is unknown, never silently ignored. Caller must pass uncensored
    /// observation time and truncate orders on any separately modeled cancellation.
    /// </summary>
    public static RetestStudyFill ModelFill(RetestStudyOrder order,
        IReadOnlyList<ScreenerBar> minutes, DateTimeOffset observedThrough)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(minutes);
        ValidateOrder(order);
        DateTimeOffset next = FirstMinuteAfter(order.DecisionAt);
        string? source = order.SourceId;
        if (string.IsNullOrWhiteSpace(source))
            return new(RetestFillState.UnknownCoverage);
        foreach (ScreenerBar observation in minutes)
        {
            Bar bar = observation.Bar;
            DateTimeOffset open = bar.OpenTime.Value;
            if (open <= order.DecisionAt)
                continue;
            if (open >= order.ExpiresAt || open >= observedThrough)
                break;
            if (open != next || !ValidMinute(observation, order.Instrument, ref source))
                return new(RetestFillState.UnknownCoverage);
            if (bar.CloseTime.Value > order.ExpiresAt || observation.ClosedValueAvailableAt.Value > observedThrough)
                break;
            decimal? price = Crosses(order, bar);
            if (price.HasValue)
                return new(Beyond(price.Value, order.InitialStop, order.Side) ? RetestFillState.Filled
                    : RetestFillState.InvalidOpeningGeometry, open, observation.ClosedValueAvailableAt.Value, price);
            next = bar.CloseTime.Value;
        }
        if (next < order.ExpiresAt && observedThrough - next >= TimeSpan.FromMinutes(1))
            return new(RetestFillState.UnknownCoverage);
        if (next >= order.ExpiresAt && next == FirstMinuteAfter(order.DecisionAt))
            return new(observedThrough >= order.ExpiresAt ? RetestFillState.UnknownCoverage : RetestFillState.Pending);
        return new(observedThrough >= order.ExpiresAt ? RetestFillState.Expired : RetestFillState.Pending);
    }

    /// <summary>
    /// Post-expiry label for an already proven no-fill; never an input to entry selection.
    /// Thresholds and look-ahead horizon are caller-supplied preregistered research inputs.
    /// Minute OHLC cannot decide the order of ambiguous threshold crossings.
    /// </summary>
    public static RetestNoFillPath DiagnoseNoFill(InstrumentId instrument, Direction side,
        decimal level, decimal favorable, decimal adverse, DateTimeOffset expiresAt,
        DateTimeOffset horizon, IReadOnlyList<ScreenerBar> minutes, DateTimeOffset observedThrough)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        ArgumentNullException.ThrowIfNull(minutes);
        if (!Enum.IsDefined(side) || level <= 0m || favorable <= 0m || adverse <= 0m
            || !Beyond(favorable, level, side) || Beyond(adverse, level, side) || adverse == level
            || horizon <= expiresAt || expiresAt.Offset != TimeSpan.Zero || horizon.Offset != TimeSpan.Zero
            || expiresAt.Ticks % TimeSpan.TicksPerMinute != 0 || horizon.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("No-fill label thresholds or window are invalid.");
        bool returned = false;
        DateTimeOffset next = expiresAt;
        string? source = null;
        foreach (ScreenerBar observation in minutes)
        {
            Bar bar = observation.Bar;
            DateTimeOffset open = bar.OpenTime.Value;
            if (open < expiresAt)
                continue;
            if (open >= horizon || open >= observedThrough)
                break;
            if (open != next || !ValidMinute(observation, instrument, ref source))
                return RetestNoFillPath.UnknownCoverage;
            if (observation.ClosedValueAvailableAt.Value > observedThrough)
                break;
            bool touched = Touches(bar, level, side);
            bool continued = side == Direction.Long ? bar.High.Value >= favorable : bar.Low.Value <= favorable;
            bool failed = Touches(bar, adverse, side);
            if ((continued && failed) || (continued && touched && !returned)
                || (failed && touched && !returned && Beyond(bar.Open.Value, level, side)))
                return RetestNoFillPath.Ambiguous;
            if (failed)
                return returned ? RetestNoFillPath.ReturnThenInvalidation : RetestNoFillPath.Adverse;
            if (continued)
                return returned ? RetestNoFillPath.ReturnThenContinuation : RetestNoFillPath.ContinuationWithoutReturn;
            returned |= touched;
            next = bar.CloseTime.Value;
        }
        return next >= horizon ? returned ? RetestNoFillPath.ReturnWithoutResolution : RetestNoFillPath.Sideways
            : observedThrough - next >= TimeSpan.FromMinutes(1) ? RetestNoFillPath.UnknownCoverage
            : RetestNoFillPath.Pending;
    }

    private static void ValidateOrder(RetestStudyOrder order)
    {
        ArgumentNullException.ThrowIfNull(order.Instrument);
        bool market = order.Entry is RetestEntry.MarketConfirmation or RetestEntry.RetestClose;
        if (!Enum.IsDefined(order.Entry) || !Enum.IsDefined(order.Side)
            || order.InitialStop <= 0m || order.DecisionAt.Offset != TimeSpan.Zero
            || order.ExpiresAt.Offset != TimeSpan.Zero || order.ExpiresAt <= order.DecisionAt
            || order.DecisionAt.Ticks % TimeSpan.TicksPerMinute != 0
            || order.ExpiresAt.Ticks % TimeSpan.TicksPerMinute != 0
            || (market ? order.Price.HasValue : !(order.Price > 0m)
                || !Beyond(order.Price!.Value, order.InitialStop, order.Side)))
            throw new ArgumentException("Retest order is not admissible.", nameof(order));
    }

    private static bool ValidMinute(ScreenerBar observation, InstrumentId instrument, ref string? source)
    {
        if (instrument != observation.InstrumentId
            || observation.Bar.CloseTime.Value - observation.Bar.OpenTime.Value != TimeSpan.FromMinutes(1)
            || (source is not null && !StringComparer.Ordinal.Equals(source, observation.SourceId)))
            return false;
        source ??= observation.SourceId;
        return true;
    }

    private static DateTimeOffset FirstMinuteAfter(DateTimeOffset time) =>
        new(time.Ticks - (time.Ticks % TimeSpan.TicksPerMinute) + TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private static decimal? Crosses(RetestStudyOrder order, Bar bar)
    {
        if (order.Entry is RetestEntry.MarketConfirmation or RetestEntry.RetestClose)
            return bar.Open.Value;
        decimal level = order.Price!.Value;
        if (order.Entry == RetestEntry.StopEntry)
        {
            if (order.Side == Direction.Long)
                return bar.High.Value >= level ? Math.Max(level, bar.Open.Value) : null;
            return bar.Low.Value <= level ? Math.Min(level, bar.Open.Value) : null;
        }
        // Conservative touch proxy: no favorable price improvement or queue inference.
        return Touches(bar, level, order.Side) ? level : null;
    }

    private static RetestStudyOrder? Create(IReadOnlyList<ScreenerBar> bars, int i, Pending pending,
        decimal? atr, RetestEntry entry, decimal? decisionTick = null)
    {
        ScreenerBar bar = bars[i];
        decimal stop = entry is RetestEntry.PassiveRetest ? pending.OriginalStop : Stop(bars, i, pending.Side);
        decimal? price = entry switch
        {
            RetestEntry.Current when atr is > 0m => bar.Close.Value + (pending.Side == Direction.Long ? -0.25m : 0.25m) * atr.Value,
            RetestEntry.StopEntry => pending.Trigger,
            RetestEntry.PassiveRetest => pending.Level,
            _ => null
        };
        bool market = entry is RetestEntry.RetestClose or RetestEntry.MarketConfirmation;
        decimal reference = market ? bar.Close.Value : price ?? 0m;
        if (reference <= 0m || !Beyond(reference, stop, pending.Side))
            return null;
        if (decisionTick is decimal tick)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tick);
            // Priority must be settled on the same executable geometry as publication.
            decimal Snap(decimal value) => (pending.Side == Direction.Short
                ? decimal.Ceiling(value / tick) : decimal.Floor(value / tick)) * tick;
            stop = Snap(stop);
            if (price.HasValue) price = Snap(price.Value);
            reference = market ? bar.Close.Value : price ?? 0m;
            if (stop <= 0m || reference <= 0m || !Beyond(reference, stop, pending.Side))
                return null;
        }
        DateTimeOffset decision = bar.ClosedValueAvailableAt.Value;
        TimeSpan ttl = entry switch
        {
            RetestEntry.PassiveRetest => TimeSpan.FromHours(4 * RetestBars),
            RetestEntry.StopEntry => TimeSpan.FromHours(4 * ConfirmationBars),
            _ => TimeSpan.FromHours(1)
        };
        return new(bar.InstrumentId, pending.Side, entry, decision, decision + ttl, price, stop);
    }

    private static RetestStudyFrame Snapshot(string state, Pending? pending, RetestStudyOrder? order = null) =>
        new(state, pending?.SetupIndex, pending?.Side, pending?.Level, pending?.Trigger,
            pending?.TouchCount ?? 0, pending?.Penetration, pending?.FirstRange, order);

    private static bool Beyond(decimal price, decimal level, Direction side) =>
        side == Direction.Long ? price > level : price < level;

    private static bool Touches(Bar bar, decimal level, Direction side) =>
        side == Direction.Long ? bar.Low.Value <= level : bar.High.Value >= level;

    private static (Direction? Side, decimal Level) AtBreakout(IReadOnlyList<ScreenerBar> bars, int i)
    {
        if (i < Channel)
            return (null, 0m);
        decimal high = bars[i - Channel].Bar.High.Value, low = bars[i - Channel].Bar.Low.Value;
        for (int j = i - Channel + 1; j < i; j++)
        {
            high = Math.Max(high, bars[j].Bar.High.Value);
            low = Math.Min(low, bars[j].Bar.Low.Value);
        }
        return bars[i].Close.Value > high ? (Direction.Long, high)
            : bars[i].Close.Value < low ? (Direction.Short, low) : (null, 0m);
    }

    private static decimal Stop(IReadOnlyList<ScreenerBar> bars, int i, Direction side)
    {
        Bar first = bars[i - StopLookback].Bar;
        decimal stop = side == Direction.Long ? first.Low.Value : first.High.Value;
        for (int j = i - StopLookback + 1; j < i; j++)
            stop = side == Direction.Long ? Math.Min(stop, bars[j].Bar.Low.Value) : Math.Max(stop, bars[j].Bar.High.Value);
        return stop;
    }
}

