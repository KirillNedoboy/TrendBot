using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class StrategyProposalEntryReplayTests
{
    private static readonly InstrumentId Instrument = new("BTC-USDT-SWAP");

    [Fact]
    public void SharedCohortSeparatesMarketLimitStopAndCash()
    {
        var evidence = new[] { Quote("first", 1, 99, 101), Quote("trigger", 2, 103, 105),
            Quote("stop-fill", 3, 108, 110), Quote("limit-fill", 4, 97, 98) };
        var arms = new[] { Arm("stop", ProposalEntryKind.StopMarket, 104), Arm("market", ProposalEntryKind.Market),
            Arm("limit", ProposalEntryKind.Limit, 100) };
        var result = Compare(arms, evidence);
        Assert.Equal(result, Compare(arms.Reverse().ToArray(), evidence.Reverse().ToArray()));
        Assert.Collection(result,
            row => Assert.Equal(new("limit", "common", ProposalEntryOutcome.ModeledFill, "limit-fill", 98m), row),
            row => Assert.Equal(new("market", "common", ProposalEntryOutcome.ModeledFill, "first", 101m), row),
            row => Assert.Equal(new("stop", "common", ProposalEntryOutcome.ModeledFill, "stop-fill", 110m, Time(2)), row),
            row => Assert.Equal(new(StrategyProposalComparison.CashArmId, "common", ProposalEntryOutcome.Abstained,
                Reason: "cash-benchmark"), row));
    }

    [Fact]
    public void ShortPolicyUsesBidForBothTriggerAndExecution()
    {
        var result = Compare([Arm("short", ProposalEntryKind.StopMarket, 96m, Direction.Short)],
            [Quote("ask-not-trigger", 1, 97, 98), Quote("trigger", 2, 95, 97), Quote("fill", 3, 92, 96)]);
        Assert.Equal(new("short", "common", ProposalEntryOutcome.ModeledFill, "fill", 92m, Time(2)), result[0]);
    }

    [Fact]
    public void LateQuoteCannotTravelBackBeforeAdmissionOrTtl()
    {
        var arms = new[] { Arm("limit", ProposalEntryKind.Limit, 100m) };
        var result = Compare(arms, [Quote("pre-admission", 0, 97, 98, available: 2),
            Quote("arrived-at-expiry", 4, 97, 98, available: 5)]);
        Assert.Equal(ProposalEntryOutcome.Expired, result[0].Outcome);
        Assert.Null(result[0].ModeledFillPrice);
    }

    [Fact]
    public void RevocationAtQuoteTimeWinsAndTruncatesRequiredCoverage()
    {
        var result = Compare([Arm("revoked", ProposalEntryKind.Market, revocation: Time(2))],
            [Quote("cannot-fill", 2, 101, 102)], complete: 2);
        Assert.Equal(ProposalEntryOutcome.Revoked, result[0].Outcome);
        Assert.Null(result[0].ModeledFillPrice);
    }

    [Fact]
    public void MissingCoverageIsNotAbstentionAndTruncationIsNotExpiry()
    {
        var arms = new[] { Arm("limit", ProposalEntryKind.Limit, 100m) };
        Assert.Equal(ProposalEntryOutcome.RightCensored, Compare(arms, [], complete: 4)[0].Outcome);
        Assert.Equal(ProposalEntryOutcome.Unavailable, Compare(arms, [], complete: null)[0].Outcome);
        Assert.Equal(ProposalEntryOutcome.Expired, Compare(arms, [], complete: 5)[0].Outcome);
        var missing = Compare([new("missing", [new("common", null, ProposalNonEntryKind.MissingEvidence, "missing proposal input")])], []);
        Assert.Equal(ProposalEntryOutcome.Unavailable, missing[0].Outcome);
        Assert.Equal("missing proposal input", missing[0].Reason);
        Assert.Throws<ArgumentException>(() => Compare([new("invalid", [new("common", null)])], []));
    }

    [Fact]
    public void StopCanTriggerWithoutFillWhenExecutionLatencyMeetsExpiry()
    {
        var result = Compare([Arm("stop", ProposalEntryKind.StopMarket, 100m)],
            [Quote("trigger", 4, 100, 101), Quote("expiry", 5, 100, 101)]);
        Assert.Equal(new("stop", "common", ProposalEntryOutcome.Expired, TriggerKnownAt: Time(4)), result[0]);
    }

    [Fact]
    public void DelayedStopTriggerUsesAvailabilityForClockNotExchangeTime()
    {
        var result = Compare([Arm("stop", ProposalEntryKind.StopMarket, 100m)],
            [Quote("trigger", 1, 100, 101, available: 2), Quote("early", 2, 103, 104, available: 3),
                Quote("fill", 3, 105, 107, available: 4)]);
        Assert.Equal(new("stop", "common", ProposalEntryOutcome.ModeledFill, "fill", 107m, Time(2)), result[0]);
    }

    [Fact]
    public void RejectsAmbiguousTieAndRegressingExchangeTime()
    {
        var arms = new[] { Arm("market", ProposalEntryKind.Market) };
        Assert.Throws<ArgumentException>(() => Compare(arms, [Quote("one", 1, 100, 101), Quote("same-sequence", 1, 100, 102)]));
        Assert.Throws<ArgumentException>(() => Compare(arms,
            [Quote("newer", 2, 100, 101), Quote("delayed-old", 1, 99, 100, available: 3)]));
        var ordered = Compare(arms, [Quote("second", 1, 100, 102, sequence: 2), Quote("first", 1, 99, 101, sequence: 1)]);
        Assert.Equal("first", ordered[0].FillQuoteId);
    }

    [Fact]
    public void InterleavedDifferentInstrumentsDoNotCrossFill()
    {
        InstrumentId eth = new("ETH-USDT-SWAP");
        ProposalEntryIntent intent = Assert.Single(Arm("source", ProposalEntryKind.Limit, 100m).Decisions).Intent!;
        var result = StrategyProposalEntryReplay.Compare(
            [new("eth", eth, Time(0)), new("common", Instrument, Time(0))],
            [new("limit", [new("eth", intent), new("common", intent)])],
            [Quote("eth-too-expensive", 2, 100, 101) with { Instrument = eth }, Quote("btc-fills", 1, 98, 99)],
            [new(eth, Time(0), Time(5)), new(Instrument, Time(0), Time(5))], TestContext.Current.CancellationToken);
        Assert.Equal(new("limit", "common", ProposalEntryOutcome.ModeledFill, "btc-fills", 99m), result[0]);
        Assert.Equal(new("limit", "eth", ProposalEntryOutcome.Expired), result[1]);
    }

    private static ProposalEntryArm Arm(string id, ProposalEntryKind kind, decimal? level = null,
        Direction direction = Direction.Long, UtcTimestamp? revocation = null) =>
        new(id, [new("common", new(direction, kind, Time(0), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(5), level, kind == ProposalEntryKind.StopMarket ? TimeSpan.FromSeconds(1) : default, revocation))]);

    private static IReadOnlyList<ProposalEntryResult> Compare(IReadOnlyList<ProposalEntryArm> arms,
        IReadOnlyList<ProposalEntryQuote> quotes, int? complete = 6) =>
        StrategyProposalEntryReplay.Compare([new("common", Instrument, Time(0))], arms, quotes,
            [new(Instrument, Time(0), complete is null ? null : Time(complete.Value))], TestContext.Current.CancellationToken);

    private static UtcTimestamp Time(int seconds) =>
        new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(seconds));

    private static ProposalEntryQuote Quote(string id, int time, decimal bid, decimal ask, int? available = null, long sequence = 1) =>
        new(id, Instrument, Time(time), Time(available ?? time), sequence, bid, ask);
}
