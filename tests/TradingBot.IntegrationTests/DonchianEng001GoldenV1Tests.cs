using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DonchianEng001GoldenV1ReconstructsExactAlertsAcrossInteriorBoundary(bool strictlyInside)
    {
        using ExperimentalFixture uninterrupted = await ExperimentalFixture.CreateAsync("1h", 60, true);
        using ExperimentalFixture split = await ExperimentalFixture.CreateAsync("1h", 60, true);

        await Seed(uninterrupted);
        await Seed(split);
        var oldSignal = Assert.Single(split.Journal.Read(split.StreamId).Signals);
        split.Restart();

        await Trigger(uninterrupted);
        await Trigger(split);
        var actual = split.Journal.Read(split.StreamId);
        var expected = uninterrupted.Journal.Read(uninterrupted.StreamId);
        var alerts = AlertKeys(split);
        Assert.Equal(AlertKeys(uninterrupted), alerts);
        Assert.Equal(expected.Signals.Select(s => s.Signal.Identity.SignalId),
            actual.Signals.Select(s => s.Signal.Identity.SignalId));
        Assert.Equal(strictlyInside ? 2 : 1, alerts.Length);

        if (strictlyInside)
        {
            var rearmed = Assert.Single(actual.Signals, s => s.Signal.Identity.SignalId != oldSignal.Signal.Identity.SignalId);
            Assert.Contains("donchian-after-exit-v1", rearmed.Evidence.QualityReasons);
        }
        else
        {
            Assert.Contains(actual.Diagnostics, d => d.ReasonCodes.Contains("active-episode-prevents-rearm"));
        }

        split.Restart();
        await Trigger(split); // Exact duplicate canonical bar.
        Assert.Equal(alerts, AlertKeys(split));

        async Task Seed(ExperimentalFixture f)
        {
            await f.AcceptAsync(145, 100m, 101m, 76m, 90m, 30m);
            await f.AcceptAsync(146, 90m, 91m, 78m, 80m, 10m);
            // Sole candidate interior hour after exit; high 102 meets, not clears, the strict upper-side rule.
            await f.AcceptAsync(147, 80m, strictlyInside ? 82m : 102m, 77m, 79m, 10m);
        }

        static Task Trigger(ExperimentalFixture f) => f.AcceptAsync(148, 81m, 82m, 75m, 77m, 35m);

        static (string OutboxId, string SignalRecordHash, string PayloadHash)[] AlertKeys(ExperimentalFixture f) =>
            f.Journal.Read(f.StreamId).Outbox.Where(e => e.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated)
                .Select(e => (e.OutboxId, e.SignalRecordHash, e.PayloadHash)).ToArray();
    }
}
