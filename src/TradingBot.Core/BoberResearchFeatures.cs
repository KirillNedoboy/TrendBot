// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms at https://mozilla.org/MPL/2.0/.
// Research attribution: Bober XM v2.0, Cryptobeat / buble_lab; KEMAD: QuantumResearch.
namespace TradingBot.Core;

public enum ResearchChannelDirection { Neutral, Bullish, Bearish }

public readonly record struct KalmanEmaResearchState(decimal Estimate, decimal Covariance,
    decimal Center, int Count);

/// <summary>Independent scalar random-walk Kalman/EMA research formula; no admission authority.</summary>
public static class KalmanEmaResearch
{
    public const string Version = "scalar-kalman-ema14-q035-r24-v1";

    public static KalmanEmaResearchState Apply(KalmanEmaResearchState? previous, decimal price,
        decimal processNoise, decimal measurementNoise, int emaPeriod)
    {
        if (price <= 0m || processNoise <= 0m || measurementNoise <= 0m || emaPeriod <= 0
            || previous is { Covariance: < 0m } || previous is { Count: <= 0 })
            throw new ArgumentOutOfRangeException(nameof(price));
        checked
        {
            decimal predicted = (previous?.Covariance ?? 1m) + processNoise;
            decimal gain = predicted / (predicted + measurementNoise);
            decimal prior = previous?.Estimate ?? price;
            decimal estimate = prior + gain * (price - prior);
            decimal center = previous is { } state
                ? state.Center + 2m / (emaPeriod + 1m) * (estimate - state.Center) : estimate;
            return new(estimate, (1m - gain) * predicted, center, (previous?.Count ?? 0) + 1);
        }
    }
}

/// <summary>Bounded rolling median. The current observation is added only after reading the prior median.</summary>
public sealed class MedianTrueRange
{
    public const string Version = "median-true-range-closed-v1";
    private readonly decimal[] _window;
    private int _next;
    private int _count;

    public MedianTrueRange(int period)
    {
        if (period is <= 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(period));
        _window = new decimal[period];
    }

    public decimal? Value
    {
        get
        {
            if (_count != _window.Length) return null;
            Span<decimal> sorted = stackalloc decimal[_window.Length];
            _window.CopyTo(sorted);
            sorted.Sort();
            int middle = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[middle]
                : sorted[middle - 1] / 2m + sorted[middle] / 2m;
        }
    }

    public decimal? Add(decimal high, decimal low, decimal previousClose)
    {
        if (high < low || low <= 0m || previousClose <= 0m)
            throw new ArgumentOutOfRangeException(nameof(high));
        _window[_next] = RollingIndicatorMath.TrueRange(high, low, previousClose);
        _next = (_next + 1) % _window.Length;
        _count = Math.Min(_count + 1, _window.Length);
        return Value;
    }

    public decimal[] Capture()
    {
        decimal[] values = new decimal[_count];
        for (int i = 0; i < _count; i++) values[i] = _window[(_count == _window.Length ? _next + i : i) % _window.Length];
        return values;
    }

    public static MedianTrueRange Restore(int period, IReadOnlyList<decimal> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        MedianTrueRange result = new(period);
        if (ranges.Count > period || ranges.Any(value => value < 0m)) throw new ArgumentException("Invalid median checkpoint.", nameof(ranges));
        for (int i = 0; i < ranges.Count; i++) result._window[i] = ranges[i];
        result._count = ranges.Count;
        result._next = ranges.Count % period;
        return result;
    }
}

public sealed record ResearchChannelValue(decimal Center, decimal Lower, decimal Upper,
    ResearchChannelDirection Direction);

public sealed record BoberResearchPoint(string Version, string SourceEventId, UtcTimestamp AvailableAt,
    long StableSequence, bool GapReset, decimal? TrueRange, decimal? Atr8, decimal? Mtr8,
    decimal? Mtr14, decimal? Mtr50, decimal? AtrMtr, decimal? CurrentTrPriorMtr,
    decimal? Mtr14Mtr50, ResearchChannelValue? EmaAtr, ResearchChannelValue? KemadAtr,
    ResearchChannelValue? EmaMtr, ResearchChannelValue? KemadMtr,
    ResearchChannelValue? LagMatchedAtr, ResearchChannelValue? LagMatchedMtr);

public sealed record BoberResearchCheckpoint(string Version, InstrumentId Instrument, string Timeframe,
    ScreenerBar? LastBar, BoberResearchPoint? LastPoint, KalmanEmaResearchState? Kalman,
    decimal? Ema14, decimal? Ema30, decimal? Atr8, decimal AtrSeedSum, int Count,
    decimal[] Ranges8, decimal[] Ranges14, decimal[] Ranges50,
    ResearchChannelDirection[] Directions);

/// <summary>One native closed-bar stream. Gaps rewarm; exact retries are idempotent; checkpoints are detached copies.</summary>
public sealed class BoberResearchAccumulator
{
    public const string Version = "bober-shadow-native-features-v2";
    private readonly InstrumentId _instrument;
    private readonly string _timeframe;
    private readonly TimeSpan _duration;
    private MedianTrueRange _mtr8 = new(8), _mtr14 = new(14), _mtr50 = new(50);
    private readonly ResearchChannelDirection[] _directions = new ResearchChannelDirection[6];
    private ScreenerBar? _last;
    private BoberResearchPoint? _point;
    private KalmanEmaResearchState? _kalman;
    private decimal? _ema14, _ema30, _atr8;
    private decimal _atrSeedSum;
    private int _count;

    public BoberResearchAccumulator(InstrumentId instrument, string timeframe)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        _instrument = instrument;
        _timeframe = timeframe;
        _duration = timeframe switch
        {
            "15m" => TimeSpan.FromMinutes(15),
            "30m" => TimeSpan.FromMinutes(30),
            "1h" => TimeSpan.FromHours(1),
            _ => throw new ArgumentException("Native research timeframe required.", nameof(timeframe))
        };
    }

    public static ImmutableValueList<BoberResearchPoint> CalculateSeries(
        ScreenerBar[] bars, string timeframe)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Length > 20_000)
            throw new ArgumentException("The saved Bober feature window exceeds its bounded history.", nameof(bars));
        if (bars.Length == 0) return new([]);
        BoberResearchAccumulator stream = new(bars[0].InstrumentId, timeframe);
        List<BoberResearchPoint> points = new(bars.Length);
        foreach (ScreenerBar bar in bars)
            points.Add(stream.Apply(bar, new(bar.ClosedValueAvailableAt, bar.StableSequence)));
        return new(points);
    }

    public BoberResearchPoint Apply(ScreenerBar bar, CausalEventCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (bar.InstrumentId != _instrument || !bar.IsEligible(cursor)
            || bar.CloseTime.Value - bar.Bar.OpenTime.Value != _duration)
            throw new ArgumentException("Wrong stream, native interval or unavailable closed bar.", nameof(bar));
        if (_last is { } last)
        {
            if (last == bar && _point is not null) return _point;
            if (bar.Bar.OpenTime.Value < last.CloseTime.Value || bar.StableSequence <= last.StableSequence
                || bar.ClosedValueAvailableAt.Value < last.ClosedValueAvailableAt.Value)
                throw new ArgumentException("Conflicting or late research input.", nameof(bar));
        }
        bool gap = _last is not null && bar.Bar.OpenTime.Value != _last.CloseTime.Value;
        if (gap) Reset();
        decimal close = bar.Close.Value;
        bool hasPreviousClose = _last is not null;
        decimal previousClose = _last?.Close.Value ?? close;
        decimal tr = RollingIndicatorMath.TrueRange(bar.Bar.High.Value, bar.Bar.Low.Value, previousClose);
        decimal? priorMedian = _mtr8.Value;
        _count = checked(_count + 1);
        _kalman = KalmanEmaResearch.Apply(_kalman, close, 0.35m, 24m, 14);
        _ema14 = _ema14 is { } e14 ? checked(e14 + 2m / 15m * (close - e14)) : close;
        _ema30 = _ema30 is { } e30 ? checked(e30 + 2m / 31m * (close - e30)) : close;
        if (_count <= 8) _atrSeedSum = checked(_atrSeedSum + tr);
        _atr8 = _count < 8 ? null : _count == 8 ? _atrSeedSum / 8m : checked(_atr8!.Value + (tr - _atr8.Value) / 8m);
        decimal? m8 = hasPreviousClose ? _mtr8.Add(bar.Bar.High.Value, bar.Bar.Low.Value, previousClose) : null;
        decimal? m14 = hasPreviousClose ? _mtr14.Add(bar.Bar.High.Value, bar.Bar.Low.Value, previousClose) : null;
        decimal? m50 = hasPreviousClose ? _mtr50.Add(bar.Bar.High.Value, bar.Bar.Low.Value, previousClose) : null;
        _point = new(Version, bar.Bar.EventId, bar.ClosedValueAvailableAt, bar.StableSequence, gap,
            hasPreviousClose ? tr : null, _atr8, m8, m14, m50, Ratio(_atr8, m8),
            hasPreviousClose ? Ratio(tr, priorMedian) : null, Ratio(m14, m50),
            Channel(0, _count >= 14 ? _ema14 : null, _atr8, close),
            Channel(1, _count >= 14 ? _kalman.Value.Center : null, _atr8, close),
            Channel(2, _count >= 14 ? _ema14 : null, m8, close),
            Channel(3, _count >= 14 ? _kalman.Value.Center : null, m8, close),
            Channel(4, _count >= 30 ? _ema30 : null, _atr8, close),
            Channel(5, _count >= 30 ? _ema30 : null, m8, close));
        _last = bar;
        return _point;
    }

    public BoberResearchCheckpoint Capture() => new(Version, _instrument, _timeframe, _last, _point,
        _kalman, _ema14, _ema30, _atr8, _atrSeedSum, _count,
        _mtr8.Capture(), _mtr14.Capture(), _mtr50.Capture(), (ResearchChannelDirection[])_directions.Clone());

    public static BoberResearchAccumulator Restore(BoberResearchCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.Version != Version || checkpoint.Count < 0 || checkpoint.Directions.Length != 6
            || checkpoint.Directions.Any(value => !Enum.IsDefined(value))
            || checkpoint.Ranges8.Length != Math.Min(8, Math.Max(0, checkpoint.Count - 1))
            || checkpoint.Ranges14.Length != Math.Min(14, Math.Max(0, checkpoint.Count - 1))
            || checkpoint.Ranges50.Length != Math.Min(50, Math.Max(0, checkpoint.Count - 1))
            || checkpoint.Kalman?.Count != (checkpoint.Count == 0 ? (int?)null : checkpoint.Count)
            || checkpoint.Count > 0 && (checkpoint.LastBar is null || checkpoint.LastPoint is null))
            throw new ArgumentException("Incompatible research checkpoint.", nameof(checkpoint));
        BoberResearchAccumulator result = new(checkpoint.Instrument, checkpoint.Timeframe)
        {
            _last = checkpoint.LastBar,
            _point = checkpoint.LastPoint,
            _kalman = checkpoint.Kalman,
            _ema14 = checkpoint.Ema14,
            _ema30 = checkpoint.Ema30,
            _atr8 = checkpoint.Atr8,
            _atrSeedSum = checkpoint.AtrSeedSum,
            _count = checkpoint.Count,
            _mtr8 = MedianTrueRange.Restore(8, checkpoint.Ranges8),
            _mtr14 = MedianTrueRange.Restore(14, checkpoint.Ranges14),
            _mtr50 = MedianTrueRange.Restore(50, checkpoint.Ranges50)
        };
        checkpoint.Directions.CopyTo(result._directions, 0);
        return result;
    }

    private void Reset()
    {
        _mtr8 = new(8); _mtr14 = new(14); _mtr50 = new(50);
        Array.Clear(_directions);
        _kalman = null; _ema14 = null; _ema30 = null; _atr8 = null;
        _atrSeedSum = 0m; _count = 0; _last = null;
    }

    private ResearchChannelValue? Channel(int index, decimal? center, decimal? width, decimal price)
    {
        if (center is not { } value || width is not { } range) return null;
        decimal lower = checked(value - 2.7m * range), upper = checked(value + 2m * range);
        if (price > upper) _directions[index] = ResearchChannelDirection.Bullish;
        else if (price < lower) _directions[index] = ResearchChannelDirection.Bearish;
        return new(value, lower, upper, _directions[index]);
    }

    private static decimal? Ratio(decimal? numerator, decimal? denominator) =>
        numerator is { } value && denominator is > 0m ? value / denominator.Value : null;
}
