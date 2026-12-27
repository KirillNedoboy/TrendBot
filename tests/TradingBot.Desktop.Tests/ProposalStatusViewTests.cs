using System.Text.Json;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ProposalStatusViewTests : IDisposable
{
    private static readonly string[] MissingInputs = ["instrument-metadata-unverified", "no-local-1h-checkpoint"];
    private readonly string root = Directory.CreateTempSubdirectory("trendbot-proposal-view-").FullName;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T07:00:03Z", System.Globalization.CultureInfo.InvariantCulture);
    private string StatusPath => Path.Combine(root, "artifacts", "strategy-proposal-observer-v1", "status.json");

    [Fact]
    public void RealShapeSeparatesCandidateFromCatalogAndPositions()
    {
        Write();
        string text = ProposalStatusView.Read(root, Now);
        Assert.Contains("1 из 2", text);
        Assert.Contains("Нет подтверждения проверки последнего закрытия: DOGEUSDT", text);
        Assert.Contains("BTCUSDT SHORT", text);
        Assert.Contains("ориентир: 91.25", text);
        Assert.DoesNotContain("стоп:", text);
        Assert.Contains("Кандидаты в этом снимке: 1", text);
        Assert.Contains("не заявки", text);
    }

    [Fact]
    public void CurrentCatalogSupersedesStartupWithoutPromotingWaitingPairs()
    {
        Write();
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(StatusPath))!.AsObject();
        snapshot["currentUniverse"] = JsonSerializer.SerializeToNode(new[]
        {
            new { symbol = "BTCUSDT", blockers = Array.Empty<string>() },
            new { symbol = "LINKUSDT", blockers = MissingInputs }
        });
        File.WriteAllText(StatusPath, snapshot.ToJsonString());
        string text = ProposalStatusView.Read(root, Now);
        Assert.Contains("LINKUSDT (нет проверенных данных контракта, нет локальных свечей 1H)", text);
        Assert.DoesNotContain("DOGEUSDT", text);
        Assert.Contains("1 из 2", text);
    }

    [Theory]
    [InlineData("stopped", 0)]
    [InlineData("running", 61)]
    [InlineData("running", -1)]
    public void StaleStoppedOrFutureNeverShowCandidate(string state, int seconds)
    {
        Write(state);
        string text = ProposalStatusView.Read(root, Now.AddSeconds(seconds));
        Assert.DoesNotContain("BTCUSDT SHORT", text);
        Assert.DoesNotContain("Кандидаты в этом снимке", text);
    }

    [Fact]
    public void WrongIdentityMissingAndOversizeDoNotBecomeZeroSignals()
    {
        Assert.Contains("неизвестно", ProposalStatusView.Read(root, Now));
        Write(hitSymbol: "DOGEUSDT");
        Assert.Contains("неизвестно", ProposalStatusView.Read(root, Now));
        File.WriteAllBytes(StatusPath, new byte[256 * 1024 + 1]);
        Assert.Contains("неизвестно", ProposalStatusView.Read(root, Now));
    }

    [Fact]
    public void TwentyRowsDoNotProveTwentyFreshEvaluations()
    {
        Write();
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(StatusPath))!.AsObject();
        var rows = snapshot["symbols"]!.AsArray();
        var catalog = snapshot["universeAtStartup"]!.AsArray();
        rows.Add(JsonSerializer.SerializeToNode(new
        {
            symbol = "DOGEUSDT",
            latest1H = Now.AddSeconds(-3),
            evaluated1H = (DateTimeOffset?)null,
            source = "okx-public-rest",
            donchian1H = "blocked-warmup",
            compression1H = "blocked",
            h4 = "blocked",
            candidates = Array.Empty<string>()
        }));
        for (int i = 2; i < 20; i++)
        {
            string symbol = $"TEST{i}USDT";
            catalog.Add(JsonSerializer.SerializeToNode(new { symbol }));
            rows.Add(JsonSerializer.SerializeToNode(new
            {
                symbol,
                latest1H = Now.AddSeconds(-3).AddHours(-1),
                evaluated1H = Now.AddSeconds(-3).AddHours(-1),
                source = "okx-public-rest",
                donchian1H = "evaluated-rest-baseline",
                compression1H = "ready",
                h4 = "blocked",
                candidates = Array.Empty<string>()
            }));
        }
        File.WriteAllText(StatusPath, snapshot.ToJsonString());
        string text = ProposalStatusView.Read(root, Now);
        Assert.Contains("1 из 20", text);
        Assert.Contains("BTCUSDT · локальный поток OKX · 1H: проверено закрытие 2026-12-18 07:00 UTC", text);
        Assert.Contains("DOGEUSDT · OKX public REST · 1H: закрытие 2026-12-18 07:00 UTC получено, проверка не подтверждена", text);
        Assert.Contains("TEST2USDT · OKX public REST · 1H: проверено закрытие 2026-12-18 06:00 UTC (не последнее закрытие)", text);
    }

    [Fact]
    public void LegacyReadinessIsNotEvidenceAndUnexpectedEvaluationFailsClosed()
    {
        Write();
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(StatusPath))!.AsObject();
        var row = snapshot["symbols"]![0]!.AsObject();
        row.Remove("evaluated1H");
        row.Remove("source");
        row.Remove("observed1H");
        File.WriteAllText(StatusPath, snapshot.ToJsonString());
        Assert.Contains("0 из 2", ProposalStatusView.Read(root, Now));
        row["evaluated1H"] = Now.AddSeconds(-3).AddHours(-1);
        File.WriteAllText(StatusPath, snapshot.ToJsonString());
        Assert.Contains("неизвестно", ProposalStatusView.Read(root, Now));
    }

    private void Write(string state = "running", string hitSymbol = "BTCUSDT")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
        var hit = new { symbol = hitSymbol, side = "short", strategy = "Donchian", variant = "Breakout", timeframe = "1h", closeUtc = Now.AddSeconds(-3), availableUtc = Now, reference = 91.25m, stop = (decimal?)null };
        var btc = new { symbol = "BTCUSDT", latest1H = Now.AddSeconds(-3), evaluated1H = Now.AddSeconds(-3), observed1H = Now, source = "okx-local-verified-ledger", donchian1H = "ready", compression1H = "watching-with-htf-gate", h4 = "blocked", candidates = new[] { hit } };
        File.WriteAllText(StatusPath, JsonSerializer.Serialize(new
        {
            version = 2,
            checkedUtc = Now,
            feed = "OKX USDT-SWAP",
            mode = "local-candidates-no-orders",
            state,
            symbols = new[] { btc },
            universeAtStartup = new[] { new { symbol = "BTCUSDT" }, new { symbol = "DOGEUSDT" } }
        }));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
