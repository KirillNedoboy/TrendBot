namespace TradingBot.Core;

public enum PrizrakVariant
{
    Center,
    Flow,
    Hybrid
}

/// <summary>Offline candidate at the close of setup[BarIndex]. Prices are unrounded.</summary>
public sealed record PrizrakSignal(PrizrakVariant Variant, int BarIndex, Direction Direction, decimal Stop, decimal Target);

/// <summary>
/// Independent closed-bar research hypotheses. A and B use the Prizrak v2.1 defaults;
/// C is the separate 55-bar breakout/pullback experiment. No position or execution state.
/// </summary>
public static partial class PrizrakResearch
{
    private const int AtrLength = 14;
    private const int BreakoutLength = 55;

    /// <summary>
    /// Setup bars must be available at their close. Both series use contiguous UTC
    /// [open, close) intervals. A higher bar must have
    /// closed by the setup open and be available by the decision at the setup close.
    /// </summary>
    public static IReadOnlyList<PrizrakSignal> Evaluate(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> higher, decimal tickSize)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(higher);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickSize);
        if (setup.Count == 0 || higher.Count == 0)
        {
            return [];
        }

        var signals = new List<PrizrakSignal>();
        var state = new SetupState(setup, higher);
        var flow = new FlowState();
        var hybrid = new Pullback();
        Direction? slope = null;
        for (int index = 0; index < setup.Count; index++)
        {
            Bar bar = setup[index].Bar;
            decimal previousCenter = state.Center;
            (Direction? trend, decimal center, decimal? atr) = state.Advance(index);
            if (center != previousCenter)
            {
                slope = center > previousCenter ? Direction.Long : Direction.Short;
            }

            Direction? retest = null;
            if (atr.HasValue && 4m * atr.Value >= 0.003m * center && slope.HasValue && Reclaims(bar, center, slope.Value))
            {
                retest = slope;
            }

            Direction? confirmed = flow.Advance(setup, index, center, atr, tickSize, retest);
            decimal? impulse = hybrid.Advance(setup, index, trend, center, flow.NetPressure);
            if (!trend.HasValue || !atr.HasValue)
            {
                continue;
            }

            bool isLong = trend == Direction.Long;
            decimal stop = isLong
                ? Math.Min(bar.Low.Value - 0.15m * atr.Value, bar.Close.Value - tickSize)
                : Math.Max(bar.High.Value + 0.15m * atr.Value, bar.Close.Value + tickSize);
            decimal target = isLong
                ? Math.Max(center + 2m * atr.Value, bar.Close.Value + tickSize)
                : Math.Min(center - 2m * atr.Value, bar.Close.Value - tickSize);
            if (retest == trend)
            {
                signals.Add(new(PrizrakVariant.Center, index, trend.Value, stop, target));
            }
            if (confirmed == trend)
            {
                signals.Add(new(PrizrakVariant.Flow, index, trend.Value, stop, target));
            }
            if (impulse.HasValue)
            {
                signals.Add(new(PrizrakVariant.Hybrid, index, trend.Value, stop, impulse.Value));
            }
        }

        return signals.AsReadOnly();
    }

    private sealed class SetupState
    {
        private readonly IReadOnlyList<ScreenerBar> setup;
        private readonly IReadOnlyList<ScreenerBar> higher;
        private readonly TimeSpan higherStep;
        private readonly Atr volatility = new();
        private int next;

        public SetupState(IReadOnlyList<ScreenerBar> setup, IReadOnlyList<ScreenerBar> higher)
        {
            this.setup = setup;
            this.higher = higher;
            Center = setup[0].Close.Value;
            InstrumentId instrument = setup[0].InstrumentId;
            TimeSpan step = ValidateSeries(setup, instrument, nameof(setup), requireAvailableAtClose: true);
            if (higher.Count == 0)
            {
                return;
            }

            higherStep = ValidateSeries(higher, instrument, nameof(higher), requireAvailableAtClose: false);
            if (higherStep <= step || higherStep.Ticks % step.Ticks != 0)
            {
                throw new ArgumentException("The higher interval must be a larger multiple of the setup interval.", nameof(higher));
            }
        }

        public decimal Center { get; private set; }
        public HigherRegime Regime { get; } = new();

        public (Direction? Trend, decimal Center, decimal? Atr) Advance(int index)
        {
            Bar bar = setup[index].Bar;
            while (next < higher.Count && higher[next].CloseTime.Value <= bar.OpenTime.Value
                && higher[next].ClosedValueAvailableAt.Value <= bar.CloseTime.Value)
            {
                Regime.Advance(higher, next++);
            }

            // A missing or delayed snapshot cannot keep an older trend tradable.
            Direction? trend = next > 0 && bar.OpenTime.Value - higher[next - 1].CloseTime.Value < higherStep
                ? Regime.Trend : null;
            Center = Ema(Center, bar.Close.Value, 34);
            return (trend, Center, volatility.Advance(setup, index));
        }
    }

    private static TimeSpan ValidateSeries(IReadOnlyList<ScreenerBar> bars, InstrumentId instrument,
        string parameter, bool requireAvailableAtClose)
    {
        DateTimeOffset expected = bars[0].Bar.OpenTime.Value;
        TimeSpan step = bars[0].CloseTime.Value - expected;
        if ((expected - DateTimeOffset.UnixEpoch).Ticks % step.Ticks != 0)
        {
            throw new ArgumentException("Series must start on a UTC interval boundary.", parameter);
        }

        foreach (ScreenerBar value in bars)
        {
            if (value.InstrumentId != instrument || value.Bar.OpenTime.Value != expected || value.CloseTime.Value - expected != step)
            {
                throw new ArgumentException("Expected a single instrument and consecutive fixed-duration closed bars.", parameter);
            }
            if (requireAvailableAtClose && value.ClosedValueAvailableAt.Value > value.CloseTime.Value)
            {
                throw new ArgumentException("Setup data must be available at the decision close.", parameter);
            }
            expected = value.CloseTime.Value;
        }

        return step;
    }

    private static bool Reclaims(Bar bar, decimal level, Direction direction) => direction == Direction.Long
        ? bar.Low.Value <= level && bar.Close.Value >= level && bar.Close.Value > bar.Open.Value
        : bar.High.Value >= level && bar.Close.Value <= level && bar.Close.Value < bar.Open.Value;

    private static decimal Ema(decimal previous, decimal current, int length) =>
        previous + (current - previous) * 2m / (length + 1);

    private static (decimal Low, decimal High) Range(IReadOnlyList<ScreenerBar> bars, int end, int length)
    {
        decimal low = bars[end].Bar.Low.Value;
        decimal high = bars[end].Bar.High.Value;
        for (int i = Math.Max(0, end - length + 1); i < end; i++)
        {
            low = Math.Min(low, bars[i].Bar.Low.Value);
            high = Math.Max(high, bars[i].Bar.High.Value);
        }
        return (low, high);
    }

    private sealed class Atr
    {
        private decimal value;

        public decimal? Advance(IReadOnlyList<ScreenerBar> bars, int index)
        {
            Bar bar = bars[index].Bar;
            decimal range = RollingIndicatorMath.TrueRange(bar.High.Value, bar.Low.Value, bars[Math.Max(0, index - 1)].Close.Value);
            if (index < AtrLength)
            {
                value += range;
                if (index < AtrLength - 1)
                {
                    return null;
                }
                value /= AtrLength;
            }
            else
            {
                value += (range - value) / AtrLength;
            }
            return value;
        }
    }

    private static (decimal? Low, decimal? High) ConfirmedPivots(IReadOnlyList<ScreenerBar> bars, int index)
    {
        if (index < 6)
        {
            return (null, null);
        }

        int pivot = index - 3;
        Bar candidate = bars[pivot].Bar;
        (decimal leftLow, decimal leftHigh) = Range(bars, pivot - 1, 3);
        (decimal rightLow, decimal rightHigh) = Range(bars, index, 3);
        // The most recent equal extreme wins; three bars to its right must be strictly inside.
        return (candidate.Low.Value <= leftLow && candidate.Low.Value < rightLow ? candidate.Low.Value : null,
            candidate.High.Value >= leftHigh && candidate.High.Value > rightHigh ? candidate.High.Value : null);
    }

    private sealed class HigherRegime
    {
        private readonly Atr volatility = new();
        private readonly decimal?[] recentAtr = new decimal?[4];
        private decimal fast;
        private decimal slow;
        private decimal? support;
        private decimal? resistance;
        private Direction? previous;

        public Direction? Trend { get; private set; }
        public bool FreshShort { get; private set; }
        public bool Strong { get; private set; }

        public void Advance(IReadOnlyList<ScreenerBar> bars, int index)
        {
            decimal close = bars[index].Close.Value;
            decimal previousFast = fast;
            fast = index == 0 ? close : Ema(fast, close, 21);
            slow = index == 0 ? close : Ema(slow, close, 55);
            decimal? atr = volatility.Advance(bars, index);
            recentAtr[index % recentAtr.Length] = atr;
            if (!atr.HasValue)
            {
                return;
            }

            // Breaks swap roles before the newly confirmed pivots are installed.
            if (close > resistance + 0.1m * atr.Value)
            {
                support = resistance;
                resistance = null;
            }
            else if (close < support - 0.1m * atr.Value)
            {
                resistance = support;
                support = null;
            }

            int pivot = index - 3;
            decimal padding = 0.1m * (recentAtr[pivot % recentAtr.Length] ?? atr.Value);
            (decimal? low, decimal? high) = ConfirmedPivots(bars, index);
            if (low - padding < close)
            {
                support = low - padding;
            }
            if (high + padding > close)
            {
                resistance = high + padding;
            }

            Direction? current = fast > slow && close > support ? Direction.Long
                : fast < slow && close < resistance ? Direction.Short : null;
            if (current.HasValue && current == previous)
            {
                Trend = current;
            }
            previous = current;
            FreshShort = current == Direction.Short && close < fast && fast < previousFast;
            Strong = atr.Value > 0m && (Trend == Direction.Long && fast - slow >= atr.Value
                || Trend == Direction.Short && slow - fast >= atr.Value);
        }
    }

    private sealed class Pullback
    {
        private Direction? armed;
        private int started;
        private decimal level;
        private decimal extreme;

        public decimal? Advance(IReadOnlyList<ScreenerBar> bars, int index, Direction? trend, decimal center, decimal netPressure)
        {
            if (index < BreakoutLength || !trend.HasValue)
            {
                armed = null;
                return null;
            }

            Bar bar = bars[index].Bar;
            (decimal low, decimal high) = Range(bars, index - 1, BreakoutLength);
            bool up = bar.High.Value > high;
            bool down = bar.Low.Value < low;
            bool isLong = trend == Direction.Long;
            if (!armed.HasValue)
            {
                if (up != down && up == isLong)
                {
                    armed = trend;
                    started = index;
                    level = isLong ? high : low;
                    extreme = isLong ? bar.High.Value : bar.Low.Value;
                }
                return null;
            }

            if (trend != armed || index - started > BreakoutLength || (isLong ? down : up))
            {
                armed = null;
                return null;
            }

            // The return candle cannot supply its own target or rearm this setup.
            if ((isLong ? netPressure > 0m && extreme > bar.Close.Value : netPressure < 0m && extreme < bar.Close.Value)
                && (Reclaims(bar, level, trend.Value) || Reclaims(bar, center, trend.Value)))
            {
                armed = null;
                return extreme;
            }

            extreme = isLong ? Math.Max(extreme, bar.High.Value) : Math.Min(extreme, bar.Low.Value);
            return null;
        }
    }
}
