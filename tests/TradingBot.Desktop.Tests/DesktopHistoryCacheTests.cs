using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class DesktopHistoryCacheTests
{
    [Fact]
    public void NativeIdentityDeduplicatesAcrossReopenWithoutMixingVenueSymbolOrTimeframe()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "history.sqlite");
            SqliteDesktopHistoryCache cache = new(path);
            DesktopHistoryBar bar = Bar("BINANCE", "BTCUSDT", "30m", 0, 101m);
            cache.Put([bar, bar, bar with { Close = 101.125m }, Bar("OTHER", "BTCUSDT", "30m", 0, 100m),
                Bar("BINANCE", "ETHUSDT", "30m", 0, 99m), Bar("BINANCE", "BTCUSDT", "1h", 0, 102m)], DesktopFixtures.Origin, TestContext.Current.CancellationToken);
            SqliteDesktopHistoryCache reopened = new(path);
            DesktopHistoryBar stored = Assert.Single(reopened.Read("BINANCE", "BTCUSDT", "30m", 0, 3_600_000, DesktopFixtures.Origin, TestContext.Current.CancellationToken));
            Assert.Equal(101.125m, stored.Close);
            Assert.Equal(100m, Assert.Single(reopened.Read("OTHER", "BTCUSDT", "30m", 0, 3_600_000, DesktopFixtures.Origin, TestContext.Current.CancellationToken)).Close);
            Assert.Equal(99m, Assert.Single(reopened.Read("BINANCE", "ETHUSDT", "30m", 0, 3_600_000, DesktopFixtures.Origin, TestContext.Current.CancellationToken)).Close);
            Assert.Equal(102m, Assert.Single(reopened.Read("BINANCE", "BTCUSDT", "1h", 0, 3_600_000, DesktopFixtures.Origin, TestContext.Current.CancellationToken)).Close);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CacheEvictsLeastRecentlyUsedRowsAndKeepsTheNewlyRequestedOlderPage()
    {
        string root = Path.Combine(Path.GetTempPath(), "trendbot-cache-cap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            SqliteDesktopHistoryCache cache = new(Path.Combine(root, "history.sqlite"), maximumRows: 10, maximumStreamRows: 8);
            cache.Put(Enumerable.Range(10, 10).Select(i => Bar("BINANCE", "BTCUSDT", "30m", i, 101m)).ToArray(), DesktopFixtures.Origin, TestContext.Current.CancellationToken);
            cache.Put(Enumerable.Range(0, 5).Select(i => Bar("BINANCE", "BTCUSDT", "30m", i, 99m)).ToArray(), DesktopFixtures.Origin.AddMinutes(1), TestContext.Current.CancellationToken);
            IReadOnlyList<DesktopHistoryBar> kept = cache.Read("BINANCE", "BTCUSDT", "30m", 0, long.MaxValue, DesktopFixtures.Origin.AddMinutes(2), TestContext.Current.CancellationToken);
            Assert.Equal(8, kept.Count);
            Assert.All(Enumerable.Range(0, 5), index => Assert.Contains(kept, b => b.OpenMilliseconds == index * 1_800_000L && b.Close == 99m));
            cache.Put(Enumerable.Range(0, 5).Select(i => Bar("BINANCE", "ETHUSDT", "30m", i, 100m)).ToArray(), DesktopFixtures.Origin.AddMinutes(3), TestContext.Current.CancellationToken);
            Assert.Equal(10, cache.Read("BINANCE", "BTCUSDT", "30m", 0, long.MaxValue, DesktopFixtures.Origin.AddMinutes(4), TestContext.Current.CancellationToken).Count
                + cache.Read("BINANCE", "ETHUSDT", "30m", 0, long.MaxValue, DesktopFixtures.Origin.AddMinutes(4), TestContext.Current.CancellationToken).Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static DesktopHistoryBar Bar(string venue, string symbol, string timeframe, int index, decimal close)
    {
        long interval = timeframe == "30m" ? 1_800_000L : 3_600_000L;
        return new(venue, symbol, timeframe, "cache:" + index, index * interval, (index + 1) * interval,
            100m, 103m, 97m, close, 10m, 1000m, DesktopFixtures.Origin);
    }
}
