using System.Text.Json;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ProposalDecisionTickStatusTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("evaluated-startup-v1-at-last-4h-close", "проверено на прошлом закрытии 4H (не текущий сигнал)")]
    [InlineData("waiting-for-first-post-seed-4h-close", "ожидается первое новое закрытие 4H")]
    [InlineData("blocked-startup-noncontiguous-4h-live", "разрыв между начальной историей и новыми свечами 4H")]
    public void ProspectiveReadinessIsOptionalAndNotAnActiveSignal(string? retestStartup, string? expected)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var now = new DateTimeOffset(2026, 12, 18, 12, 0, 1, TimeSpan.Zero);
            string directory = Path.Combine(root, "artifacts", "strategy-proposal-observer-v1");
            Directory.CreateDirectory(directory);
            var fourHour = new Dictionary<string, string> { ["prizrak"] = "ready", ["retest"] = "blocked" };
            if (retestStartup is not null)
            {
                fourHour["prizrakDecisionTicksV1"] = "evaluated-at-last-4h-close";
                fourHour["retestStartupV1"] = retestStartup;
            }
            File.WriteAllText(Path.Combine(directory, "status.json"), JsonSerializer.Serialize(new
            {
                version = 2,
                checkedUtc = now,
                feed = "OKX USDT-SWAP",
                mode = "local-candidates-no-orders",
                state = "running",
                symbols = new[] { new { symbol = "BTCUSDT", donchian1H = "ready", compression1H = "blocked", h4 = "ready", fourHour, candidates = Array.Empty<string>() } },
                universeAtStartup = new[] { new { symbol = "BTCUSDT" } }
            }));
            string display = ProposalStatusView.Read(root, now);
            Assert.Contains("Кандидаты в этом снимке: 0", display);
            if (retestStartup is not null)
            {
                Assert.Contains("контроль с фиксированным шагом цены", display);
                Assert.Contains("шагом цены, наблюдённым на каждой свече", display);
                Assert.Contains("не текущий сигнал", display);
                Assert.Contains("Retest нет допуска; Retest (инициализация по истории, сигналы только на новых закрытиях): " + expected, display);
            }
            else Assert.Contains("Prizrak готов; Retest нет допуска", display);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
