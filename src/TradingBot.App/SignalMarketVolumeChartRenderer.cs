using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalMarketVolumeChartEvidence(InstrumentId InstrumentId, UtcTimestamp DecisionAt,
    string ArchiveSha256, string AvailabilityModel, MarketVolumeAnalysisResult Volume);
public sealed record SignalMarketVolumeChartOptions(bool Cvd, bool Delta, bool Profile, bool Footprint);

/// <summary>Layout only: all prices, profiles and CVD values come from saved analytical evidence.</summary>
public static class SignalMarketVolumeChartRenderer
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    public static string Render(SignalMarketVolumeChartEvidence evidence, SignalMarketVolumeChartOptions options,
        SignalQualityDecision? decision = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(evidence.Volume);
        if (evidence.ArchiveSha256.Length != 64 || !evidence.ArchiveSha256.All(char.IsAsciiHexDigit)
            || string.IsNullOrWhiteSpace(evidence.AvailabilityModel)
            || evidence.Volume.Cursor.AsOf != evidence.DecisionAt
            || evidence.Volume.CvdPoints.Any(point => point.AvailabilityTime.Value > evidence.DecisionAt.Value
                || point.EventTime.Value > evidence.DecisionAt.Value))
            throw new ArgumentException("Chart evidence must be hash-bound and available at the decision cut.", nameof(evidence));
        if (decision is not null && (decision.Evidence.Baseline.Identity.InstrumentId != evidence.InstrumentId
            || decision.Evidence.Baseline.DecisionAt != evidence.DecisionAt))
            throw new ArgumentException("Core decision and volume evidence must describe the same instrument and cut.", nameof(decision));
        XElement root = decision is null ? new(Svg + "svg", new XAttribute("role", "img"))
            : XElement.Parse(SignalDecisionChartRenderer.Render(decision));
        int origin = decision is null ? 0 : 800;
        root.SetAttributeValue("viewBox", $"0 0 1000 {origin + 620}");
        root.SetAttributeValue("width", 1000);
        root.SetAttributeValue("height", origin + 620);
        root.Add(new XElement(Svg + "metadata", CoreJsonSerializer.Serialize(new
        {
            Version = "saved-volume-panels-v1",
            evidence.InstrumentId,
            evidence.DecisionAt,
            evidence.ArchiveSha256,
            evidence.AvailabilityModel,
            options,
            VolumeEvidenceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(evidence.Volume)))).ToLowerInvariant(),
            IndependentIndicatorCalculation = false
        })));
        Text(18, 24, $"{evidence.InstrumentId.Value} public trade evidence · {evidence.DecisionAt.Value:yyyy-MM-dd HH:mm:ss} UTC", 14);
        Text(18, 44, $"{evidence.Volume.Quality.Status} · native source-quantity units · {evidence.AvailabilityModel}", 11);
        if (options.Cvd) Series("CVD (window reset)", evidence.Volume.CvdPoints.Select(point =>
            (point.EventTime.Value, point.CumulativeCvd)).ToArray(), 70, 190, "var(--c1,currentColor)");
        if (options.Delta) Series("Individual trade delta (deterministic display sampling)", evidence.Volume.CvdPoints.Select(point =>
            (point.EventTime.Value, point.Delta)).ToArray(), 220, 340, "var(--c2,currentColor)");
        if (options.Profile) DrawProfile();
        if (options.Footprint) DrawFootprint();
        Text(18, 578, $"POC {P(evidence.Volume.Poc)} · VAL {P(evidence.Volume.Val)} · VAH {P(evidence.Volume.Vah)} · trade/anchored VWAP {P(evidence.Volume.AnchoredVwap)}", 11);
        Text(18, 598, "Research only. Historical availability is modeled. No L2 heatmap without synchronized source history; no execution authority.", 10);
        return root.ToString(SaveOptions.DisableFormatting);

        void Series(string title, (DateTimeOffset Time, decimal Value)[] points, double top, double bottom, string color)
        {
            Text(18, top, title, 12);
            if (points.Length == 0) { Text(18, top + 25, "UNKNOWN: no eligible trades", 11); return; }
            decimal minimum = points.Min(point => point.Value), maximum = points.Max(point => point.Value);
            if (minimum == maximum) { minimum -= 1m; maximum += 1m; }
            DateTimeOffset start = evidence.Volume.WindowStart.Value, end = evidence.DecisionAt.Value;
            double seconds = Math.Max(1d, (end - start).TotalSeconds);
            int stride = Math.Max(1, (points.Length + 1199) / 1200);
            List<string> plot = [];
            for (int index = 0; index < points.Length; index += stride) Add(points[index]);
            if ((points.Length - 1) % stride != 0) Add(points[^1]);
            root.Add(new XElement(Svg + "polyline", new XAttribute("points", string.Join(" ", plot)),
                new XAttribute("fill", "none"), new XAttribute("stroke", color), new XAttribute("stroke-width", 1.1),
                new XAttribute("data-panel", title)));
            Text(18, top + 17, $"range {P(minimum)} … {P(maximum)}; last {P(points[^1].Value)}; saved points {points.Length}", 10);
            Line(60, bottom, 635, bottom, "var(--border,currentColor)");
            void Add((DateTimeOffset Time, decimal Value) point) => plot.Add($"{N(60d + Math.Clamp((point.Time - start).TotalSeconds / seconds, 0d, 1d) * 575d)},{N(origin + bottom - (double)((point.Value - minimum) / (maximum - minimum)) * (bottom - top - 35d))}");
        }

        void DrawProfile()
        {
            Text(675, 70, "Trade-derived Volume Profile", 12);
            VolumeAtPriceBin[] bins = evidence.Volume.Profile.ToArray();
            if (bins.Length == 0) { Text(675, 95, "UNKNOWN: no eligible bins", 11); return; }
            decimal low = bins[0].LowerPrice, high = bins[^1].UpperPriceExclusive;
            decimal maxVolume = bins.Max(bin => bin.TotalVolume);
            foreach (VolumeAtPriceBin bin in bins)
            {
                double y = 332d - (double)((bin.LowerPrice - low) / (high - low)) * 230d;
                double height = Math.Max(0.7, (double)((bin.UpperPriceExclusive - bin.LowerPrice) / (high - low)) * 230d);
                double buy = maxVolume == 0m ? 0d : (double)(bin.BuyVolume / maxVolume) * 280d;
                double sell = maxVolume == 0m ? 0d : (double)(bin.SellVolume / maxVolume) * 280d;
                Rect(675, y - height, buy, height, "var(--success,currentColor)", $"{P(bin.LowerPrice)} buy {P(bin.BuyVolume)}");
                Rect(675 + buy, y - height, sell, height, "var(--error,currentColor)", $"{P(bin.LowerPrice)} sell {P(bin.SellVolume)}");
            }
            Text(675, 91, $"{P(low)} … {P(high)}; {bins.Length} saved bins", 10);
        }

        void DrawFootprint()
        {
            Text(18, 374, "Latest footprint candle: saved per-price buy / sell / delta", 12);
            if (evidence.Volume.Footprint.Count == 0) { Text(18, 399, "UNKNOWN: no eligible footprint", 11); return; }
            DateTimeOffset latest = evidence.Volume.Footprint.Max(row => row.CandleStart.Value);
            MarketFootprintRow[] rows = evidence.Volume.Footprint.Where(row => row.CandleStart.Value == latest)
                .OrderByDescending(row => row.Bin.TotalVolume).Take(8).OrderBy(row => row.Bin.LowerPrice).ToArray();
            Text(18, 394, $"{latest:yyyy-MM-dd HH:mm} UTC; up to eight largest observed bins, not hidden zero bins or a complete raw trade count", 10);
            for (int index = 0; index < rows.Length; index++)
            {
                VolumeAtPriceBin bin = rows[index].Bin;
                Text(18 + index % 2 * 480, 417 + index / 2 * 29,
                    $"{P(bin.LowerPrice)}   B {P(bin.BuyVolume)}   S {P(bin.SellVolume)}   Δ {P(bin.Delta)}", 11);
            }
        }
        void Text(double x, double y, string text, int size) => root.Add(new XElement(Svg + "text",
            A("x", x), A("y", y + origin), new XAttribute("fill", "currentColor"),
            new XAttribute("font-family", "sans-serif"), new XAttribute("font-size", size), text));
        void Line(double x1, double y1, double x2, double y2, string color) => root.Add(new XElement(Svg + "line",
            A("x1", x1), A("y1", y1 + origin), A("x2", x2), A("y2", y2 + origin), new XAttribute("stroke", color)));
        void Rect(double x, double y, double width, double height, string color, string title) => root.Add(new XElement(Svg + "rect",
            A("x", x), A("y", y + origin), A("width", width), A("height", height), new XAttribute("fill", color),
            new XElement(Svg + "title", title)));
    }

    private static XAttribute A(string name, double value) => new(name, N(value));
    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string P(decimal? value) => value?.ToString("0.########", CultureInfo.InvariantCulture) ?? "UNKNOWN";
}
