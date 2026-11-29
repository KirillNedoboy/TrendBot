using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalMicrostructureChartTests
{
    [Fact]
    public void SavedHeatmapPreservesUnchangedBookLevelsAndRejectsFutureSamples()
    {
        LiquidityHistoryAnalysisResult evidence = CreateSyntheticEvidence();
        string hash = Hash(CoreJsonSerializer.Serialize(evidence));
        XElement chart = XElement.Parse(SignalLiquidityChartCommand.Render(evidence, hash));
        XNamespace svg = "http://www.w3.org/2000/svg";
        Assert.Equal(5, chart.Descendants(svg + "rect").Count());
        Assert.Contains(chart.Descendants(svg + "title"), title => title.Value.Contains("price=101; quantity=8; seq=1", StringComparison.Ordinal));
        LaneCBookFrame future = evidence.Books[1] with { AvailabilityTime = new(evidence.Cursor.AsOf.Value.AddSeconds(1)) };
        LiquidityHistoryAnalysisResult invalid = new(evidence.AlgorithmVersion, evidence.ConfigurationVersion,
            evidence.Cursor, evidence.Quality, evidence.SourceState, evidence.IsConfirmable, evidence.BestBid, evidence.BestAsk,
            evidence.MidPrice, evidence.Spread, evidence.BidBandDepth, evidence.AskBandDepth, evidence.BidConcentration,
            evidence.AskConcentration, evidence.OrderFlowImbalance, evidence.Levels, evidence.HistoryRows, new([evidence.Books[0], future]), evidence.Provenance);
        Assert.Throws<ArgumentException>(() => SignalLiquidityChartCommand.Render(invalid, hash));
    }

    [Fact]
    public void DenseNativePriceLevelsDoNotOverlapAndEraseQuantityIntensity()
    {
        UtcTimestamp time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        BookLevel[] bids = Enumerable.Range(0, 500).Select(index => new BookLevel(new(100m - index / 100m), new(1m))).ToArray();
        BookDelta depth = new("dense", new("SYNTHETICUSDT"), time, bids, [new(new(101m), new(2m))]);
        CaptureEnvelope record = CaptureEnvelope.FromMarketEvent("dense-synthetic", 1, depth, time, time, 1,
            new("synthetic", "depth", null, depth.EventId, null, new([]), new(1, 1, null, 1, true)));
        LiquidityHistoryAnalysisResult evidence = LiquidityHistoryAnalytics.Calculate(
            new(new("SYNTHETICUSDT"), new[] { record }, new(new(time.Value.AddSeconds(1)), 1), "synthetic-dense-geometry-only"),
            new("dense-test", new("dense-test", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 1, 2), 1m, 2));
        XNamespace ns = "http://www.w3.org/2000/svg";
        XElement chart = XElement.Parse(SignalLiquidityChartCommand.Render(evidence, Hash(CoreJsonSerializer.Serialize(evidence))));
        var cells = chart.Descendants(ns + "rect").Select(element => (
            Y: double.Parse(element.Attribute("y")!.Value, System.Globalization.CultureInfo.InvariantCulture),
            Height: double.Parse(element.Attribute("height")!.Value, System.Globalization.CultureInfo.InvariantCulture))).OrderBy(cell => cell.Y).ToArray();
        Assert.Equal(501, cells.Length);
        Assert.All(cells, cell => Assert.True(cell.Height > 0d));
        for (int index = 1; index < cells.Length; index++)
            Assert.True(cells[index - 1].Y + cells[index - 1].Height <= cells[index].Y + 0.002d);
    }

    [Fact]
    public async Task LiquidityCliBindsTheHashAndPreservesExistingContent()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string json = CoreJsonSerializer.Serialize(CreateSyntheticEvidence());
            string input = Path.Combine(directory, "synthetic.json"), output = Path.Combine(directory, "heatmap.svg");
            File.WriteAllText(input, json, new UTF8Encoding(false));
            StringWriter stdout = new(), stderr = new();
            string[] args = ["signal-only", "liquidity-chart", "--input", input, "--sha256", Hash(json), "--output", output];
            Assert.Equal(0, await SignalOnlyCommand.RunAsync(args, stdout, stderr, TestContext.Current.CancellationToken));
            Assert.Equal("http://www.w3.org/2000/svg", XElement.Load(output).Name.NamespaceName);
            byte[] original = File.ReadAllBytes(output);
            Assert.Equal(0, SignalLiquidityChartCommand.Run(args, stdout, stderr));
            Assert.Equal(original, File.ReadAllBytes(output));
            File.WriteAllText(output, "unrelated-existing-content");
            Assert.Equal(2, SignalLiquidityChartCommand.Run(args, stdout, stderr));
            Assert.Equal("unrelated-existing-content", File.ReadAllText(output));
            Assert.Equal(2, SignalLiquidityChartCommand.Run(["signal-only", "liquidity-chart", "--input", input,
                "--sha256", new string('0', 64), "--output", Path.Combine(directory, "bad.svg")], stdout, stderr));
            Assert.False(File.Exists(Path.Combine(directory, "bad.svg")));
        }
        finally { Directory.Delete(directory, true); }
    }

    public static LiquidityHistoryAnalysisResult CreateSyntheticEvidence()
    {
        InstrumentId instrument = new("SYNTHETICUSDT");
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        CaptureEnvelope[] records =
        [
            Depth("snapshot", 0, [Level(99m, 10m)], [Level(101m, 8m)], new(1, 1, null, 1, true)),
            Depth("delta", 1, [Level(99m, 6m)], [Level(102m, 5m)], new(2, 2, 1, 1, false)),
            CaptureEnvelope.FromMarketEvent("synthetic-trade", 2, new Trade("trade", instrument, new(start.AddSeconds(2)), new(100m), new(1m), TradeSide.Buy),
                new(start.AddSeconds(2)), new(start.AddSeconds(2)), 2, new("synthetic", "trade", null, "trade", null, []))
        ];
        return LiquidityHistoryAnalytics.Calculate(new(instrument, records, new(new(start.AddSeconds(3)), 2), "synthetic-renderer-test-only"),
            new("synthetic-liquidity-v1", new("synthetic-lane-c-v1", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 2, 10), 2m, 10));
        CaptureEnvelope Depth(string id, long sequence, BookLevel[] bids, BookLevel[] asks, CaptureDepthMetadata metadata)
        {
            UtcTimestamp time = new(start.AddSeconds(sequence));
            BookDelta delta = new(id, instrument, time, bids, asks);
            return CaptureEnvelope.FromMarketEvent("synthetic-depth", sequence, delta, time, time, sequence,
                new("synthetic", "depth", null, id, null, new([]), metadata));
        }
    }
    private static BookLevel Level(decimal price, decimal quantity) => new(new(price), new(quantity));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
