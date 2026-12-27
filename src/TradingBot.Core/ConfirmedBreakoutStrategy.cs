namespace TradingBot.Core;

public enum ConfirmedBreakoutMode
{
    Expansion,
    Continuation,
    Retest
}

/// <summary>One closed 4h decision. Only a confirmed signal has unrounded stop and one-hour limit prices.</summary>
public sealed record ConfirmedBreakoutFrame(PrizrakCFrame Exit, Direction? Signal, decimal? InitialStop,
    decimal? Limit, string State)
{
    public int? SetupIndex { get; init; }
}

/// <summary>Deterministic research and observation on consecutive bars with modeled availability at close.</summary>
public static class ConfirmedBreakoutStrategy
{
    private const int WarmupDays = 30;
    private const int CompressionLength = 72;
    private const int ChannelLength = 20;
    private const int StopLength = 13;
    private const int RetestBars = 6;
    private const int ConfirmationBars = 3;

    private sealed record Pending(int Setup, Direction Side, decimal Level, decimal OriginalStop, decimal? Trigger, int Deadline);

    /// <summary>Keep only complete UTC blocks. Validate even discarded edge hours without bridging holes.</summary>
    public static IReadOnlyList<ScreenerBar> AggregateFourHour(IReadOnlyList<ScreenerBar> hourly)
    {
        ArgumentNullException.ThrowIfNull(hourly);
        if (hourly.Count == 0)
            return [];

        List<ScreenerBar> result = new(hourly.Count / 4);
        TimeSpan step = TimeSpan.FromHours(1);
        DateTimeOffset expected = hourly[0].Bar.OpenTime.Value;
        InstrumentId instrument = hourly[0].InstrumentId;
        if ((expected - DateTimeOffset.UnixEpoch).Ticks % step.Ticks != 0)
            throw new ArgumentException("Hourly bars must start on a UTC hour.", nameof(hourly));

        for (int i = 0; i < hourly.Count; i++)
        {
            ScreenerBar input = hourly[i];
            if (input.InstrumentId != instrument || input.Bar.OpenTime.Value != expected
                || input.CloseTime.Value - expected != step || input.ClosedValueAvailableAt != input.CloseTime)
                throw new ArgumentException("Expected consecutive single-instrument hourly bars available at close.", nameof(hourly));
            expected = input.CloseTime.Value;
            if (i < 3 || expected.UtcDateTime.Hour % 4 != 0)
                continue;

            Bar first = hourly[i - 3].Bar;
            decimal high = first.High.Value, low = first.Low.Value, volume = 0m, quote = 0m;
            long sequence = 0;
            for (int j = i - 3; j <= i; j++)
            {
                ScreenerBar hour = hourly[j];
                high = Math.Max(high, hour.Bar.High.Value);
                low = Math.Min(low, hour.Bar.Low.Value);
                volume += hour.Bar.Volume.Value;
                quote += hour.QuoteVolume;
                sequence = Math.Max(sequence, hour.StableSequence);
            }
            Bar bar = new($"confirmed-breakout:4h:{first.EventId}", instrument, input.CloseTime, first.OpenTime,
                input.CloseTime, first.Open, new(high), new(low), input.Close, new(volume));
            result.Add(new("confirmed-breakout-4h", bar, quote, input.CloseTime, input.CloseTime, sequence));
        }
        return result.AsReadOnly();
    }

    public static IReadOnlyList<ConfirmedBreakoutFrame> Evaluate(IReadOnlyList<ScreenerBar> fourHour,
        ConfirmedBreakoutMode mode)
    {
        ArgumentNullException.ThrowIfNull(fourHour);
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        var daily = PrizrakResearch.DailyFromFourHour(fourHour);
        var context = PrizrakResearch.C45FourHourFrames(fourHour, daily);
        var exits = PrizrakResearch.CFrames(fourHour, daily);
        var result = new ConfirmedBreakoutFrame[fourHour.Count];
        Pending? pending = null;
        Direction? previousBreakout = null;
        int regimeId = 0;
        for (int i = 0; i < fourHour.Count; i++)
        {
            Direction? side = context[i].Daily;
            if (side.HasValue && (i == 0 || side != context[i - 1].Daily))
                regimeId++;
            PrizrakCFrame exit = exits[i] with { Regime = side, RegimeId = regimeId };
            Bar bar = fourHour[i].Bar;
            // Compare each close to its own prior channel, including the last warmup bar.
            (Direction? breakout, decimal level) = i >= ChannelLength ? Breakout(fourHour, i) : (null, 0m);
            bool fresh = breakout.HasValue && breakout == side && breakout != previousBreakout;
            previousBreakout = breakout;
            if (i < CompressionLength || !exits[i - CompressionLength].Atr.HasValue
                || daily.Count < WarmupDays || daily[WarmupDays - 1].CloseTime.Value > bar.OpenTime.Value)
            {
                result[i] = Idle(exit, "warmup");
                continue;
            }

            if (fresh)
            {
                Direction direction = breakout!.Value;
                if (mode == ConfirmedBreakoutMode.Expansion)
                {
                    result[i] = context[i].HighVolume && Compressed(fourHour, exits, i)
                        ? Signal(fourHour, i, exit, direction, i) : Idle(exit, "filtered");
                    continue;
                }

                bool retest = mode == ConfirmedBreakoutMode.Retest;
                pending = new(i, direction, level, Stop(fourHour, i, direction), retest ? null : Extreme(bar, direction),
                    i + (retest ? RetestBars : ConfirmationBars));
            }
            else if (pending is not null)
            {
                Direction direction = pending.Side;
                if (side != direction || !Beyond(bar.Close.Value, pending.Level, direction)
                    || Touches(bar, pending.OriginalStop, direction))
                {
                    pending = null;
                    result[i] = Idle(exit, "cancelled");
                    continue;
                }
                if (pending.Trigger is null && Touches(bar, pending.Level, direction))
                {
                    pending = pending with { Trigger = Extreme(bar, direction), Deadline = i + ConfirmationBars };
                }
                else if (pending.Trigger is decimal trigger && Beyond(bar.Close.Value, trigger, direction)
                    && context[i].HighVolume)
                {
                    result[i] = Signal(fourHour, i, exit, direction, pending.Setup);
                    pending = null;
                    continue;
                }
                else if (i == pending.Deadline)
                {
                    pending = null;
                    result[i] = Idle(exit, "expired");
                    continue;
                }
            }
            result[i] = Idle(exit, pending is null ? side.HasValue ? "watch" : "neutral"
                : pending.Trigger.HasValue ? "awaiting-confirmation" : "awaiting-retest");
        }
        return Array.AsReadOnly(result);
    }

    private static ConfirmedBreakoutFrame Idle(PrizrakCFrame exit, string state) => new(exit, null, null, null, state);

    private static ConfirmedBreakoutFrame Signal(IReadOnlyList<ScreenerBar> bars, int index, PrizrakCFrame exit,
        Direction side, int setup)
    {
        decimal stop = Stop(bars, index, side);
        decimal limit = bars[index].Close.Value + (side == Direction.Long ? -0.25m : 0.25m) * exit.Atr!.Value;
        return limit > 0m && Beyond(limit, stop, side)
            ? new(exit, side, stop, limit, "confirmed") { SetupIndex = setup } : Idle(exit, "invalid-risk");
    }

    private static bool Beyond(decimal price, decimal level, Direction side) =>
        side == Direction.Long ? price > level : price < level;

    private static bool Touches(Bar bar, decimal level, Direction side) =>
        side == Direction.Long ? bar.Low.Value <= level : bar.High.Value >= level;

    private static decimal Extreme(Bar bar, Direction side) => side == Direction.Long ? bar.High.Value : bar.Low.Value;

    private static decimal Stop(IReadOnlyList<ScreenerBar> bars, int index, Direction side)
    {
        decimal stop = bars[index - 1].Close.Value;
        for (int i = index - StopLength; i < index; i++)
            stop = side == Direction.Long ? Math.Min(stop, bars[i].Bar.Low.Value) : Math.Max(stop, bars[i].Bar.High.Value);
        return stop;
    }

    private static (Direction? Side, decimal Level) Breakout(IReadOnlyList<ScreenerBar> bars, int index)
    {
        decimal low = bars[index - 1].Close.Value, high = low;
        for (int i = index - ChannelLength; i < index; i++)
        {
            low = Math.Min(low, bars[i].Bar.Low.Value);
            high = Math.Max(high, bars[i].Bar.High.Value);
        }
        decimal close = bars[index].Close.Value;
        return close > high ? (Direction.Long, high) : close < low ? (Direction.Short, low) : (null, 0m);
    }

    private static bool Compressed(IReadOnlyList<ScreenerBar> bars, IReadOnlyList<PrizrakCFrame> frames, int index)
    {
        decimal Ratio(int i) => frames[i].Atr!.Value / bars[i].Close.Value;
        decimal previous = Ratio(index - 1);
        // At or below the 18th order statistic, including ties and the previous observation itself.
        int lower = 0;
        for (int i = index - CompressionLength; i < index - 1; i++)
            if (Ratio(i) < previous && ++lower >= CompressionLength / 4)
                return false;
        return true;
    }
}
