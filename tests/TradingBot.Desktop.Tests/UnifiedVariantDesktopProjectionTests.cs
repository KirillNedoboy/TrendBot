using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class UnifiedVariantDesktopProjectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("desktop-unified-20-");
    private static readonly DateTimeOffset Close = DesktopFixtures.Origin;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string BookDirectory => Path.Combine(DesktopPaths.Workspace(_root.FullName, DesktopScope.Local),
        "artifacts", "trendbot-four-hour-local");

    public UnifiedVariantDesktopProjectionTests()
    {
        string stateDir = DesktopPaths.StateDirectory(_root.FullName, DesktopScope.Local);
        Directory.CreateDirectory(stateDir);
        using var store = SqliteSignalJournalStore.Open(Path.Combine(stateDir, "signal-journal.sqlite"));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Close.AddSeconds(5);
    }

    [Fact]
    public async Task ReaderValidatesTwentyStreamsAndUnifiedVariantBookAndProjectsTradesAndStats()
    {
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 0.10m, 0.11m, 0.095m, 0.105m, 1000m);
        var streams = FourHourUniverse.AllSymbols.Select(symbol =>
            new FourHourSeries(symbol, "ready", null, Close, "watch", "watch", [candle], [])
            { LastSequence = 4, PrefixHash = new string('A', 64) }).ToArray();
        var book = new FourHourBook(1, Close, "running", "okx", "none", streams);
        byte[] bookBytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        string bookSha = Convert.ToHexString(SHA256.HashData(bookBytes));

        string signalId = new('B', 64);
        var alt = new FourHourExitAlternative(signalId, "fixed-tp-1pct", "Closed", "History",
            0.10m, 0.095m, 0.101m, Close.AddHours(-3), Close.AddHours(-1), 0.1009m, null, null, null,
            1.0m, 0.8m, 0.16m, 1.2m, -0.2m, 2m, "fixed-target-intrabar", [1], [])
        {
            AvailableAt = Close,
            ExitReference = 0.101m
        };
        var trade = new UnifiedVariantTrade(signalId, "DOGEUSDT", "Donchian", "accepted-close-breakout",
            "1h", "Long", "Market", "trailing21", "History", "Closed",
            Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-3),
            0.10m, 0.095m, 0.098m, null,
            Close.AddHours(-3), Close.AddHours(-1), 0.104m,
            4.0m, 3.8m, 0.76m, -0.3m, 4.5m, 2m, "intrabar-stop",
            [new(Close.AddHours(-4), 0.095m), new(Close.AddHours(-2), 0.098m)], [alt]);
        var variantBook = UnifiedVariantBook.Create(bookSha, Close, [trade]);

        Directory.CreateDirectory(BookDirectory);
        File.WriteAllBytes(Path.Combine(BookDirectory, "journal.json"), bookBytes);
        File.WriteAllBytes(Path.Combine(BookDirectory, UnifiedVariantBook.FileName),
            JsonSerializer.SerializeToUtf8Bytes(variantBook, Json));
        var heartbeat = new FourHourHeartbeat(1, 1, Close, "running", "none", bookSha, null);
        File.WriteAllBytes(Path.Combine(BookDirectory, "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(heartbeat, Json));

        using var reader = new DesktopJournalReader(_root.FullName, new Clock());
        DesktopJournalState state = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);

        Assert.Null(state.FourHourError);
        Assert.Equal(20, state.FourHour!.Streams.Count);
        Assert.NotNull(state.VariantModels);
        Assert.Single(state.VariantModels.Trades);

        var trades = ModelTradeProjection.Read(state, Close.AddSeconds(5));
        Assert.Equal(2, trades.Count);
        Assert.Contains(trades, static r => !r.IsAlternative && r.Symbol == "DOGEUSDT" && r.Variant == "accepted-close-breakout");
        Assert.Contains(trades, static r => r.IsAlternative && r.Symbol == "DOGEUSDT" && r.Source == "OKX · unified model companion");

        var statsObs = ExitModelJournalProjection.Read(state, Close.AddSeconds(5));
        Assert.Equal(2, statsObs.Count);
        Assert.All(statsObs, static o => Assert.Equal("Donchian · accepted-close-breakout", o.FamilyVariant));
    }

    [Fact]
    public void ValidationRejectsNonApprovedFourAndNineteenStreamBooks()
    {
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 100m, 110m, 95m, 105m, 70m);
        FourHourSeries[] Make(IEnumerable<string> symbols) => symbols.Select(s =>
            new FourHourSeries(s, "ready", null, Close, "watch", "watch", [candle], [])
            { LastSequence = 1, PrefixHash = new string('A', 64) }).ToArray();

        Assert.Throws<InvalidDataException>(() =>
            FourHourBookValidation.Validate(new(1, Close, "running", "okx", "none", Make(FourHourUniverse.BaseSymbols.Take(4)))));
        Assert.Throws<InvalidDataException>(() =>
            FourHourBookValidation.Validate(new(1, Close, "running", "okx", "none", Make(FourHourUniverse.AllSymbols.Take(19)))));
    }

    [Fact]
    public async Task ReaderLoadsVariantBookAndCompanionFromSqliteWhenJsonSidecarIsAbsent()
    {
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 0.10m, 0.11m, 0.095m, 0.105m, 1000m);
        var streams = FourHourUniverse.AllSymbols.Select(symbol =>
            new FourHourSeries(symbol, "ready", null, Close, "watch", "watch", [candle], [])
            { LastSequence = 4, PrefixHash = new string('A', 64) }).ToArray();
        var book = new FourHourBook(1, Close, "running", "okx", "none", streams);
        byte[] bookBytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        string bookSha = Convert.ToHexString(SHA256.HashData(bookBytes));
        var trade = new UnifiedVariantTrade(new('E', 64), "SOLUSDT", "Donchian", "accepted-close-breakout",
            "1h", "Long", "Market", "trailing21", "History", "Active",
            Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-4), Close.AddHours(-3),
            100m, 95m, 97m, null, Close.AddHours(-3), null, null,
            null, null, null, null, null, null, "open",
            [new(Close.AddHours(-4), 95m), new(Close.AddHours(-2), 97m)], []);
        var variantBook = UnifiedVariantBook.Create(bookSha, Close, [trade]);
        var companion = FourHourExitCompanion.Create(bookSha, []);

        Directory.CreateDirectory(BookDirectory);
        File.WriteAllBytes(Path.Combine(BookDirectory, "journal.json"), bookBytes);
        File.WriteAllBytes(Path.Combine(BookDirectory, "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(new FourHourHeartbeat(1, 1, Close, "running", "none", bookSha, null), Json));
        using (var store = SqliteFourHourJournalStore.OpenWriter(Path.Combine(BookDirectory, SqliteFourHourJournalStore.FileName)))
        {
            store.SaveIncremental(book, bookSha, new HashSet<string>(StringComparer.Ordinal), companion, variantBook);
        }

        Assert.False(File.Exists(Path.Combine(BookDirectory, UnifiedVariantBook.FileName)));

        using var reader = new DesktopJournalReader(_root.FullName, new Clock());
        DesktopJournalState state = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);

        Assert.Null(state.FourHourError);
        Assert.NotNull(state.VariantModels);
        UnifiedVariantTrade loaded = Assert.Single(state.VariantModels.Trades);
        Assert.Equal("SOLUSDT", loaded.Symbol);
        Assert.Equal("accepted-close-breakout", loaded.Variant);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
