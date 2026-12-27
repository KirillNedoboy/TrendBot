namespace TradingBot.Core.History;

public sealed record DailyPriceZone(GeometryPivot Anchor, decimal Lower, decimal Upper);
public sealed record DailyBreakoutPath(bool Above, decimal Trigger, decimal Destination, DailyPriceZone First, DailyPriceZone Next);
public sealed record DailyMarketMap(DailyPriceZone[] Zones, DailyBreakoutPath[] Paths)
{
    /// <summary>Chart-only zones and conditional geometry. No forecast horizon, fill or trading rule is inferred.</summary>
    public static DailyMarketMap Build(GeometryEvidence evidence, IReadOnlyList<GeometryBar> input, DateTimeOffset cut,
        bool includeScenarios = false, BarInterval? interval = null)
    {
        interval ??= new("1d");
        int window = HistoryGeometry.MacroWindow(interval);
        if (window == 0) return new([], []);
        var eligible = HistoryGeometry.Eligible(input, interval, cut).Where(b => b.Close.HasValue).ToArray();
        if (eligible.Length < 2) return new([], []);
        int segment = eligible.Length - 1;
        while (segment > 0 && eligible[segment - 1].EndUtc == eligible[segment].OpenUtc) segment--;
        var history = eligible.Skip(Math.Max(segment, eligible.Length - window)).ToDictionary(b => b.OpenUtc);
        var bars = eligible.Skip(Math.Max(segment, eligible.Length - 15)).ToArray();
        if (bars.Length < 2) return new([], []);
        decimal price = bars[^1].Close!.Value;
        var ranges = bars.Zip(bars.Skip(1), (previous, current) =>
            Math.Max(current.High - current.Low, Math.Max(Math.Abs(current.High - previous.Close!.Value),
                Math.Abs(current.Low - previous.Close!.Value)))).Order().ToArray();
        decimal width = ranges[ranges.Length / 2] / 4m;
        if (width <= 0m) return new([], []);

        List<DailyPriceZone> zones = [];
        List<DailyBreakoutPath> paths = [];
        foreach (bool above in new[] { false, true })
        {
            List<DailyPriceZone> side = [];
            foreach (var p in evidence.Pivots.Where(p => p.ConfirmedUtc <= cut && p.High == above
                && history.TryGetValue(p.OpenUtc, out var anchor) && anchor.RevisionId == p.RevisionId
                && p.ConfirmedUtc >= anchor.EndUtc && p.ConfirmedUtc >= anchor.AvailableUtc
                && p.Price == (above ? anchor.High : anchor.Low) && (above ? p.Price > price : p.Price < price))
                .OrderBy(p => Math.Abs(p.Price - price)).ThenByDescending(p => p.OpenUtc))
            {
                if (p.Price <= width || p.Price > decimal.MaxValue - width) continue;
                decimal lower = p.Price - width, upper = p.Price + width;
                if (above ? lower <= price : upper >= price) continue;
                if (side.Any(z => lower <= z.Upper && upper >= z.Lower)) continue;
                side.Add(new(p, lower, upper));
                if (side.Count == 2) break;
            }
            zones.AddRange(side);
            if (includeScenarios && side.Count == 2)
            {
                var near = side[0]; var far = side[1];
                paths.Add(new(above, above ? near.Upper : near.Lower, above ? far.Lower : far.Upper, near, far));
            }
        }
        return new(zones.ToArray(), paths.ToArray());
    }
}
