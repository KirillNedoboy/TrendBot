using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilledExitPeersPersistThroughRealConsumerAndKeepLegacyOpportunity(bool shortSide)
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, shortSide, filledTick: _ => 0.01m);
        await fixture.AcceptAsync(145, 100m, shortSide ? 101m : 104m, shortSide ? 79m : 98m,
            shortSide ? 90m : 101m, 30m);
        var before = fixture.Journal.Read(fixture.StreamId);
        Assert.Single(before.Signals);
        var initial = before.ScenarioSnapshot!.ExitScenarioStates;
        Assert.Equal(5, initial.Count(s => s.Data.PolicyVersion != FilledSignalExitModels.Version));
        var newModels = initial.Where(s => s.Data.PolicyVersion == FilledSignalExitModels.Version).ToArray();
        Assert.Equal(5, newModels.Length);
        Assert.All(newModels, x => { Assert.Null(x.Data.Entry); Assert.Null(x.Data.Target); });
        fixture.Restart();
        decimal entry = shortSide ? 91m : 102m;
        await fixture.AcceptAsync(146, entry, shortSide ? entry : 105m, shortSide ? 88m : entry,
            shortSide ? 89m : 104m, 10m);
        var observed = fixture.Journal.Read(fixture.StreamId);
        var all = observed.ScenarioSnapshot!.ExitScenarioStates;
        Assert.Single(observed.Signals);
        Assert.All(all, x => Assert.Equal(entry, x.Data.Entry));
        var fixedOne = Assert.Single(all, x => x.Data.PolicyKey == "fixed-tp-1pct").Data;
        Assert.Equal(SignalExitScenarioState.Closed, fixedOne.State);
        Assert.Equal(entry * (shortSide ? 0.99m : 1.01m), fixedOne.ExitPrice);
        Assert.Equal(fixedOne.ExitPrice, fixedOne.Target);
        Assert.NotNull(fixedOne.ExitedAt);
        Assert.True(fixedOne.NetBasePercent < fixedOne.GrossPriceReturnPercent);
        Assert.Equal("Live", fixedOne.FilledExitOrigin);
        Assert.NotNull(fixedOne.ReachedPercent);
        Assert.Contains(1, fixedOne.ReachedPercent);
        var time = Assert.Single(all, x => x.Data.PolicyKey == "time-exit-48h").Data;
        Assert.Equal(SignalExitScenarioState.Active, time.State);
        Assert.Null(time.ExitPrice);
        Assert.Null(time.NetBasePercent);
        Assert.NotNull(time.MarkPrice);
        var saved = CoreJsonSerializer.Serialize(observed.ScenarioSnapshot);
        fixture.Restart();
        Assert.Equal(saved, CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot!));
    }

    [Fact]
    public async Task FilledExitPeersRejectGapThroughInitialStopWithoutReportingFill()
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, false, filledTick: _ => 0.01m);
        await fixture.AcceptAsync(145, 100m, 104m, 98m, 101m, 30m);
        await fixture.AcceptAsync(146, 97m, 99m, 96m, 97m, 10m);
        var all = fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot!.ExitScenarioStates;
        var rejected = all.Where(x => x.Data.PolicyVersion == FilledSignalExitModels.Version).ToArray();
        Assert.Equal(5, rejected.Length);
        Assert.All(rejected, x =>
        {
            Assert.Equal(SignalExitScenarioState.Rejected, x.Data.State);
            Assert.Null(x.Data.Entry); Assert.Null(x.Data.EnteredAt);
            Assert.Null(x.Data.ExitPrice); Assert.Null(x.Data.GrossPriceReturnPercent);
        });
    }

    [Fact]
    public async Task FilledExitPeersOnRecoveryKeepSignalOriginButTagReconstructedOutcome()
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, false, filledTick: _ => 0.01m);
        await fixture.AcceptAsync(145, 100m, 104m, 98m, 101m, 30m);
        fixture.PersistUnprocessed(146, 102m, 105m, 101m, 104m, 10m);
        fixture.Restart();
        var recovered = fixture.Journal.Read(fixture.StreamId);
        Assert.Single(recovered.Signals);
        var one = Assert.Single(recovered.ScenarioSnapshot!.ExitScenarioStates, x => x.Data.PolicyKey == "fixed-tp-1pct").Data;
        Assert.Equal("Live", one.FilledExitOrigin);
        Assert.True(one.FilledExitRecoveryObserved);
        Assert.Equal(SignalExitScenarioState.Closed, one.State);
        var bytes = CoreJsonSerializer.Serialize(recovered.ScenarioSnapshot);
        fixture.Restart();
        Assert.Equal(bytes, CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot!));
    }

    [Fact]
    public async Task MissingVenueGridCannotFabricateTargetOrOverrideTimeModel()
    {
        using var fixture = await ExperimentalFixture.CreateAsync("1h", 60, false, filledTick: _ => null);
        await fixture.AcceptAsync(145, 100m, 104m, 98m, 101m, 30m);
        await fixture.AcceptAsync(146, 102m, 104m, 101m, 103m, 10m);
        var states = fixture.Journal.Read(fixture.StreamId).ScenarioSnapshot!.ExitScenarioStates;
        var unknown = states.Where(x => x.Data.PolicyKey.StartsWith("fixed-tp-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, unknown.Length);
        Assert.All(unknown, x =>
        {
            Assert.Equal(SignalExitScenarioState.Unknown, x.Data.State);
            Assert.Equal("instrument-tick-unavailable", x.Data.TerminalReason);
            Assert.Null(x.Data.Target);
            Assert.Null(x.Data.ExitPrice);
            Assert.Null(x.Data.NetBasePercent);
        });
        Assert.Equal(SignalExitScenarioState.Active, Assert.Single(states, x => x.Data.PolicyKey == "time-exit-48h").Data.State);
    }
}
