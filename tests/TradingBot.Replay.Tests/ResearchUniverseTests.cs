using TradingBot.Backtesting;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchUniverseTests
{
    private const string Btc = ResearchUniverse.Benchmark;
    private const string Eth = "ETH-USDT-SWAP";
    private const string Sol = "SOL-USDT-SWAP";
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly ResearchRelativeStrengthOptions Options = new(Hour, Hour, 1, 4);
    private static readonly string[] DirectionalOrder = ["long", "short"];
    private static readonly string[] TieOrder = ["a2", "b", "a"];

    [Fact]
    public void CandidateRosterDoesNotGrantAdmission()
    {
        Assert.Equal(20, ResearchUniverse.Catalog.Count);
        Assert.Equal(20, ResearchUniverse.Catalog.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new[] { Btc, Eth, "BNB-USDT-SWAP", "XRP-USDT-SWAP", Sol },
            ResearchUniverse.Catalog.Take(5));
        Assert.Equal(ResearchMarketStatus.MissingMetadata, Evaluate("DOGE-USDT-SWAP", Start, [], []));
        Assert.Equal(ResearchMarketStatus.OutsideCatalog, Evaluate("BNB-USDT", Start, [], []));
    }

    [Fact]
    public void ListingDelistingAndCorrectionAreEvaluatedAsOfDecision()
    {
        var original = new ResearchContractSnapshot(Eth, "OKX", "USDT-SWAP", Start, null, Start.AddHours(-1));
        var late = original with { DelistedAt = Start.AddHours(4), KnownAt = Start.AddHours(6) };
        var bars = Closes(Eth, 0.1m, 0.2m, 0.1m, 0.2m, -0.1m, 0.2m);
        Assert.Equal(ResearchMarketStatus.NotListed, Evaluate(Eth, Start.AddMinutes(-5), [original, late], bars));
        Assert.Equal(ResearchMarketStatus.Eligible, Evaluate(Eth, Start.AddHours(5), [original, late], bars));
        Assert.Equal(ResearchMarketStatus.Delisted, Evaluate(Eth, Start.AddHours(6), [original, late], bars));
        Assert.Equal(ResearchMarketStatus.MissingMetadata,
            Evaluate(Eth, Start.AddHours(5), [original with { Venue = "Binance" }], bars));
        Assert.Equal(ResearchMarketStatus.ConflictingMetadata,
            Evaluate(Eth, Start.AddHours(5), [original, original with { ListedAt = Start.AddHours(2) }], bars));
    }

    [Fact]
    public void StaleGappyOrForeignHistoryDoesNotPass()
    {
        var metadata = new[] { Metadata(Eth) };
        var bars = Closes(Eth, 0.1m, 0.2m, 0.1m);
        Assert.Equal(ResearchMarketStatus.StaleHistory, Evaluate(Eth, Start.AddHours(5), metadata, bars));
        Assert.Equal(ResearchMarketStatus.MissingHistory,
            Evaluate(Eth, Start.AddHours(3), metadata, bars.Where(item => item.CloseTime != Start.AddHours(2))));
        Assert.Equal(ResearchMarketStatus.MissingHistory,
            Evaluate(Eth, Start.AddHours(3), metadata, bars.Select(item => item with { Product = "SPOT" })));
        Assert.Equal(ResearchMarketStatus.ConflictingHistory,
            Evaluate(Eth, Start.AddHours(3), metadata, bars.Append(bars[^1] with { Close = 2m })));
    }

    [Fact]
    public void CalculatesBetaFromPrecedingPeriodsAndRanksBothDirections()
    {
        var at = Start.AddHours(5);
        var bars = Closes(Btc, -0.1m, 0.1m, -0.1m, 0.1m, 0.1m)
            .Concat(Closes(Eth, -0.15m, 0.15m, -0.05m, 0.05m, 0.2m)).ToArray();
        var result = ResearchUniverse.Rank(at, [new("short", Eth, false), new("long", Eth, true)],
            [Metadata(Eth), Metadata(Btc)], bars, Options);
        Assert.Equal(DirectionalOrder, result.Select(item => item.Signal.SignalId));
        Assert.Equal(ResearchMarketStatus.Eligible, result[0].Status);
        Assert.Equal(1.0, result[0].Beta!.Value, 12);
        Assert.Equal(0.1, result[0].RelativeStrength!.Value, 12);
        Assert.Equal(Math.Sqrt(0.01 / 3), result[0].ResidualVolatility!.Value, 12);
        Assert.Equal(Math.Sqrt(3), result[0].DirectionalScore!.Value, 12);
        Assert.Equal(-Math.Sqrt(3), result[1].DirectionalScore!.Value, 12);
    }

    [Fact]
    public void FutureOrNotYetAvailableRecordsCannotChangeAnEarlierRankingAndTiesAreStable()
    {
        var at = Start.AddHours(5);
        var eth = Closes(Eth, -0.15m, 0.15m, -0.05m, 0.05m, 0.2m);
        var bars = Closes(Btc, -0.1m, 0.1m, -0.1m, 0.1m, 0.1m).Concat(eth)
            .Concat(eth.Select(item => item with { InstrumentId = Sol })).ToArray();
        var meta = new[] { Metadata(Btc), Metadata(Eth), Metadata(Sol) };
        var signals = new ResearchRankSignal[] { new("a", Sol, true), new("b", Eth, true), new("a2", Eth, true) };
        var before = ResearchUniverse.Rank(at, signals, meta, bars, Options);
        var extra = bars.Append(eth[^1] with { CloseTime = at.AddHours(1), AvailableAt = at.AddHours(1), Close = 3m })
            .Append(eth[^1] with { AvailableAt = at.AddMinutes(1), Close = 4m }).Reverse();
        var after = ResearchUniverse.Rank(at, signals.Reverse(), meta.Reverse(), extra, Options);
        Assert.Equal(TieOrder, after.Select(item => item.Signal.SignalId));
        Assert.Equal(before.ToArray(), after.ToArray());
    }

    [Fact]
    public void BenchmarkMustAlignAndNeitherZeroVarianceNorBtcSelfComparisonCreatesAScore()
    {
        var at = Start.AddHours(6);
        var eth = Closes(Eth, -0.15m, 0.15m, -0.05m, 0.05m, 0.2m, -0.1m);
        var btc = Closes(Btc, -0.1m, 0.1m, -0.1m, 0.1m, 0.1m, 0.1m);
        var meta = new[] { Metadata(Btc), Metadata(Eth) };
        Assert.Equal(ResearchMarketStatus.MissingBenchmark,
            Assert.Single(ResearchUniverse.Rank(at, [new("x", Eth, true)], meta, btc.SkipLast(1).Concat(eth), Options)).Status);
        var degenerate = Assert.Single(ResearchUniverse.Rank(at, [new("b", Btc, true)], meta, btc, Options));
        Assert.Equal(ResearchMarketStatus.DegenerateResidual, degenerate.Status);
        Assert.Null(degenerate.DirectionalScore);
        var flat = Closes(Btc, 0m, 0m, 0m, 0m, 0m, 0m);
        Assert.Equal(ResearchMarketStatus.DegenerateBenchmark,
            Assert.Single(ResearchUniverse.Rank(at, [new("x", Eth, true)], meta, flat.Concat(eth), Options)).Status);
    }

    [Fact]
    public void RejectsDuplicateDecisionIdsRatherThanUsingInputOrderToBreakTie()
    {
        Assert.Throws<ArgumentException>(() => ResearchUniverse.Rank(Start,
            [new("x", Eth, true), new("x", Btc, false)], [], [], Options));
    }

    private static ResearchMarketStatus Evaluate(
        string id, DateTimeOffset decision, IEnumerable<ResearchContractSnapshot> metadata,
        IEnumerable<ResearchClose> closes) => ResearchUniverse.Evaluate(id, decision, metadata, closes, Hour, 2, Hour);

    private static ResearchContractSnapshot Metadata(string id) =>
        new(id, "OKX", "USDT-SWAP", Start.AddHours(-1), null, Start.AddHours(-1));

    private static ResearchClose[] Closes(string id, params decimal[] returns)
    {
        var close = 100m;
        var result = new ResearchClose[returns.Length + 1];
        for (var i = 0; i < result.Length; i++)
        {
            var t = Start.AddHours(i);
            result[i] = new ResearchClose(id, t, t, close, "OKX", "USDT-SWAP");
            if (i < returns.Length)
            {
                close *= 1 + returns[i];
            }
        }

        return result;
    }
}
