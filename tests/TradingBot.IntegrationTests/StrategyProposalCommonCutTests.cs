using System.Globalization;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalCommonCutTests
{
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;
    private static TimeSpan S(int n) => TimeSpan.FromSeconds(n);

    [Fact]
    public void ActualDonchianCutAndUnavailableFourHourArmsUseOneOfflineQuotePath()
    {
        var bars = Enumerable.Range(0, 96).Select(i =>
        {
            UtcTimestamp start = new(Origin.AddHours(i)), close = new(start.Value.AddHours(1));
            decimal price = i == 95 ? 110 : 100;
            Bar bar = new($"test-{i}", Instrument, close, start, close, new(100), new(price + 1), new(98), new(price), new(10));
            return new ScreenerBar("okx-usdt-swap:BTCUSDT", bar, price * 10, close, close, i);
        }).ToArray();
        var hits = StrategyProposalSignalScanner.Evaluate1H(bars).ToArray();
        var real = Assert.Single(hits.Where(h => h.Strategy == "Donchian").ToArray());
        var cut = bars[^1].CloseTime.Value;
        var req = new ProposalCompareCommand.Input("fixed-clock", "BTC-USDT-SWAP", "synthetic", cut, cut, cut.AddHours(2),
            [new("Donchian", real.Variant, "1H", true, [real]),
             new("Compression", "fixed-box-first-retest", "1H", true, []),
             new("Prizrak", "confirmed-level-retest", "4H", false, []),
             new("Retest", "Confirm First / Limit", "4H", false, [])],
            [new("too-early", cut, cut, 1, 94, 95), new("entry", cut.AddSeconds(1), cut.AddSeconds(1), 2, 99, 100),
             new("exit", cut.AddSeconds(3), cut.AddSeconds(3), 3, 105, 106)], S(1), TimeSpan.FromHours(1), S(2), S(5), .001m, .2m);
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var read = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(req, ProposalCompareCommand.Json));
        Assert.Equal(0, ProposalCompareCommand.Run(["proposal-compare"], read, stdout, TextWriter.Null));
        using var json = JsonDocument.Parse(stdout.ToString());
        var results = json.RootElement.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(5, results.Length);
        var actual = Assert.Single(results, r => r.GetProperty("state").GetString() == "observed");
        Assert.Equal("entry", actual.GetProperty("entry").GetProperty("fillQuoteId").GetString());
        Assert.Equal(4.395m, actual.GetProperty("afterFeeAndSlippagePerBaseUnit").GetDecimal());
        Assert.Equal(2, results.Count(r => r.GetProperty("state").GetString() == "entryUnknown"));
        Assert.Equal(2, results.Count(r => r.GetProperty("state").GetString() == "noEntry"));
        using var bad = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(req with { Instrument = "ETH-USDT-SWAP" }, ProposalCompareCommand.Json));
        Assert.NotEqual(0, ProposalCompareCommand.Run(["proposal-compare"], bad, TextWriter.Null, TextWriter.Null));
    }

    [Theory]
    [InlineData("Retest-Startup-v1", "Confirm First / Limit", "Confirm First / Limit")]
    [InlineData("Prizrak-Startup-v1", "confirmed-ema34-pullback", "confirmed-level-and-ema34")]
    [InlineData("Prizrak-DecisionTicks-v1", "confirmed-level-retest", "confirmed-level-and-ema34")]
    public void VersionedCandidatesReachCliWithoutBeingRelabeled(string strategy, string arm, string emitted)
    {
        var hit = new StrategyProposalSignalScanner.ProposalHit(strategy, emitted, "BTCUSDT", "4H", Origin.AddHours(-4),
            Origin, Origin, Direction.Long, 101m, 96m);
        var req = new ProposalCompareCommand.Input("versioned", "BTC-USDT-SWAP", "synthetic", Origin, Origin,
            Origin.AddHours(2), [new(strategy, arm, "4H", true, [hit])],
            [new("entry", Origin.AddSeconds(1), Origin.AddSeconds(1), 1, 99, 100),
             new("exit", Origin.AddSeconds(3), Origin.AddSeconds(3), 2, 105, 106)],
            S(1), TimeSpan.FromHours(1), S(2), S(5), .001m, .2m);
        using var read = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(req, ProposalCompareCommand.Json));
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(0, ProposalCompareCommand.Run(["proposal-compare"], read, stdout, TextWriter.Null));
        using var json = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(strategy, json.RootElement.GetProperty("includedArms")[0].GetProperty("strategy").GetString());
        Assert.Contains(json.RootElement.GetProperty("rows").EnumerateArray(),
            row => row.GetProperty("state").GetString() == "observed" &&
                row.GetProperty("entry").GetProperty("fillQuoteId").GetString() == "entry");
        var mismatch = req with { Arms = [new(strategy.Split('-')[0], arm, "4H", true, [hit])] };
        using var bad = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(mismatch, ProposalCompareCommand.Json));
        Assert.NotEqual(0, ProposalCompareCommand.Run(["proposal-compare"], bad, TextWriter.Null, TextWriter.Null));
    }

    [Theory]
    [InlineData(RetestEntry.PassiveRetest, ProposalEntryKind.Limit)]
    [InlineData(RetestEntry.StopEntry, ProposalEntryKind.StopMarket)]
    [InlineData(RetestEntry.RetestClose, ProposalEntryKind.Market)]
    public void EarlyRetestOrdersRetainSourceRevocationAndDoNotGuessMissingTrajectory(RetestEntry entry, ProposalEntryKind kind)
    {
        var bars = Enumerable.Range(0, 3).Select(i =>
        {
            UtcTimestamp start = new(Origin.AddHours(4 * i)), end = new(start.Value.AddHours(4));
            Bar bar = new($"demo-{i}", Instrument, end, start, end, new(100), new(102), new(99), new(101), new(10));
            return new ScreenerBar("synthetic", bar, 1000, end, end, i);
        }).ToArray();
        int at = entry == RetestEntry.PassiveRetest ? 0 : 1;
        var t = bars[at].CloseTime.Value;
        var order = new RetestStudyOrder(Instrument, Direction.Long, entry, t, t.AddDays(1),
            kind == ProposalEntryKind.Market ? null : 101m, 98m)
        { SourceId = "synthetic" };
        var frames = bars.Select((b, i) => new RetestStudyFrame(i == at ?
            (entry == RetestEntry.PassiveRetest ? "awaiting-retest" : "awaiting-confirmation") :
            i == 2 ? "cancelled" : "awaiting-retest", 0, Direction.Long, 100m, 101m, 1, null, null, i == at ? order : null)
        { DecisionAt = b.CloseTime.Value }).ToArray();
        var opportunity = new ProposalOpportunity("start", Instrument, bars[0].CloseTime);
        var stopLatency = kind == ProposalEntryKind.StopMarket ? S(1) : default;
        var decision = StrategyProposalRetestEntryBinding.Bind(opportunity, at, frames, bars, "synthetic", S(1), stopLatency);
        Assert.Equal(kind, decision.Intent!.Kind);
        Assert.Equal(bars[^1].CloseTime, decision.Intent.RevocationKnownAt);
        Assert.Equal(ProposalNonEntryKind.MissingEvidence, StrategyProposalRetestEntryBinding.Bind(opportunity, at,
            frames[..^1], bars[..^1], "synthetic", S(1), stopLatency).NonEntry);
        Assert.Throws<ArgumentException>(() => StrategyProposalRetestEntryBinding.Bind(opportunity, at, frames, bars, "wrong", S(1), stopLatency));
    }
}
