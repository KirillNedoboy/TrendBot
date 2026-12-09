using System.Text.Json;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class FinancialChartStateTests
{
    [Fact]
    public void RestartRestoresDrawingsIndicatorAppearanceAndTemplatesWithoutCrossMarketLeakage()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-chart-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new FinancialChartStateStore(Path.Combine(root, "repo"), root);
            using JsonDocument document = JsonDocument.Parse("""
                {"drawings":[{"id":"manual-1","name":"horizontalStraightLine","points":[{"timestamp":1709251200000,"value":12345.12345678}]}],
                 "indicators":[{"name":"CORE_OBV","visible":true}],"appearance":{"CORE_OBV":{"width":3,"colors":["#112233"],"height":120}},"signalOverlayEnabled":false}
                """);
            state.Save("BTCUSDT/Spot/1h/market", document.RootElement);
            state.Save("templates", document.RootElement);
            var restarted = new FinancialChartStateStore(Path.Combine(root, "repo"), root);
            JsonElement restored = restarted.Read("BTCUSDT/Spot/1h/market")!.Value;
            Assert.Equal(12345.12345678m, restored.GetProperty("drawings")[0].GetProperty("points")[0].GetProperty("value").GetDecimal());
            Assert.Equal(3, restored.GetProperty("appearance").GetProperty("CORE_OBV").GetProperty("width").GetInt32());
            Assert.False(restored.GetProperty("signalOverlayEnabled").GetBoolean());
            Assert.Equal("CORE_OBV", restarted.Read("templates")!.Value.GetProperty("indicators")[0].GetProperty("name").GetString());
            Assert.Null(restarted.Read("BTCUSDT/UsdMPerpetual/1h/market"));
            Assert.Null(restarted.Read("BTCUSDT/Spot/4h/market"));
            Assert.Null(restarted.Read("BTCUSDT/Spot/1h/replay"));
            Assert.Null(new FinancialChartStateStore(Path.Combine(root, "another-repo"), root).Read("BTCUSDT/Spot/1h/market"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RejectedOversizedStateDoesNotReplaceThePreviousDurableSelection()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-chart-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new FinancialChartStateStore(root, root);
            using JsonDocument first = JsonDocument.Parse("{\"selected\":\"CORE_DI\"}");
            state.Save("BTCUSDT/Spot/1h/market", first.RootElement);
            using JsonDocument oversized = JsonDocument.Parse(JsonSerializer.Serialize(new { payload = new string('x', FinancialChartStateStore.MaximumBytes) }));
            Assert.Throws<InvalidDataException>(() => state.Save("BTCUSDT/Spot/1h/market", oversized.RootElement));
            Assert.Equal("CORE_DI", state.Read("BTCUSDT/Spot/1h/market")!.Value.GetProperty("selected").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"version":1,"scope":"BTCUSDT/Spot/1h/market","data":null}""")]
    [InlineData("""{"version":2,"scope":"BTCUSDT/Spot/1h/market","data":{}}""")]
    [InlineData("""{"version":1,"scope":"other","data":{}}""")]
    public void UnsupportedStateIsReportedWithoutOverwritingTheUserFile(string content)
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-chart-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = new FinancialChartStateStore(root, root);
            using JsonDocument valid = JsonDocument.Parse("{}");
            state.Save("BTCUSDT/Spot/1h/market", valid.RootElement);
            string path = Directory.GetFiles(root).Single();
            File.WriteAllText(path, content);
            Assert.Throws<InvalidDataException>(() => state.Read("BTCUSDT/Spot/1h/market"));
            Assert.Equal(content, File.ReadAllText(path));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
