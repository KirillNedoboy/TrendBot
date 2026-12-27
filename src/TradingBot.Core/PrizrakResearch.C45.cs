namespace TradingBot.Core;

/// <summary>Independent offline filters for a C 4+5 setup. Null directions cannot admit a trade.</summary>
public sealed record PrizrakC45Frame(Direction? Daily, Direction? Trend, bool HighVolume, bool LongPass, bool ShortPass);

public static partial class PrizrakResearch
{
    /// <summary>
    /// Daily and four-hour context must have closed by the hourly open and be available
    /// at the decision close. Volume and asymmetric entry filters include that hourly close.
    /// </summary>
    public static IReadOnlyList<PrizrakC45Frame> C45Frames(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> higher) => BuildC45Frames(setup, higher, fourHourSetup: false);

    /// <summary>
    /// Offline 4h decisions use completed UTC days for rule 1 and native setup bars for rules 3 and 4.
    /// The 4h trend filter (rule 2) is excluded from this study.
    /// </summary>
    public static IReadOnlyList<PrizrakC45Frame> C45FourHourFrames(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> daily) => BuildC45Frames(setup, daily, fourHourSetup: true);

    private static System.Collections.ObjectModel.ReadOnlyCollection<PrizrakC45Frame> BuildC45Frames(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> higher, bool fourHourSetup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(higher);
        if (setup.Count == 0)
        {
            return Array.AsReadOnly(Array.Empty<PrizrakC45Frame>());
        }

        InstrumentId instrument = setup[0].InstrumentId;
        TimeSpan setupStep = TimeSpan.FromHours(fourHourSetup ? 4 : 1);
        TimeSpan higherStep = TimeSpan.FromHours(fourHourSetup ? 24 : 4);
        if (ValidateSeries(setup, instrument, nameof(setup), requireAvailableAtClose: true) != setupStep)
        {
            throw new ArgumentException(fourHourSetup ? "Expected four-hour setup bars." : "Expected one-hour setup bars.", nameof(setup));
        }
        if (higher.Count > 0 && ValidateSeries(higher, instrument, nameof(higher), requireAvailableAtClose: false) != higherStep)
        {
            throw new ArgumentException(fourHourSetup ? "Expected daily context bars." : "Expected four-hour context bars.", nameof(higher));
        }

        const int volumeLength = 20;
        var frames = new PrizrakC45Frame[setup.Count];
        var daily = new DailyContext();
        FourHourTrend? trend = fourHourSetup ? null : new();
        var slow = new SlopeEma(34);
        decimal fast = setup[0].Close.Value;
        decimal previousVolume = 0m;
        int next = 0;
        for (int index = 0; index < setup.Count; index++)
        {
            Bar bar = setup[index].Bar;
            DateTimeOffset open = bar.OpenTime.Value;
            // With validated consecutive hourly bars this excludes a partial first UTC day.
            if (!fourHourSetup && index >= 24 && open.UtcDateTime.Hour == 0)
            {
                daily.Advance(setup[index - 1].Close.Value);
            }
            while (next < higher.Count && higher[next].CloseTime.Value <= open
                && higher[next].ClosedValueAvailableAt.Value <= bar.CloseTime.Value)
            {
                if (trend is null)
                    daily.Advance(higher[next].Close.Value);
                else
                    trend.Advance(higher, next);
                next++;
            }
            bool fresh = next > 0 && open - higher[next - 1].CloseTime.Value < higherStep;
            decimal close = bar.Close.Value;
            fast = Ema(fast, close, 13);
            bool longPass = slow.Advance(close) == Direction.Long && close > slow.Value;
            bool shortPass = close < bar.Open.Value && close < fast
                && 3m * (close - bar.Low.Value) <= bar.High.Value - bar.Low.Value;
            bool highVolume = index >= volumeLength && bar.Volume.Value * volumeLength > previousVolume;
            frames[index] = new(!fourHourSetup || fresh ? daily.Side : null, fresh ? trend?.Side : null, highVolume, longPass, shortPass);

            if (index >= volumeLength)
            {
                previousVolume -= setup[index - volumeLength].Bar.Volume.Value;
            }
            previousVolume += bar.Volume.Value;
        }
        return Array.AsReadOnly(frames);
    }

    /// <summary>Aggregate six consecutive native 4h bars per complete UTC day, retaining the latest input cut.</summary>
    public static IReadOnlyList<ScreenerBar> DailyFromFourHour(IReadOnlyList<ScreenerBar> fourHour)
    {
        ArgumentNullException.ThrowIfNull(fourHour);
        if (fourHour.Count == 0)
            return [];
        InstrumentId instrument = fourHour[0].InstrumentId;
        if (ValidateSeries(fourHour, instrument, nameof(fourHour), requireAvailableAtClose: false) != TimeSpan.FromHours(4))
            throw new ArgumentException("Expected four-hour bars.", nameof(fourHour));

        List<ScreenerBar> result = [];
        for (int i = 0; i + 6 <= fourHour.Count; i++)
        {
            Bar first = fourHour[i].Bar;
            if (first.OpenTime.Value.UtcDateTime.Hour != 0)
                continue;
            Bar last = fourHour[i + 5].Bar;
            decimal high = first.High.Value, low = first.Low.Value, volume = 0m, quote = 0m;
            DateTimeOffset receive = fourHour[i].ReceiveTime.Value, available = last.CloseTime.Value;
            long sequence = 0;
            for (int j = i; j < i + 6; j++)
            {
                ScreenerBar input = fourHour[j];
                high = Math.Max(high, input.Bar.High.Value);
                low = Math.Min(low, input.Bar.Low.Value);
                volume += input.Bar.Volume.Value;
                quote += input.QuoteVolume;
                if (input.ReceiveTime.Value > receive) receive = input.ReceiveTime.Value;
                if (input.ClosedValueAvailableAt.Value > available) available = input.ClosedValueAvailableAt.Value;
                sequence = Math.Max(sequence, input.StableSequence);
            }
            Bar bar = new($"prizrak:1d:{first.EventId}", instrument, last.CloseTime, first.OpenTime, last.CloseTime,
                first.Open, new(high), new(low), last.Close, new(volume));
            result.Add(new("prizrak-daily-from-4h", bar, quote, new(receive), new(available), sequence));
        }
        return result.AsReadOnly();
    }

    private sealed class SlopeEma(int length)
    {
        private readonly decimal?[] history = new decimal?[3];
        private int count;

        public decimal Value { get; private set; }

        public Direction? Advance(decimal close)
        {
            Value = count == 0 ? close : Ema(Value, close, length);
            int slot = count++ % history.Length;
            decimal? previous = history[slot];
            history[slot] = Value;
            return Value > previous ? Direction.Long : Value < previous ? Direction.Short : null;
        }
    }

    private sealed class DailyContext
    {
        private const int Length = 10;
        private readonly SlopeEma average = new(Length);
        private decimal seed;
        private int days;

        public Direction? Side { get; private set; }

        public void Advance(decimal close)
        {
            if (days < Length)
            {
                seed += close;
                if (++days == Length)
                {
                    average.Advance(seed / Length);
                }
                return;
            }

            Direction? slope = average.Advance(close);
            Side = slope == Direction.Long && close > average.Value || slope == Direction.Short && close < average.Value
                ? slope : null;
        }
    }

    private sealed class WilderMean(int length)
    {
        private int count;
        private decimal value;

        public decimal? Advance(decimal sample)
        {
            if (count < length)
            {
                value += sample;
                if (++count < length)
                {
                    return null;
                }
                value /= length;
            }
            else
            {
                value += (sample - value) / length;
            }
            return value;
        }
    }

    private sealed class FourHourTrend
    {
        private readonly SlopeEma average = new(21);
        private readonly WilderMean shortAtr = new(14);
        private readonly WilderMean longAtr = new(50);
        private readonly WilderMean positive = new(14);
        private readonly WilderMean negative = new(14);
        private readonly WilderMean adx = new(14);

        public Direction? Side { get; private set; }

        public void Advance(IReadOnlyList<ScreenerBar> bars, int index)
        {
            Side = null;
            Bar current = bars[index].Bar;
            Bar previous = bars[Math.Max(index - 1, 0)].Bar;
            Direction? slope = average.Advance(current.Close.Value);
            decimal tr = RollingIndicatorMath.TrueRange(current.High.Value, current.Low.Value, previous.Close.Value);
            decimal? atr14 = shortAtr.Advance(tr);
            decimal? atr50 = longAtr.Advance(tr);
            if (index == 0)
            {
                return;
            }

            decimal up = current.High.Value - previous.High.Value;
            decimal down = previous.Low.Value - current.Low.Value;
            decimal? plus = positive.Advance(up > down && up > 0m ? up : 0m);
            decimal? minus = negative.Advance(down > up && down > 0m ? down : 0m);
            if (!plus.HasValue || !minus.HasValue)
            {
                return;
            }

            // The common smoothed true-range denominator cancels in the DX ratio.
            decimal sum = plus.Value + minus.Value;
            decimal dx = sum == 0m ? 0m : 100m * Math.Abs(plus.Value - minus.Value) / sum;
            decimal? strength = adx.Advance(dx);
            if (strength >= 20m && atr14 > 0m && atr50 > 0m && atr14 >= 0.80m * atr50)
            {
                (decimal low, decimal high) = Range(bars, index, 20);
                if (high - low >= 4m * atr14)
                {
                    Side = slope;
                }
            }
        }
    }
}
