using System.Text.Json.Nodes;
using TradingBot.Core;
using Xunit;
using Scanner = TradingBot.App.StrategyProposalSignalScanner;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalForwardCutCommitTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("trendbot-cut-").FullName;
    private const string Symbol = "BTCUSDT";
    private static readonly DateTimeOffset Close = DateTimeOffset.UnixEpoch.AddHours(8);
    private string Final => Path.Combine(_root, "prospective-4h-" + Symbol + ".json");
    private string Intent => Final + Scanner.ForwardCutCommit.Suffix;
    private static Scanner.ForwardFourRow Candle(DateTimeOffset close) =>
        new(close, close.AddSeconds(2), close.AddSeconds(1), 0.1m, 100m, 101m, 99m, 100m, 10m, 1000m);
    private static Scanner.ProposalHit Hit(string symbol) => new("Retest", "Confirm First / Limit", symbol, "4H",
        Close.AddHours(-4), Close, Close.AddSeconds(2), Direction.Long, 100m, 99m);

    [Theory]
    [InlineData("foreign-symbol")]
    [InlineData("foreign-cut")]
    [InlineData("foreign-availability")]
    [InlineData("non-4h")]
    [InlineData("non-forward-strategy")]
    public void RejectsMismatchedDecisionBeforeAnyPublication(string mismatch)
    {
        var journal = Scanner.CandidateJournal.Open(_root);
        var commit = new Scanner.ForwardCutCommit(_root, journal);
        var hit = Hit(Symbol);
        hit = mismatch switch
        {
            "foreign-symbol" => hit with { Symbol = "ETHUSDT" },
            "foreign-cut" => hit with { CloseUtc = Close.AddHours(-4) },
            "foreign-availability" => hit with { AvailableUtc = Close.AddSeconds(6) },
            "non-4h" => hit with { Timeframe = "1H" },
            _ => hit with { Strategy = "Donchian" },
        };
        Assert.Throws<Scanner.ForwardCutFailure>(() => commit.Commit(Symbol, [Candle(Close)], [hit]));
        Assert.Empty(Directory.GetFiles(_root));
        Assert.Equal(0, journal.Count);
    }

    [Theory]
    [InlineData("conflicting-ledger")]
    [InlineData("conflicting-stage")]
    [InlineData("tampered-decisions")]
    [InlineData("truncated-intent")]
    public void RecoveryRejectsConflictingEvidenceAndDoesNotOverwrite(string fault)
    {
        var journal = Scanner.CandidateJournal.Open(_root);
        var commit = new Scanner.ForwardCutCommit(_root, journal, step =>
        {
            if (step == "intent") throw new IOException("synthetic stop");
        });
        Assert.Throws<Scanner.ForwardCutFailure>(() => commit.Commit(Symbol, [Candle(Close)], [Hit(Symbol)]));
        if (fault == "conflicting-ledger") File.WriteAllText(Final, "not original candle bytes");
        else if (fault == "conflicting-stage") File.WriteAllText(Final + ".pending", "other stage");
        else if (fault == "truncated-intent") File.WriteAllText(Intent, "{");
        else
        {
            var intent = JsonNode.Parse(File.ReadAllText(Intent))!;
            intent["cut"]!["hits"]![0]!["reference"] = 500m;
            File.WriteAllText(Intent, intent.ToJsonString());
        }
        var before = Directory.GetFiles(_root).ToDictionary(p => p, File.ReadAllBytes);
        var exception = Record.Exception(() => new Scanner.ForwardCutCommit(_root, journal).Recover());
        Assert.True(exception is InvalidDataException or System.Text.Json.JsonException);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(_root).Order(StringComparer.Ordinal));
        Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        Assert.Equal(0, journal.Count);
    }

    [Fact]
    public async Task ParallelSymbolCommitsKeepBothDecisionsInVersionOneJournal()
    {
        var journal = Scanner.CandidateJournal.Open(_root);
        var commit = new Scanner.ForwardCutCommit(_root, journal);
        var symbols = new[] { Symbol, "ETHUSDT" };
        await Parallel.ForEachAsync(symbols, TestContext.Current.CancellationToken, (symbol, _) =>
        {
            commit.Commit(symbol, [Candle(Close)], [Hit(symbol)]);
            return ValueTask.CompletedTask;
        });
        var reopened = Scanner.CandidateJournal.Open(_root);
        Assert.Equal(symbols, reopened.Recent(2).Select(x => x.Symbol));
        Assert.All(symbols, symbol => Assert.True(File.Exists(Path.Combine(_root, "prospective-4h-" + symbol + ".json"))));
        Assert.Empty(Directory.GetFiles(_root, "*.pending"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
