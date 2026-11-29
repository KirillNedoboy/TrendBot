using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalMarketStudyTests
{
    [Fact]
    public async Task VerifiedPublicArchiveProducesRealDeltaAndMatchedFeatureCoverageWithoutExecutionState()
    {
        using TemporaryDirectory temporary = new();
        DateTimeOffset day = new(2023, 8, 13, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset cut = day.AddHours(12).AddMinutes(1);
        string observations = Path.Combine(temporary.Path, "observations.json");
        UtcTimestamp time = new(cut);
        SignalResearchObservation row = new("synthetic-development", "previously-viewed", "BNBUSDT", "30m", "1h",
            "baseline-FlowAtrRecovery-v1", SetupType.FlowAtrRecovery, Direction.Long, "synthetic-opportunity", false,
            new(cut.AddMinutes(-30)), time, MarketRegime.Range, StructuralDirection.Up, 100m, 98m, 104m, TradePlanState.Ready,
            new([]), 0.5m, 1m, null, new([new("ohlc-reference-FixedTarget-v1", ResearchHoldingState.Closed,
                time, new(cut.AddHours(1)), 100m, 98m, 4m, null, -1m, 4m, 1m, "synthetic-reference")]));
        File.WriteAllText(observations, CoreJsonSerializer.Serialize(new[] { row }));
        string hash = Hash(File.ReadAllBytes(observations));
        SignalMarketStudyRequest request = new("market-volume-development-v1", "BNBUSDT", new(2023, 8, 13), time,
            TimeSpan.FromMilliseconds(1), "native-source-quantity-not-observed-base-or-notional",
            new() { MaxRows = 100, MaxCompressedBytes = 65536, MaxDecompressedBytes = 65536, HttpDeadline = TimeSpan.FromSeconds(2) },
            new("synthetic-volume-v1", MarketVolumeAnchorPolicy.UtcDay, TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
                TimeSpan.FromHours(1), 1m, 0.7m, 100, MarketCvdResetPolicy.ResetAtWindowStart), observations, hash,
            new([row.Trial, "structural-FlowAtrRecovery-v1"]), new(["30m"]), 10, null, null, null, null);
        string requestPath = Path.Combine(temporary.Path, "request.json");
        File.WriteAllText(requestPath, CoreJsonSerializer.Serialize(request));
        using ArchiveHandler handler = new(day);
        using HttpClient http = new(handler);
        StringWriter output = new(), error = new();
        string destination = Path.Combine(temporary.Path, "study");
        int exit = await SignalMarketStudyCommand.RunAsync(["signal-only", "market-study", "--request", requestPath, "--output", destination],
            output, error, publicArchiveClient: http, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error.ToString());
        MarketVolumeAnalysisResult volume = CoreJsonSerializer.Deserialize<MarketVolumeAnalysisResult>(File.ReadAllText(Path.Combine(destination, "volume-evidence.json")));
        Assert.Equal(3m, volume.AggressiveBuyVolume);
        Assert.Equal(2m, volume.AggressiveSellVolume);
        Assert.Equal(1m, volume.VolumeDelta);
        Assert.Equal(0.2m, volume.NormalizedDelta);
        using JsonDocument result = JsonDocument.Parse(File.ReadAllText(Path.Combine(destination, "result.json")));
        Assert.False(result.RootElement.GetProperty("automaticExecutionAllowed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("actualHistoricalNet").ValueKind);
        SignalFeatureAblation[] ablations = CoreJsonSerializer.Deserialize<SignalFeatureAblation[]>(File.ReadAllText(Path.Combine(destination, "ablations.json")));
        SignalFeatureAblation cvd = Assert.Single(ablations, item => item.Version == "utc-anchor-cvd-sign-v1");
        Assert.Equal(1, cvd.SourceOpportunities);
        Assert.Equal(1, cvd.CoveredOpportunities);
        Assert.Equal(1, cvd.Accepted);
        Assert.Equal(4m, cvd.AcceptedSample.GrossExpectancyPercent);
        Assert.Null(cvd.AcceptedSample.NetPnl);
        Assert.Equal(2, handler.Requests);
        Assert.False(Directory.EnumerateFiles(destination, "*.sqlite", SearchOption.AllDirectories).Any());
        using JsonDocument coverage = JsonDocument.Parse(File.ReadAllText(Path.Combine(destination, "trial-coverage.json")));
        JsonElement absent = Assert.Single(coverage.RootElement.EnumerateArray(), cell => cell.GetProperty("entryVersion").GetString() == "structural-FlowAtrRecovery-v1");
        Assert.Equal(0, absent.GetProperty("sourceOpportunities").GetInt32());
        Assert.Equal("NO_OBSERVED_OPPORTUNITY", absent.GetProperty("state").GetString());
        SignalEconomicScenario scenario = new("unapproved-economic-scenario-v1", 1000m, 1000m, 2, 100m, 100m,
            0.01m, 100m, 0.01m, 0.01m, 0.01m, 1m, 0.0002m, 0.0004m, 0.02m, 0.02m,
            TimeSpan.FromMilliseconds(1), EconomicFundingMode.AssumeNoPayment, true, 100);
        string scenarioPath = Path.Combine(temporary.Path, "scenario.json");
        File.WriteAllText(scenarioPath, CoreJsonSerializer.Serialize(scenario));
        string economicDirectory = Path.Combine(temporary.Path, "economic");
        Assert.Equal(0, await SignalEconomicStudyCommand.RunAsync(["signal-only", "economic-study", "--market-study", destination,
            "--scenario", scenarioPath, "--output", economicDirectory], output, error, TestContext.Current.CancellationToken));
        using JsonDocument economic = JsonDocument.Parse(File.ReadAllText(Path.Combine(economicDirectory, "baseline-FlowAtrRecovery-v1-30m-Fixed.json")));
        JsonElement position = economic.RootElement.GetProperty("positions")[0];
        Assert.Equal("closed", position.GetProperty("state").GetString());
        Assert.True(position.GetProperty("costs").GetProperty("fees").GetDecimal() > 0m);
        Assert.Equal("unknown", position.GetProperty("actualHistoricalNet").GetProperty("state").GetString());
        byte[] original = File.ReadAllBytes(Path.Combine(destination, "volume-evidence.json"));
        Assert.Equal(2, await SignalMarketStudyCommand.RunAsync(["signal-only", "market-study", "--request", requestPath, "--output", destination], output, error, publicArchiveClient: http, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(destination, "volume-evidence.json")));
        SignalMarketStudyRequest cached = request with { ExistingTradeArchiveDirectory = Path.Combine(destination, "raw") };
        string cachedRequest = Path.Combine(temporary.Path, "cached-request.json"), cachedOutput = Path.Combine(temporary.Path, "cached-replay");
        File.WriteAllText(cachedRequest, CoreJsonSerializer.Serialize(cached));
        Assert.Equal(0, await SignalMarketStudyCommand.RunAsync(["signal-only", "market-study", "--request", cachedRequest, "--output", cachedOutput],
            output, error, publicArchiveClient: http, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Requests);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(cachedOutput, "volume-evidence.json")));
    }

    [Fact]
    public void SavedFeaturePanelsRejectFutureAvailabilityAndPreserveExplicitOverlaySelection()
    {
        DateTimeOffset clock = new(2023, 8, 13, 12, 0, 0, TimeSpan.Zero);
        UtcTimestamp time = new(clock);
        Trade trade = new("trade", new("BNBUSDT"), time, new(100m), new(2m), TradeSide.Buy);
        CaptureEnvelope record = new(1, "synthetic", 1, 1, CaptureRecordKind.Trade, trade, null,
            time, time, time, time, new("synthetic", "aggTrade", null, trade.EventId, null, []));
        MarketVolumeAnalysisResult volume = MarketVolumeAnalytics.Calculate(new(new("BNBUSDT"), new[] { record }, new(time, 1), null, "synthetic"),
            new("synthetic-volume", MarketVolumeAnchorPolicy.Rolling, TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(5), 1m, 0.7m, 10, MarketCvdResetPolicy.ResetAtWindowStart));
        SignalMarketVolumeChartEvidence evidence = new(new("BNBUSDT"), time, new string('a', 64), "synthetic-modeled-availability", volume);
        string chart = SignalMarketVolumeChartRenderer.Render(evidence, new(true, false, true, false));
        System.Xml.Linq.XElement svg = System.Xml.Linq.XElement.Parse(chart);
        System.Xml.Linq.XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Single(svg.Descendants(ns + "polyline"));
        Assert.NotEmpty(svg.Descendants(ns + "rect"));
        Assert.Throws<ArgumentException>(() => SignalMarketVolumeChartRenderer.Render(evidence with { DecisionAt = new(clock.AddSeconds(-1)) }, new(true, true, true, true)));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class ArchiveHandler : HttpMessageHandler
    {
        private readonly byte[] _zip;
        public int Requests { get; private set; }
        public ArchiveHandler(DateTimeOffset day)
        {
            long start = day.AddHours(12).ToUnixTimeMilliseconds();
            string csv = "agg_trade_id,price,quantity,first_trade_id,last_trade_id,transact_time,is_buyer_maker\n"
                + $"1,100,3,1,1,{start},false\n2,101,2,2,2,{start + 1000},true\n"
                + $"3,100,1,3,3,{start + 120000},false\n4,104,1,4,4,{start + 180000},false\n5,104,1,5,5,{start + 181000},false\n";
            using MemoryStream stream = new();
            using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
            using (StreamWriter writer = new(archive.CreateEntry("BNBUSDT-aggTrades-2023-08-13.csv").Open(), new UTF8Encoding(false)))
                writer.Write(csv);
            _zip = stream.ToArray();
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("data.binance.vision", request.RequestUri!.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Requests++;
            HttpContent content = request.RequestUri.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                ? new StringContent(Hash(_zip) + "  BNBUSDT-aggTrades-2023-08-13.zip\n") : new ByteArrayContent(_zip);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
