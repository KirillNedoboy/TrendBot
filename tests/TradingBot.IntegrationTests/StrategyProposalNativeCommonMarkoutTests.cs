using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Fact]
    public async Task StrategyProposalNativeControlsShareOneFixedCutAndOneMarkout()
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, false,
            composite: true, laneMode: "confirmed", compressionSeed: true);
        var open = HistoryStart.AddHours(145);
        var bar = CreateKline(open, "1h", true, low: 99.9m, openOverride: 100m,
            highOverride: 106m, closeOverride: 105m);
        var update = await fixture.Consumer.ProcessAsync(CreateEnvelope(bar, open.AddHours(1).AddSeconds(2)),
            TestContext.Current.CancellationToken);
        var native = Assert.IsType<NativePublicKlineEvaluation>(update.Evaluation);
        var journal = fixture.Journal.Read(fixture.StreamId);
        var latency = TimeSpan.FromMilliseconds(75);
        var ttl = TimeSpan.FromSeconds(30);
        var (cut, donchian) = fixture.Consumer.ReadDonchianComparison(native, latency, ttl);
        var compression = StrategyProposalSignalScanner.BindCompressionCut(cut, native, journal,
            new FixtureMultiLaneSource("confirmed").Policy, latency, ttl);
        var entryAt = new UtcTimestamp(cut.KnownAt.Value.AddSeconds(1));
        var exitAt = new UtcTimestamp(entryAt.Value.AddSeconds(2));
        var markouts = StrategyProposalQuoteMarkout.Compare([cut], [.. donchian, .. compression.Arms],
            [new("entry", cut.Instrument, entryAt, entryAt, 1, 105m, 105.2m),
                new("exit", cut.Instrument, exitAt, exitAt, 2, 106m, 106.2m)],
            [new(cut.Instrument, cut.KnownAt, new(cut.KnownAt.Value.AddMinutes(1)))],
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1),
            new("synthetic-common-native-cut", EconomicSpreadSource.ObservedBook, null, 0m, null, 0m),
            TestContext.Current.CancellationToken);

        Assert.Equal(8, markouts.Count);
        Assert.All(markouts, row => Assert.Equal(cut.Id, row.Entry.OpportunityId));
        Assert.Contains(markouts, row => row.Entry.ArmId == "Donchian/control/1H");
        var observed = Assert.Single(markouts, row => row.Entry.ArmId == "compression-original");
        Assert.Equal(ProposalMarkoutState.Observed, observed.State);
        Assert.Equal(105.2m, observed.Entry.ModeledFillPrice);
        Assert.Equal("exit", observed.ExitQuoteId);
        Assert.Equal(0.8m, observed.AfterFeeAndSlippagePerBaseUnit);
        var cash = Assert.Single(markouts, row => row.Entry.ArmId == StrategyProposalComparison.CashArmId);
        Assert.Equal(ProposalEntryOutcome.Abstained, cash.Entry.Outcome);
    }
}
