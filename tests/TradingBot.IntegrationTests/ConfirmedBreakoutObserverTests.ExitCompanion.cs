using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class ConfirmedBreakoutObserverTests
{
    [Fact]
    public async Task FourHourObserverPublishesFilledOnlyCompanionAndRestartsWithoutDuplicateModels()
    {
        const int n = 365 * 4;
        const string sym = "ETHUSDT";
        using var db = Prepare();
        for (int i = 0; i < n; i++) AddProvenanceHour(db, sym, i, true);
        var first = await ObserveAndRead(n);
        Assert.Equal(2, first.Signals.Count);
        Assert.Empty(first.ExitAlternatives);
        var px = first.Signals[0].Limit;
        Assert.All(first.Signals, s => Assert.Equal(px, s.Limit));
        AddProvenanceHour(db, sym, n, true, overridePrices: (px + .1m, px + .16m, px - .01m, px + .05m));
        var next = await ObserveAndRead(n + 1);
        Assert.Equal(10, next.ExitAlternatives.Count);
        Assert.All(next.ExitAlternatives, x =>
        {
            Assert.Equal("History", x.Origin);
            Assert.Equal("Active", x.Status);
            Assert.Equal(px, x.Entry);
            Assert.Equal(First.AddHours(n + 1), x.EnteredAt);
            Assert.Null(x.NetPercent);
        });
        var repeat = await ObserveAndRead(n + 1);
        Assert.Equal(JsonSerializer.Serialize(next.ExitAlternatives), JsonSerializer.Serialize(repeat.ExitAlternatives));

        async Task<FourHourSeries> ObserveAndRead(int hours)
        {
            var err = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            var now = First.AddHours(hours).AddSeconds(5);
            // Four other symbol partitions deliberately have no fixture.
            int result = await ConfirmedBreakoutObserver.RunDesktopAsync(["signal-only", "desktop-four-hour", "--observer", "once"],
                TextWriter.Null, err, _root.FullName, new Clock(now), TestContext.Current.CancellationToken);
            Assert.Equal(1, result);
            Assert.Equal(string.Empty, err.ToString());
            string dir = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.DesktopDirectory);
            var json = File.ReadAllBytes(Path.Combine(dir, "journal.json"));
            var primary = JsonSerializer.Deserialize<FourHourBook>(json, LedgerJson)!;
            var companion = JsonSerializer.Deserialize<FourHourExitCompanion>(
                File.ReadAllBytes(Path.Combine(dir, FourHourExitCompanion.FileName)), LedgerJson)!;
            var hydrated = companion.Bind(primary, Convert.ToHexString(SHA256.HashData(json)));
            return Assert.Single(hydrated.Streams, s => s.Symbol == sym);
        }
    }
}
