using System.Text.Json;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ProposalPrizrakStartupStatusTests : IDisposable
{
    private static readonly DateTimeOffset Close = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Close.AddSeconds(5);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("trendbot-prizrak-startup-view-");

    [Theory]
    [InlineData("waiting-for-first-post-seed-4h-close", "ожидается первое новое закрытие 4H")]
    [InlineData("evaluated-fresh-4h-startup-v1", "проверено новое закрытие 4H")]
    [InlineData("evaluated-startup-v1-at-last-4h-close", "проверено на прошлом закрытии 4H (не текущий сигнал)")]
    [InlineData("blocked-startup-noncontiguous-4h-live", "разрыв между начальной историей и новыми свечами 4H")]
    [InlineData("blocked-startup-prizrak:InvalidDataException", "прогрев Prizrak не прошёл проверку")]
    [InlineData("blocked-tick-evidence-write", "не удалось сохранить наблюдение шага цены")]
    [InlineData("superseded-by-verified-prizrak", "проверка передана варианту Prizrak с подтверждённым шагом цены")]
    public void SeparateStatusesDoNotInventCandidates(string startup, string expected)
    {
        Write(startup);
        string text = ProposalStatusView.Read(_root.FullName, Now);
        Assert.Contains("Prizrak (контроль с фиксированным шагом цены) нет проверенных исторических данных контракта", text);
        Assert.Contains("Prizrak (вариант с шагом цены, наблюдённым на каждой свече): недостаточно истории", text);
        Assert.Contains($"Prizrak (прогрев по истории свечей, давление с нуля на новых свечах): {expected}", text);
        Assert.Contains("Donchian готов; Compression с фильтром старшего периода", text);
        Assert.Contains("Retest недостаточно истории; Retest (инициализация по истории, сигналы только на новых закрытиях)", text);
        Assert.Contains("Кандидаты в этом снимке: 0. Это не заявки и не открытые позиции.", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySnapshotsOmitStartupLabelForMissingOrNullField(bool includeNull)
    {
        Write(null, includeNull);
        string text = ProposalStatusView.Read(_root.FullName, Now);
        Assert.DoesNotContain("давление с нуля", text);
        Assert.Contains("Prizrak (вариант с шагом цены, наблюдённым на каждой свече)", text);
        Assert.Contains("Кандидаты в этом снимке: 0", text);
    }

    [Fact]
    public void ExplicitLiveCandidatesRetainPolicyDirectionTimeAndStop()
    {
        Write("evaluated-fresh-4h-startup-v1", candidates: true);
        string text = ProposalStatusView.Read(_root.FullName, Now);
        Assert.Contains("Кандидаты в этом снимке: 2. Это не заявки и не открытые позиции.", text);
        Assert.Contains("BTCUSDT LONG · Prizrak-Startup-v1 (прогрев по истории, давление с нуля) · confirmed-level-retest · 4H · 16:00 UTC · ориентир: 120 · стоп: 110", text);
        Assert.Contains("BTCUSDT SHORT · Prizrak-DecisionTicks-v1 (наблюдённый шаг каждой свечи) · confirmed-ema34-pullback · 4H · 16:00 UTC", text);
    }

    [Theory]
    [InlineData("running", 61)]
    [InlineData("stopped", 0)]
    public void StaleOrStoppedDoesNotDisplayPrizrakStartupCandidate(string state, int delta)
    {
        Write("evaluated-fresh-4h-startup-v1", candidates: true, state: state);
        string text = ProposalStatusView.Read(_root.FullName, Now.AddSeconds(delta));
        Assert.DoesNotContain("BTCUSDT LONG", text);
        Assert.DoesNotContain("Prizrak-Startup-v1", text);
        Assert.DoesNotContain("Кандидаты в этом снимке", text);
    }

    private void Write(string? startup, bool includeNull = false, bool candidates = false, string state = "running")
    {
        var fourHour = new Dictionary<string, string?>
        {
            ["prizrak"] = "blocked-instrument-metadata",
            ["prizrakDecisionTicksV1"] = "warmup-insufficient-okx-history",
            ["retest"] = "warmup-insufficient-okx-history",
            ["retestStartupV1"] = "waiting-for-first-post-seed-4h-close",
        };
        if (startup is not null || includeNull) fourHour["prizrakStartupV1"] = startup;
        var hits = new[]
        {
            new
            {
                strategy = "Prizrak-Startup-v1", variant = "confirmed-level-retest", symbol = "BTCUSDT",
                timeframe = "4H", side = "long", closeUtc = Close, availableUtc = Now, reference = 120m, stop = 110m
            },
            new
            {
                strategy = "Prizrak-DecisionTicks-v1", variant = "confirmed-ema34-pullback", symbol = "BTCUSDT",
                timeframe = "4H", side = "short", closeUtc = Close, availableUtc = Now, reference = 120m, stop = 122m
            }
        };
        string directory = Directory.CreateDirectory(
            Path.Combine(_root.FullName, "artifacts", "strategy-proposal-observer-v1")).FullName;
        File.WriteAllText(Path.Combine(directory, "status.json"), JsonSerializer.Serialize(new
        {
            version = 2,
            checkedUtc = Now,
            feed = "OKX USDT-SWAP",
            mode = "local-candidates-no-orders",
            state,
            symbols = new[] { new
            {
                symbol = "BTCUSDT", donchian1H = "ready", compression1H = "watching-with-htf-gate", h4 = "ready",
                fourHour, candidates = candidates ? hits : hits[..0]
            } },
            universeAtStartup = new[] { new { symbol = "BTCUSDT" } }
        }));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
