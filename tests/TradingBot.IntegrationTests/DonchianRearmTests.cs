using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task DonchianRearmRequiresInsideBarWhenNewAnchorIsPreviousTrigger(bool reset, int expected)
    {
        using ExperimentalFixture f = await ExperimentalFixture.CreateAsync("1h", 60, true);
        await f.AcceptAsync(145, 100m, 101m, 76m, 90m, 30m);
        await f.AcceptAsync(146, 90m, 91m, 78m, 80m, 10m);
        if (reset)
            await f.AcceptAsync(147, 80m, 82m, 77m, 79m, 10m);
        f.Restart();
        await f.AcceptAsync(reset ? 148 : 147, 81m, 82m, 75m, 77m, 35m);
        var snapshot = f.Journal.Read(f.StreamId);
        Assert.Equal(expected, snapshot.Signals.Count);
        if (!reset)
            Assert.Contains(snapshot.Diagnostics, d => d.ReasonCodes.Contains("active-episode-prevents-rearm"));
        else
            Assert.Contains("donchian-after-exit-v1", snapshot.Signals[^1].Evidence.QualityReasons);
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    public async Task DonchianRearmRequiresPriorExitOrResetAndNewAnchor(bool noTarget, bool reset, int expected)
    {
        using ExperimentalFixture f = await ExperimentalFixture.CreateAsync("1h", 60, true);
        await f.AcceptAsync(145, 100m, 101m, 78m, noTarget ? 79m : 90m, 30m);
        await f.AcceptAsync(146, 90m, 91m, 78m, 80m, 10m);
        await f.AcceptAsync(147, 80m, 82m, 76m, 79m, 10m);
        if (reset)
            await f.AcceptAsync(148, 79m, 82m, 77m, 80m, 10m);
        int i = reset ? 149 : 148;
        f.Restart();
        await f.AcceptAsync(i, 81m, 82m, 75m, 77m, 35m);
        var snapshot = f.Journal.Read(f.StreamId);
        Assert.Equal(expected, snapshot.Signals.Count);
        if (expected == 1)
            Assert.Contains(snapshot.Diagnostics, d => d.ReasonCodes.Contains("active-episode-prevents-rearm"));
        if (expected == 2)
            Assert.Contains(noTarget ? "donchian-continuation-v1" : "donchian-after-exit-v1",
                snapshot.Signals[^1].Evidence.QualityReasons);
        f.Restart();
        await f.AcceptAsync(i, 81m, 82m, 75m, 77m, 35m);
        Assert.Equal(expected, f.Journal.Read(f.StreamId).Outbox.Count(
            e => e.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated));
    }
}
