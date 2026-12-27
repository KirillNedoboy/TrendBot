using System.Text.Json;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ProposalCandidateHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 20, 5, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("trendbot-proposal-history-");

    private string JournalPath => Path.Combine(_root.FullName, "artifacts", "strategy-proposal-observer-v1", "candidates.json");

    private static object Candidate(DateTimeOffset close, string symbol = "BTCUSDT", string side = "long") => new
    {
        strategy = "Donchian",
        variant = "accepted-close-breakout",
        symbol,
        timeframe = "1H",
        anchorUtc = close.AddHours(-1),
        closeUtc = close,
        availableUtc = close.AddSeconds(5),
        side,
        reference = 120m,
        stop = (decimal?)null
    };

    [Fact]
    public void RecentTenAreSeparateFromCurrentStatusAndReadOnly()
    {
        var baseline = Now.AddMinutes(-5);
        Write(new { version = 1, candidates = Enumerable.Range(0, 12).Select(i => Candidate(baseline.AddHours(-i))).ToArray() });
        var original = File.ReadAllBytes(JournalPath);
        string text = Read();
        Assert.Contains("Нет доступного снимка", text);
        Assert.Contains("Недавние кандидаты из локального журнала: 10 из 12", text);
        Assert.Contains("не уведомления и не заявки", text);
        Assert.Contains("2026-12-18 20:00 UTC · BTCUSDT LONG", text);
        Assert.Contains("2026-12-18 11:00 UTC · BTCUSDT LONG", text);
        Assert.DoesNotContain("2026-12-18 10:00 UTC", text);
        Assert.Equal(original, File.ReadAllBytes(JournalPath));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unsorted")]
    [InlineData("future")]
    [InlineData("bad-side")]
    [InlineData("version")]
    [InlineData("oversize")]
    [InlineData("duplicate-property")]
    public void InvalidJournalFailsClosedWithoutPartialResults(string kind)
    {
        var close = Now.AddMinutes(-5);
        var latest = Candidate(close);
        switch (kind)
        {
            case "duplicate":
                Write(new { version = 1, candidates = new[] { latest, latest } });
                break;
            case "unsorted":
                Write(new { version = 1, candidates = new[] { Candidate(close.AddHours(-1)), latest } });
                break;
            case "future":
                Write(new { version = 1, candidates = new[] { Candidate(Now.AddHours(1)), latest } });
                break;
            case "bad-side":
                Write(new { version = 1, candidates = new[] { latest, Candidate(close.AddHours(-1), side: "buy") } });
                break;
            case "version":
                Write(new { version = 2, candidates = new[] { latest } });
                break;
            case "oversize":
                WriteRaw(new string(' ', 1_048_577));
                break;
            case "duplicate-property":
                WriteRaw("""{"version":1,"version":1,"candidates":[]}""");
                break;
        }
        string text = Read();
        Assert.Contains("журнал недоступен или не прошёл проверку", text);
        Assert.DoesNotContain("BTCUSDT LONG", text);
    }

    [Fact]
    public void StableKeyCanDistinguishTheOppositeSideWithTheSameAnchorAndClose()
    {
        var close = Now.AddMinutes(-5);
        Write(new { version = 1, candidates = new[] { Candidate(close), Candidate(close, side: "short") } });
        string text = Read();
        Assert.Contains("2 из 2", text);
        Assert.True(text.IndexOf("BTCUSDT LONG", StringComparison.Ordinal) < text.IndexOf("BTCUSDT SHORT", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingJournalIsNotTreatedAsAValidEmptyPage()
    {
        Assert.Contains("журнал ещё не создан", Read());
        Write(new { version = 1, candidates = Array.Empty<object>() });
        Assert.Contains("0 из 0", Read());
    }

    private string Read() => ProposalStatusView.Read(_root.FullName, Now);
    private void Write(object payload) => WriteRaw(JsonSerializer.Serialize(payload));

    private void WriteRaw(string payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalPath)!);
        File.WriteAllText(JournalPath, payload);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
