using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Renders saved reconstructed book samples; never interpolates through missing captures.</summary>
public static class SignalLiquidityChartCommand
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length != 8 || args[0] != "signal-only" || args[1] != "liquidity-chart"
            || args[2] != "--input" || args[4] != "--sha256" || args[6] != "--output")
        { error.WriteLine("Usage: signal-only liquidity-chart --input <saved-analysis.json> --sha256 <hash> --output <new.svg>"); return 2; }
        try
        {
            using FileStream source = new(args[3], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length > 16 * 1024 * 1024) throw new InvalidDataException("Saved liquidity analysis exceeds 16 MiB.");
            byte[] bytes = new byte[checked((int)source.Length)]; source.ReadExactly(bytes);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (!StringComparer.OrdinalIgnoreCase.Equals(hash, args[5])) throw new InvalidDataException("Saved analysis hash changed.");
            LiquidityHistoryAnalysisResult evidence = CoreJsonSerializer.Deserialize<LiquidityHistoryAnalysisResult>(System.Text.Encoding.UTF8.GetString(bytes));
            SignalQualityStudyCommand.WriteImmutable(args[7], Render(evidence, hash.ToLowerInvariant()));
            output.WriteLine($"liquidity-chart: synchronized-samples={evidence.Books.Count}; source-state={evidence.SourceState}; execution=false");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException or InvalidOperationException or OverflowException)
        { error.WriteLine("liquidity-chart: " + exception.Message); return 2; }
    }

    public static string Render(LiquidityHistoryAnalysisResult evidence, string sourceSha256)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (sourceSha256.Length != 64 || !sourceSha256.All(char.IsAsciiHexDigit) || evidence.Books.Count > 2000
            || evidence.Books.Sum(book => (long)book.Bids.Count + book.Asks.Count) > 200_000)
            throw new ArgumentException("A hash-bound bounded saved book history is required.", nameof(evidence));
        LaneCBookFrame[] books = evidence.Books.ToArray();
        if (books.Any(book => book.EventTime.Value > evidence.Cursor.AsOf.Value || book.AvailabilityTime.Value > evidence.Cursor.AsOf.Value
            || book.StableSequence > evidence.Cursor.MaxStableSequence)) throw new ArgumentException("Future book samples cannot be drawn.", nameof(evidence));
        for (int index = 1; index < books.Length; index++)
            if (books[index].AvailabilityTime.Value < books[index - 1].AvailabilityTime.Value)
                throw new ArgumentException("Book availability must be ordered.", nameof(evidence));
        XElement root = new(Svg + "svg", new XAttribute("viewBox", "0 0 1000 590"), new XAttribute("width", 1000),
            new XAttribute("height", 590), new XAttribute("role", "img"), new XAttribute("aria-label", "Saved synchronized L2 book quantity samples"));
        root.Add(new XElement(Svg + "title", "Reconstructed L2 samples, not inferred continuous liquidity"),
            new XElement(Svg + "metadata", CoreJsonSerializer.Serialize(new
            {
                SourceSha256 = sourceSha256,
                evidence.Cursor,
                evidence.Quality,
                evidence.SourceState,
                evidence.Provenance,
                Interpolation = false,
                AutomaticExecutionAllowed = false
            })));
        Text(16, 25, "L2 reconstructed book samples · native quantity intensity", 15);
        Text(16, 48, $"{evidence.SourceState} / {evidence.Quality.Status} · {books.Length} saved samples · blank time is unobserved, not zero liquidity", 12);
        Text(16, 68, "Source context: " + evidence.Provenance, 11);
        BookLevel[] levels = books.SelectMany(book => book.Bids.Concat(book.Asks)).ToArray();
        if (levels.Length > 0)
        {
            decimal low = levels.Min(level => level.Price.Value), high = levels.Max(level => level.Price.Value);
            if (low == high) { low -= 0.5m; high += 0.5m; }
            decimal maximum = levels.Max(level => level.Quantity.Value);
            decimal[] prices = levels.Select(level => level.Price.Value).Distinct().Order().ToArray();
            decimal spacing = high - low;
            for (int index = 1; index < prices.Length; index++) spacing = Math.Min(spacing, prices[index] - prices[index - 1]);
            double cellHeight = Math.Min(6d, (double)(spacing / (high - low)) * 370d);
            DateTimeOffset start = books[0].AvailabilityTime.Value;
            double seconds = Math.Max(1d, (evidence.Cursor.AsOf.Value - start).TotalSeconds);
            foreach (LaneCBookFrame book in books)
            {
                double x = 75d + (book.AvailabilityTime.Value - start).TotalSeconds / seconds * 730d;
                Draw(book.Bids, "var(--success,currentColor)"); Draw(book.Asks, "var(--error,currentColor)");
                void Draw(IEnumerable<BookLevel> side, string color)
                {
                    foreach (BookLevel level in side)
                    {
                        double y = 465d - (double)((level.Price.Value - low) / (high - low)) * 370d;
                        root.Add(new XElement(Svg + "rect", A("x", x), A("y", y - cellHeight / 2d), A("width", 3), A("height", cellHeight),
                            new XAttribute("fill", color), A("opacity", maximum == 0m ? 0d : 0.15d + 0.85d * (double)(level.Quantity.Value / maximum)),
                            new XElement(Svg + "title", $"available={book.AvailabilityTime.Value:O}; price={P(level.Price.Value)}; quantity={P(level.Quantity.Value)}; seq={book.StableSequence}")));
                    }
                }
            }
            Text(8, 98, P(high), 11); Text(8, 468, P(low), 11);
            Text(75, 491, $"{start:yyyy-MM-dd HH:mm:ss} — {evidence.Cursor.AsOf.Value:yyyy-MM-dd HH:mm:ss} UTC", 11);
            Text(820, 98, "Max qty " + P(maximum), 11);
        }
        else Text(75, 220, "UNKNOWN: no synchronized book samples; no heatmap is fabricated.", 14);
        Text(16, 521, $"Bid/ask band {P(evidence.BidBandDepth)} / {P(evidence.AskBandDepth)} · spread {P(evidence.Spread)} · absolute-depth change proxy {P(evidence.OrderFlowImbalance)}", 12);
        Text(16, 546, "Sample-count persistence is not time-weighted persistence. Depth-change proxy is not queue-level order flow or proof of absorption.", 11);
        Text(16, 572, "Saved analysis SHA-256 " + sourceSha256, 10);
        return root.ToString(SaveOptions.DisableFormatting);
        void Text(double x, double y, string text, int size) => root.Add(new XElement(Svg + "text", A("x", x), A("y", y),
            new XAttribute("fill", "currentColor"), new XAttribute("font-family", "sans-serif"), new XAttribute("font-size", size), text));
    }
    private static XAttribute A(string name, double value) => new(name, value.ToString("0.###", CultureInfo.InvariantCulture));
    private static string P(decimal? value) => value?.ToString("0.#####", CultureInfo.InvariantCulture) ?? "UNKNOWN";
}
