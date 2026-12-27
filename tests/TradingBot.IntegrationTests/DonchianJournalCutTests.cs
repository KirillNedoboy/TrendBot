using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DonchianJournalCutComparesRealRearmAndStructuralBreakOnIdenticalBars(bool reset)
    {
        using var f = await ExperimentalFixture.CreateAsync("1h", 60, true);
        async Task<NativePublicKlineEvaluation> Push(int index, decimal o, decimal h, decimal l, decimal c, decimal v, int delaySec = 2)
        {
            var start = HistoryStart.AddHours(index);
            var k = new BinanceKline(start.ToUnixTimeMilliseconds(), o, h, l, c, v, start.AddHours(1).ToUnixTimeMilliseconds() - 1,
                v * c, 10, 1m, 100m, "0", "1h", true);
            return Assert.IsType<NativePublicKlineEvaluation>((await f.Consumer.ProcessAsync(CreateEnvelope(k, start.AddHours(1).AddSeconds(delaySec)),
                TestContext.Current.CancellationToken)).Evaluation);
        }
        var first = await Push(145, 100m, 101m, 76m, 90m, 30m);
        var early = f.Journal.Read(f.StreamId);
        var firstCut = f.Consumer.ReadDonchianComparison(first, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(8));
        Assert.Equal(Direction.Short, firstCut.Arms[0].Decisions[0].Intent?.Direction);
        await Push(146, 90m, 91m, 78m, 80m, 10m);
        if (reset) await Push(147, 80m, 82m, 77m, 79m, 10m);
        f.Restart();
        var ev = await Push(reset ? 148 : 147, 81m, 82m, 75m, 77m, 35m, delaySec: 17);
        var cut = f.Consumer.ReadDonchianComparison(ev, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(8));
        Assert.Equal($"{ev.TriggerRevision.Identity.EventId}:{ev.TriggerRevision.RevisionHash}", cut.Cut.Id);
        Assert.Equal(ev.LaneA.PriceContext.Cursor.AsOf, cut.Cut.KnownAt);
        Assert.Equal(ev.Input.SetupBars[^1].CloseTime.Value.AddSeconds(17), cut.Cut.KnownAt.Value);
        Assert.Equal(cut.Cut.KnownAt, cut.Arms[2].Decisions[0].Intent?.DecisionTime);
        var mixed = new NativePublicKlineEvaluation(ev.TriggerRevision, ev.IntakeSequence + 1, ev.Input, ev.LaneA,
            ev.HtfCutEventId, ev.HtfCutTime, ev.ReadinessReasons);
        Assert.Throws<ArgumentException>(() => f.Consumer.ReadDonchianComparison(mixed, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(8)));
        var prior = StrategyProposalSignalScanner.DonchianJournalCut(ev, early, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(8));
        Assert.Equal(ProposalNonEntryKind.MissingEvidence, prior.Arms[0].Decisions[0].NonEntry);
        Assert.Equal(Direction.Long, cut.Arms[2].Decisions[0].Intent?.Direction);
        if (reset)
        {
            var journal = f.Journal.Read(f.StreamId);
            var newest = journal.Signals.Single(s => s.Signal.BarInterval.CloseTime == ev.TriggerRevision.EndExclusiveTime);
            var foreign = newest with { Evidence = Assert.Single(early.Signals).Evidence };
            var swapped = journal with { Signals = new([foreign]) };
            var rejected = StrategyProposalSignalScanner.DonchianJournalCut(ev, swapped, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(8));
            Assert.Equal(ProposalNonEntryKind.MissingEvidence, rejected.Arms[0].Decisions[0].NonEntry);
        }
        var quoteAt = new UtcTimestamp(ev.Input.SetupBars[^1].ClosedValueAvailableAt.Value.AddSeconds(3));
        var fills = StrategyProposalEntryReplay.Compare([cut.Cut], cut.Arms,
            [new("test-quote", cut.Cut.Instrument, quoteAt, quoteAt, 1, 76.9m, 77.1m)],
            [new(cut.Cut.Instrument, cut.Cut.KnownAt, new(quoteAt.Value.AddHours(1)))], TestContext.Current.CancellationToken);
        var legacy = Assert.Single(fills, x => x.ArmId == cut.Arms[0].Id);
        Assert.Equal(reset ? ProposalEntryOutcome.ModeledFill : ProposalEntryOutcome.Abstained, legacy.Outcome);
        Assert.Equal(reset ? 76.9m : (decimal?)null, legacy.ModeledFillPrice);
        Assert.Equal(77.1m, Assert.Single(fills, x => x.ArmId == cut.Arms[2].Id).ModeledFillPrice);
    }
}
