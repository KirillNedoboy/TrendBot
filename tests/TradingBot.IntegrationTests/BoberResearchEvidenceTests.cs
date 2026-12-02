using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class BoberResearchEvidenceTests
{
    [Fact]
    public async Task UnapprovedOrUnboundInputsCannotCreateCompleteEvidence()
    {
        string root = Path.Combine(Path.GetTempPath(), "bober-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string request = Path.Combine(root, "request.json"), outputPath = Path.Combine(root, "output");
            SignalValidationRequest model = new("bober-development-v1", "unavailable-observations", new string('0', 64),
                "unavailable-report", new string('0', 64), "unavailable-frozen", "unavailable-archives",
                new(["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"]), new([]), new([]), new([]), 100000);
            File.WriteAllText(request, CoreJsonSerializer.Serialize(model));
            using StringWriter output = new(), error = new();
            Assert.Equal(2, await SignalOnlyCommand.RunAsync(["signal-only", "bober-study", "--request", request, "--output", outputPath],
                output, error, TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(outputPath));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RendererRefusesForeignCausalFeatureClocks()
    {
        UtcTimestamp open = new(new DateTimeOffset(2023, 8, 1, 0, 0, 0, TimeSpan.Zero));
        UtcTimestamp close = new(open.Value.AddMinutes(15));
        ScreenerBar bar = new("synthetic", new Bar("bar", new("TESTUSDT"), close, open, close,
            new(100m), new(101m), new(99m), new(100m), new(1m)), 100m, close, close, 1);
        BoberResearchAccumulator stream = new(new("TESTUSDT"), "15m");
        BoberResearchPoint feature = stream.Apply(bar, new(close, 1));
        BoberResearchCell valid = new("TESTUSDT", "synthetic", "15m", new string('a', 64), new([bar]), new([feature]),
            BoberExitResearch.Calculate([bar], []), new([]));
        BoberResearchCell foreign = valid with
        { Features = new([feature with { AvailableAt = new(close.Value.AddMinutes(15)) }]) };
        Assert.Throws<ArgumentException>(() => BoberResearchChartRenderer.Render(foreign));
    }
}
