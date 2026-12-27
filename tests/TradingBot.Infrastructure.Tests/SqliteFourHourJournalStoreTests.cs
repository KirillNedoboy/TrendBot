using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed class SqliteFourHourJournalStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("trendbot-4h-sqlite-");
    private static readonly DateTimeOffset Close = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RoundTripsAndUpdatesSingleSymbolIncrementallyWithoutLosingOtherSymbols()
    {
        string dbPath = Path.Combine(_root.FullName, SqliteFourHourJournalStore.FileName);
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 100m, 105m, 99m, 103m, 50m);
        FourHourSeries btc = new("BTCUSDT", "ready", null, Close, "watch", "watch", [candle], [])
        { LastSequence = 10, PrefixHash = new string('A', 64) };
        FourHourSeries eth = new("ETHUSDT", "ready", null, Close, "watch", "watch", [candle], [])
        { LastSequence = 10, PrefixHash = new string('B', 64) };
        FourHourBook book1 = new(1, Close, "running", "okx", "none", [btc, eth]);
        string sha1 = new('1', 64);

        UnifiedVariantTrade btcTrade = new(new('C', 64), "BTCUSDT", "Donchian", "accepted-close-breakout",
            "1h", "Long", "Market", "trailing21", "History", "Closed",
            Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-3),
            100m, 95m, 97m, null, Close.AddHours(-3), Close.AddHours(-1), 102m,
            2m, 1.8m, 0.36m, -0.5m, 2.5m, 2m, "stop", [new(Close.AddHours(-4), 95m)], []);
        UnifiedVariantTrade ethTrade = btcTrade with { SignalId = new('D', 64), Symbol = "ETHUSDT" };
        UnifiedVariantBook variants1 = UnifiedVariantBook.Create(sha1, Close, [btcTrade, ethTrade]);
        FourHourExitCompanion companion1 = FourHourExitCompanion.Create(sha1, []);

        using (var writer = SqliteFourHourJournalStore.OpenWriter(dbPath))
        {
            Assert.Null(writer.ReadMetaHashes());
            Assert.Null(writer.ReadSnapshot());
            writer.SaveIncremental(book1, sha1, new HashSet<string>(StringComparer.Ordinal), companion1, variants1);
        }

        // Update only ETHUSDT while passing empty BTC change set; BTC row must remain intact.
        FourHourSeries eth2 = eth with { LastSequence = 11 };
        FourHourBook book2 = book1 with { UpdatedUtc = Close.AddHours(1), Streams = [btc, eth2] };
        string sha2 = new('2', 64);
        UnifiedVariantTrade ethTrade2 = ethTrade with { ExitPrice = 104m };
        UnifiedVariantBook variants2 = UnifiedVariantBook.Create(sha2, Close.AddHours(1), [btcTrade, ethTrade2]);
        FourHourExitCompanion companion2 = FourHourExitCompanion.Create(sha2, []);

        using (var writer = SqliteFourHourJournalStore.OpenWriter(dbPath))
        {
            writer.SaveIncremental(book2, sha2, new HashSet<string>(StringComparer.Ordinal) { "ETHUSDT" }, companion2, variants2);
        }

        using var reader = SqliteFourHourJournalStore.OpenReadOnly(dbPath);
        var meta = reader.ReadMetaHashes();
        Assert.NotNull(meta);
        Assert.Equal(sha2, meta.Value.JournalSha256);
        Assert.Equal(variants2.TradesSha256, meta.Value.VariantTradesSha256);

        var snap = reader.ReadSnapshot();
        Assert.NotNull(snap);
        Assert.Equal(2, snap.Book.Streams.Count);
        Assert.Equal(10, snap.Book.Streams.Single(s => s.Symbol == "BTCUSDT").LastSequence);
        Assert.Equal(11, snap.Book.Streams.Single(s => s.Symbol == "ETHUSDT").LastSequence);
        Assert.NotNull(snap.Variants);
        Assert.Equal(2, snap.Variants.Trades.Count);
        Assert.Equal(102m, snap.Variants.Trades.Single(t => t.Symbol == "BTCUSDT").ExitPrice);
        Assert.Equal(104m, snap.Variants.Trades.Single(t => t.Symbol == "ETHUSDT").ExitPrice);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
