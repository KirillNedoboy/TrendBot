namespace TradingBot.Core.History;

public sealed record GeometryBar(DateTimeOffset OpenUtc, DateTimeOffset EndUtc, DateTimeOffset AvailableUtc,
    decimal High, decimal Low, string RevisionId, decimal? Close = null);
public sealed record GeometryPivot(DateTimeOffset OpenUtc, DateTimeOffset ConfirmedUtc, decimal Price,
    bool High, string RevisionId);
public sealed record GeometryLine(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal StartPrice, decimal EndPrice,
    bool High, bool Channel, bool Log, IReadOnlyList<GeometryPivot> Anchors, int Touches, int Violations, double ResidualAtr,
    DateTimeOffset ContextStartUtc, decimal? ContextStartPrice);
public sealed record GeometryFib(decimal Ratio, decimal Price, GeometryPivot StartAnchor, GeometryPivot EndAnchor);
public sealed record GeometryEvidence(GeometryPivot[] Pivots, GeometryLine[] Lines, GeometryFib[] Fibonacci);

/// <summary>Read-only chart evidence. Only contiguous, closed and available bars participate; no outside data or prices beyond the cut.</summary>
public static class HistoryGeometry
{
    private const int FitAnchors = 12;
    private const int MacroFitAnchors = 24;

    // Chart display windows, not strategy parameters. Native bars retain UTC month lengths and Monday weeks.
    internal static int MacroWindow(BarInterval interval) => interval.Code switch
    {
        "1d" => 366,
        "1w" => 208,
        "1M" => 96,
        _ => 0
    };

    private const int MaximumMarkers = 72;
    private static readonly decimal[] Ratios = [.382m, .5m, .618m, .786m, 1.272m, 1.618m];

    internal static GeometryBar[] Eligible(IReadOnlyList<GeometryBar> input, BarInterval interval, DateTimeOffset cut)
        => input.Where(b => b.EndUtc <= cut && b.AvailableUtc <= cut && b.High >= b.Low
            && b.Low > 0 && (b.Close is null || b.Close >= b.Low && b.Close <= b.High)
            && interval.Floor(b.OpenUtc) == b.OpenUtc && interval.EndExclusive(b.OpenUtc) == b.EndUtc)
            .OrderBy(b => b.OpenUtc).GroupBy(b => b.OpenUtc).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();

    public static GeometryEvidence Analyze(IReadOnlyList<GeometryBar> input, BarInterval interval, DateTimeOffset cut, int wings, bool showLatestContext = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(interval);
        if (wings is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(wings));

        GeometryBar[] bars = Eligible(input, interval, cut);
        if (bars.Length < 2 * wings + 1) return new([], [], []);

        List<GeometryPivot> pivots = [];
        int segmentStart = 0;
        for (int right = 0; right < bars.Length; right++)
        {
            if (right > 0 && bars[right - 1].EndUtc != bars[right].OpenUtc) segmentStart = right;
            if (right - segmentStart < 2 * wings) continue;
            var center = bars[right - wings];
            bool high = true, low = true;
            DateTimeOffset confirmed = bars[right].EndUtc;
            for (int j = right - 2 * wings; j <= right; j++)
            {
                var bar = bars[j];
                if (j != right - wings)
                {
                    high &= center.High > bar.High;
                    low &= center.Low < bar.Low;
                }
                if (bar.AvailableUtc > confirmed) confirmed = bar.AvailableUtc;
            }
            // An outside bar may confirm both; the Fibonacci leg will not choose between same-bar extrema.
            if (high) pivots.Add(new(center.OpenUtc, confirmed, center.High, true, center.RevisionId));
            if (low) pivots.Add(new(center.OpenUtc, confirmed, center.Low, false, center.RevisionId));
        }

        int window = showLatestContext ? MacroWindow(interval) : 0;
        int firstAnchor = window > 0 ? Math.Max(segmentStart, bars.Length - window) : segmentStart;
        GeometryPivot[] current = pivots.Where(p => p.OpenUtc >= bars[firstAnchor].OpenUtc).ToArray();
        DateTimeOffset last = bars[^1].OpenUtc;
        double atr = Enumerable.Range(Math.Max(segmentStart, bars.Length - 14), Math.Min(14, bars.Length - segmentStart))
            .Average(i =>
            {
                double high = (double)bars[i].High, low = (double)bars[i].Low;
                if (i == segmentStart || bars[i - 1].Close is not { } close) return high - low;
                return Math.Max(high - low, Math.Max(Math.Abs(high - (double)close), Math.Abs(low - (double)close)));
            });
        List<GeometryLine> lines = [];
        int limit = window > 0 ? MacroFitAnchors : FitAnchors;
        var highAnchors = current.Where(p => p.High).TakeLast(limit).ToArray();
        var lowAnchors = current.Where(p => !p.High).TakeLast(limit).ToArray();
        foreach (bool log in new[] { false, true })
        {
            double Convert(decimal p) => log ? Math.Log((double)p) : (double)p;
            var fitHigh = Fit(highAnchors, last, Convert);
            var fitLow = Fit(lowAnchors, last, Convert);
            if (fitHigh is { } hi) Add(hi, highAnchors, true, false);
            if (fitLow is { } lo) Add(lo, lowAnchors, false, false);
            if (fitHigh.HasValue && fitLow.HasValue && highAnchors.Length >= 3 && lowAnchors.Length >= 3)
            {
                double slope = Median(Slopes(highAnchors, last, Convert).Concat(Slopes(lowAnchors, last, Convert)));
                // Use the medians of the outer halves of the high/low offsets on the overview.
                // A single wick should not define the full envelope of a long channel.
                double top = Offset(highAnchors, last, Convert, slope, window > 0 ? true : null);
                double bottom = Offset(lowAnchors, last, Convert, slope, window > 0 ? false : null);
                // A parallel channel is observed evidence, not a prediction; no crossing/target is extrapolated.
                if (top > bottom)
                {
                    var all = highAnchors.Concat(lowAnchors).ToArray();
                    var ready = all.Max(p => p.ConfirmedUtc);
                    Add((slope, top), highAnchors, true, true, ready, all);
                    Add((slope, bottom), lowAnchors, false, true, ready, all);
                }
            }

            void Add((double Slope, double Offset) fit, GeometryPivot[] anchors, bool high, bool channel,
                DateTimeOffset? ready = null, GeometryPivot[]? channelAnchors = null)
            {
                DateTimeOffset known = ready ?? anchors.Max(p => p.ConfirmedUtc);
                int startIndex = Array.FindIndex(bars, segmentStart, b => b.OpenUtc >= known);
                if (showLatestContext && startIndex < 0 && known <= cut) startIndex = bars.Length - 1;
                if (startIndex < 0 || !showLatestContext && bars[startIndex].OpenUtc >= last) return;
                DateTimeOffset begin = bars[startIndex].OpenUtc;
                decimal? a = Price(fit.Offset + fit.Slope * Days(begin, last), log);
                decimal? b = Price(fit.Offset, log);
                if (a is null || b is null) return;
                // The same observed true-range scale is used for the linear and log evidence.
                double[] residuals = anchors.Select(p =>
                {
                    decimal? level = Price(fit.Offset + fit.Slope * Days(p.OpenUtc, last), log);
                    return level is { } fitted ? (double)(p.Price - fitted) : double.NaN;
                }).ToArray();
                if (residuals.Any(x => !double.IsFinite(x))) return;
                double tolerance = atr * .5;
                DateTimeOffset context = (channelAnchors ?? anchors).Min(p => p.OpenUtc);
                decimal? contextPrice = Price(fit.Offset + fit.Slope * Days(context, last), log);
                lines.Add(new(begin, last, a.Value, b.Value, high, channel, log, channelAnchors ?? anchors,
                    residuals.Count(r => Math.Abs(r) <= tolerance),
                    residuals.Count(r => high ? r > tolerance : r < -tolerance),
                    atr > 0 ? Median(residuals.Select(Math.Abs)) / atr : 0, context, contextPrice));
            }
        }

        List<GeometryFib> fib = [];
        // A double pivot has unknown intrabar ordering. Do not use it as an end or start anchor.
        var distinct = current.GroupBy(p => p.OpenUtc).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
        if (distinct.Length > 1)
        {
            GeometryPivot end = distinct[^1];
            GeometryPivot? initial = distinct.LastOrDefault(p => p.High != end.High && p.OpenUtc < end.OpenUtc);
            if (initial is { } start && (end.High ? end.Price > start.Price : end.Price < start.Price))
            {
                foreach (decimal ratio in Ratios)
                {
                    try
                    {
                        decimal price = ratio < 1m ? end.Price - ratio * (end.Price - start.Price)
                            : start.Price + ratio * (end.Price - start.Price);
                        if (price > 0) fib.Add(new(ratio, price, start, end));
                    }
                    catch (OverflowException) { /* Unsupported level, not a zero price. */ }
                }
            }
        }
        return new(pivots.TakeLast(MaximumMarkers).ToArray(), lines.ToArray(), fib.ToArray());
    }

    private static (double Slope, double Offset)? Fit(GeometryPivot[] points, DateTimeOffset origin,
        Func<decimal, double> transform)
    {
        if (points.Length < 2) return null;
        double slope = Median(Slopes(points, origin, transform));
        return (slope, Offset(points, origin, transform, slope));
    }

    private static IEnumerable<double> Slopes(GeometryPivot[] points, DateTimeOffset origin, Func<decimal, double> transform)
    {
        for (int i = 0; i < points.Length; i++)
            for (int j = i + 1; j < points.Length; j++)
                yield return (transform(points[j].Price) - transform(points[i].Price))
                    / (Days(points[j].OpenUtc, origin) - Days(points[i].OpenUtc, origin));
    }

    private static double Offset(IEnumerable<GeometryPivot> points, DateTimeOffset origin, Func<decimal, double> transform,
        double slope, bool? outerHigh = null)
    {
        var offsets = points.Select(p => transform(p.Price) - slope * Days(p.OpenUtc, origin)).ToArray();
        if (outerHigh is null) return Median(offsets);
        Array.Sort(offsets);
        int half = offsets.Length / 2;
        return Median(outerHigh.Value ? offsets[half..] : offsets[..^half]);
    }

    private static double Days(DateTimeOffset at, DateTimeOffset origin) => (at - origin).TotalDays;

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length % 2 == 0 ? sorted[sorted.Length / 2 - 1] * .5 + sorted[sorted.Length / 2] * .5
            : sorted[sorted.Length / 2];
    }

    private static decimal? Price(double coordinate, bool log)
    {
        double raw = log ? Math.Exp(coordinate) : coordinate;
        if (!double.IsFinite(raw) || raw <= 0) return null;
        try { decimal price = (decimal)raw; return price > 0 ? price : null; }
        catch (OverflowException) { return null; }
    }
}
