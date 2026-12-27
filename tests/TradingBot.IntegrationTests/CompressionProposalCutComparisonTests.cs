using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData("confirmed")]
    [InlineData("unknown")]
    public async Task CompressionComparisonUsesCommittedDecisionAndExactNativeRevision(string laneMode)
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, false,
            composite: true, laneMode: laneMode, compressionSeed: true);
        var empty = fixture.Journal.Read(fixture.StreamId);
        var open = HistoryStart.AddHours(145);
        var bar = CreateKline(open, "1h", true, low: 99.9m, openOverride: 100m, highOverride: 106m, closeOverride: 105m);
        var update = await fixture.Consumer.ProcessAsync(CreateEnvelope(bar, open.AddHours(1).AddSeconds(2)),
            TestContext.Current.CancellationToken);
        var cut = Assert.IsType<NativePublicKlineEvaluation>(update.Evaluation);
        var journal = fixture.Journal.Read(fixture.StreamId);
        var opportunity = new ProposalOpportunity(cut.TriggerRevision.Identity.EventId + ":" + cut.TriggerRevision.RevisionHash, cut.Input.InstrumentId, cut.LaneA.PriceContext.Cursor.AsOf);
        var policy = new FixtureMultiLaneSource(laneMode).Policy;
        var latency = TimeSpan.FromMilliseconds(75);
        var ttl = TimeSpan.FromSeconds(37);
        var bound = StrategyProposalSignalScanner.BindCompressionCut(opportunity, cut, journal, policy, latency, ttl);
        Assert.Equal(cut.TriggerRevision.RevisionHash, bound.TriggerRevision);
        Assert.Equal(cut.HtfCutEventId, bound.NativeHigherEventId);
        Assert.Equal(4, bound.Arms.Count);
        // Native supplied 4H prices trend up, but aggregating the actual hourly prefix yields
        // an opposed regime. This is a genuine observer veto, not missing input or a modeled fill.
        Assert.All(bound.Arms.Skip(1), arm =>
        {
            var decision = Assert.Single(arm.Decisions);
            Assert.Equal(ProposalNonEntryKind.PolicyAbstention, decision.NonEntry);
            Assert.Equal("breakout-htf-treatment", decision.Reason);
        });
        var original = Assert.Single(bound.Arms[0].Decisions);
        Assert.NotNull(bound.ControlLanes);
        if (laneMode == "confirmed")
        {
            var emitted = Assert.Single(journal.Signals);
            Assert.NotNull(original.Intent);
            Assert.Equal(Direction.Long, original.Intent.Direction);
            Assert.Equal(emitted.Signal.DecisionAt, original.Intent.DecisionTime);
            Assert.Equal(latency, original.Intent.EntryLatency);
            Assert.Equal(ttl, original.Intent.TimeToLive);
            Assert.True(bound.ControlLanes.IsAllowed);
            var quoteTime = new UtcTimestamp(emitted.Signal.DecisionAt.Value + latency + TimeSpan.FromMilliseconds(1));
            var fills = StrategyProposalEntryReplay.Compare([opportunity], bound.Arms,
                [new("q-after-latency", opportunity.Instrument, quoteTime, quoteTime, 1, 105m, 105.2m)],
                [new(opportunity.Instrument, opportunity.KnownAt, new UtcTimestamp(quoteTime.Value.AddMinutes(1)))], TestContext.Current.CancellationToken);
            var proxy = Assert.Single(fills, fill => fill.ArmId == "compression-original");
            Assert.Equal(ProposalEntryOutcome.ModeledFill, proxy.Outcome);
            Assert.Equal(105.2m, proxy.ModeledFillPrice);
        }
        else
        {
            Assert.Equal(ProposalNonEntryKind.MissingEvidence, original.NonEntry);
            Assert.False(bound.ControlLanes.IsAllowed);
            Assert.Null(original.Intent);
        }
        var otherPolicy = new SignalMultiLanePolicy(policy.AlgorithmVersion, policy.OpenInterestPollInterval,
            policy.MaximumOpenInterestAge + TimeSpan.FromSeconds(1), policy.MaximumMarkPriceAge, policy.Microstructure);
        var incompatible = StrategyProposalSignalScanner.BindCompressionCut(opportunity, cut, journal, otherPolicy, latency, ttl);
        Assert.Equal(ProposalNonEntryKind.MissingEvidence, Assert.Single(incompatible.Arms[0].Decisions).NonEntry);
        var withoutProof = StrategyProposalSignalScanner.BindCompressionCut(opportunity, cut, empty, policy, latency, ttl);
        Assert.Equal(ProposalNonEntryKind.MissingEvidence, Assert.Single(withoutProof.Arms[0].Decisions).NonEntry);
        Assert.Throws<ArgumentException>(() => StrategyProposalSignalScanner.BindCompressionCut(
            opportunity with { KnownAt = new UtcTimestamp(opportunity.KnownAt.Value.AddSeconds(-1)) },
            cut, journal, policy, latency, ttl));
        Assert.Throws<ArgumentException>(() => StrategyProposalSignalScanner.BindCompressionCut(
            opportunity with { Id = "different-opportunity" }, cut, journal, policy, latency, ttl));
        Assert.All(bound.Arms.Skip(1), arm => Assert.Equal(opportunity.Id, Assert.Single(arm.Decisions).OpportunityId));
    }
}
