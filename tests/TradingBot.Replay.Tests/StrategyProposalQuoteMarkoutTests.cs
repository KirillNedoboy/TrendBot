using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class StrategyProposalQuoteMarkoutTests
{
    private static readonly InstrumentId Btc = new("BTC-USDT-SWAP");
    private static UtcTimestamp T(int second) => new(DateTimeOffset.UnixEpoch.AddSeconds(second));
    private static TimeSpan S(int seconds) => TimeSpan.FromSeconds(seconds);
    private static ProposalEntryQuote Q(string id, int at, decimal bid, decimal ask, int? known = null) =>
        new(id, Btc, T(at), T(known ?? at), 0, bid, ask);

    private static IReadOnlyList<ProposalQuoteMarkout> Run(Direction side, ProposalEntryKind kind,
        decimal? level, ProposalEntryQuote[] path, int end = 20, decimal? fee = 0.01m,
        EconomicSpreadSource spread = EconomicSpreadSource.ObservedBook) =>
        StrategyProposalQuoteMarkout.Compare([new("o", Btc, T(0))], [new("arm", [new("o",
            new(side, kind, T(0), S(1), S(6), level, kind == ProposalEntryKind.StopMarket ? S(1) : default))])],
            path, [new(Btc, T(0), T(end))], S(2), S(3), new("scenario", spread,
                spread == EconomicSpreadSource.ScenarioAssumption ? 1 : null, 0.5m, null, fee),
            TestContext.Current.CancellationToken);

    [Fact]
    public void ConfirmedRetestOrdersFromActualStudyShareAnOpportunityAndReachMarkout()
    {
        var origin = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var bars = Enumerable.Range(0, 183).Select(i =>
        {
            decimal trend = 100m + i / 10m, wick = i < 130 ? 2 : 1;
            var (close, low, high, volume) = i switch
            {
                180 => (120m, 119m, 122m, 10m),
                181 => (119.5m, 118.9m, 120m, 10m),
                182 => (123m, 122.5m, 125m, 12m),
                _ => (trend, trend - wick, trend + wick, 10m)
            };
            UtcTimestamp start = new(origin.AddHours(4 * i)), end = new(start.Value.AddHours(4));
            Bar bar = new($"demo-{i}", Btc, end, start, end, new(close), new(high), new(low), new(close), new(volume));
            return new ScreenerBar("synthetic", bar, close * volume, end, end, i);
        }).ToArray();
        var opportunity = new ProposalOpportunity("same-breakout", Btc, bars[180].CloseTime);
        var arms = new[] { RetestEntry.Current, RetestEntry.MarketConfirmation }.Select(entry =>
        {
            var frame = ResearchRetest.Run(bars, RetestReplacement.ConfirmFirst, entry)[^1];
            Assert.Throws<ArgumentException>(() => StrategyProposalQuoteMarkout.BindConfirmedRetest(
                opportunity, frame, bars, "another-source", S(1)));
            Assert.Throws<ArgumentException>(() => StrategyProposalQuoteMarkout.BindConfirmedRetest(
                opportunity with { KnownAt = bars[179].CloseTime }, frame, bars, "synthetic", S(1)));
            return new ProposalEntryArm(entry.ToString(), [StrategyProposalQuoteMarkout.BindConfirmedRetest(
                opportunity, frame, bars, "synthetic", S(1))]);
        }).ToArray();
        var clock = bars[^1].CloseTime.Value;
        ProposalEntryQuote Quote(string id, int n, decimal bid) =>
            new(id, Btc, new(clock.AddSeconds(n)), new(clock.AddSeconds(n)), n, bid, bid + 1);
        var rows = StrategyProposalQuoteMarkout.Compare([opportunity], arms,
            [Quote("entry", 1, 124), Quote("exit", 3, 128)], [new(Btc, new(clock), new(clock.AddDays(7)))],
            S(2), S(3), new("synthetic", EconomicSpreadSource.ObservedBook, null, 0m, null, 0.001m),
            TestContext.Current.CancellationToken);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal(opportunity.Id, row.Entry.OpportunityId));
        Assert.Equal(ProposalEntryOutcome.Expired, rows[0].Entry.Outcome);
        Assert.Equal(ProposalMarkoutState.NoEntry, rows[0].State);
        Assert.Equal(2.747m, rows[1].AfterFeeAndSlippagePerBaseUnit);
        Assert.Equal(ProposalMarkoutState.NoEntry, rows[2].State);
    }

    [Theory]
    [InlineData(Direction.Long, 101, 106, 5)]
    [InlineData(Direction.Short, 100, 109, -9)]
    public void UsesLiquidationSideAndCountsSpreadExactlyOnce(Direction direction, int open, int close, int gross)
    {
        var rows = Run(direction, ProposalEntryKind.Market, null,
            [Q("open", 1, 100, 101), Q("too-early", 2, 200, 201), Q("exit", 3, 106, 109)]);
        Assert.Equal(ProposalMarkoutState.Observed, rows[0].State);
        Assert.Equal("exit", rows[0].ExitQuoteId);
        Assert.Equal((decimal)close, rows[0].ExitSidePrice);
        Assert.Equal((decimal)gross, rows[0].GrossPerBaseUnit);
        Assert.Equal(gross - 1m - 0.01m * (open + close), rows[0].AfterFeeAndSlippagePerBaseUnit);
        Assert.Equal(ProposalMarkoutState.NoEntry, rows[1].State);
        Assert.Null(rows[1].AfterFeeAndSlippagePerBaseUnit);
    }

    [Fact]
    public void StopMarkoutClockStartsWhenFillIsKnownNotWhenTriggered()
    {
        var rows = Run(Direction.Long, ProposalEntryKind.StopMarket, 100m,
            [Q("trigger", 1, 99, 100), Q("fill", 2, 101, 102, 3),
             Q("outdated-at-decision", 4, 200, 201, 5), Q("exit", 5, 106, 107, 6)]);
        Assert.Equal("fill", rows[0].Entry.FillQuoteId);
        Assert.Equal("exit", rows[0].ExitQuoteId);
        Assert.Equal(4m, rows[0].GrossPerBaseUnit);
    }

    [Fact]
    public void DistinguishesNoFillMissingEvidenceAndCensoredExit()
    {
        var path = new[] { Q("fill", 1, 99, 100), Q("expiry-boundary", 6, 110, 111) };
        Assert.Equal(ProposalMarkoutState.ExitCensored, Run(Direction.Long, ProposalEntryKind.Limit, 100m, path)[0].State);
        Assert.Equal(ProposalMarkoutState.NoEntry, Run(Direction.Long, ProposalEntryKind.Limit, 90m, path)[0].State);
        Assert.Equal(ProposalMarkoutState.EntryUnknown, Run(Direction.Long, ProposalEntryKind.Limit, 90m, path, end: 2)[0].State);
        var beforeCoverage = Run(Direction.Long, ProposalEntryKind.Limit, 100m,
            [Q("fill", 1, 99, 100), Q("uncovered", 3, 110, 111)], end: 2)[0];
        Assert.Equal(ProposalMarkoutState.ExitCensored, beforeCoverage.State);
        Assert.Null(beforeCoverage.ExitSidePrice);
    }

    [Fact]
    public void MissingFeeIsNotZeroAndScenarioSpreadCannotBeDoubleCounted()
    {
        var path = new[] { Q("entry", 1, 99, 100), Q("exit", 3, 103, 104) };
        var row = Run(Direction.Long, ProposalEntryKind.Market, null, path, fee: null)[0];
        Assert.Equal(ProposalMarkoutState.CostsUnknown, row.State);
        Assert.Equal(3m, row.GrossPerBaseUnit);
        Assert.Null(row.AfterFeeAndSlippagePerBaseUnit);
        Assert.Throws<ArgumentException>(() => Run(Direction.Long, ProposalEntryKind.Market, null, path,
            spread: EconomicSpreadSource.ScenarioAssumption));
    }
}
