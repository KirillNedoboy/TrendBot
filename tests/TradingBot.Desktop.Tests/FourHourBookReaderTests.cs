using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class FourHourBookReaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("desktop-book-");
    private static readonly DateTimeOffset Close = DesktopFixtures.Origin;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string DirectoryPath => Path.Combine(DesktopPaths.Workspace(_root.FullName, DesktopScope.Local),
        "artifacts", "trendbot-four-hour-local");

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Close.AddSeconds(5);
    }

    public FourHourBookReaderTests()
    {
        foreach (var scope in new[] { DesktopScope.Local, DesktopScope.Experiment })
        {
            string directory = DesktopPaths.StateDirectory(_root.FullName, scope);
            Directory.CreateDirectory(directory);
            using var store = SqliteSignalJournalStore.Open(Path.Combine(directory, "signal-journal.sqlite"));
        }
    }

    private static FourHourBook Book()
    {
        var symbols = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT", "BNBUSDT" };
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 100m, 110m, 95m, 105m, 70m);
        var streams = symbols.Select(s => new FourHourSeries(s, "ready", null, Close, "watch", "watch", [candle], [])
        { LastSequence = 4, PrefixHash = new string('A', 64) }).ToArray();
        return new(1, Close, "running", "okx", "none", streams);
    }

    private void Publish(FourHourBook book, string state = "running", DateTimeOffset? at = null, string? hash = null)
    {
        Directory.CreateDirectory(DirectoryPath);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        File.WriteAllBytes(Path.Combine(DirectoryPath, "journal.json"), bytes);
        FourHourHeartbeat status = new(1, 1, at ?? Close, state, "none", hash ?? Convert.ToHexString(SHA256.HashData(bytes)), null);
        File.WriteAllBytes(Path.Combine(DirectoryPath, "status.json"), JsonSerializer.SerializeToUtf8Bytes(status, Json));
    }

    [Fact]
    public async Task OnlyLocalReadsConfirmedBookAndDisablesLiveOnStatusFailure()
    {
        using DesktopJournalReader reader = new(_root.FullName, new Clock());
        Task<DesktopJournalState> Local() => reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.NotNull((await Local()).FourHourError);
        Assert.False(Directory.Exists(DirectoryPath));
        Publish(Book());
        var first = await Local();
        Assert.Null(first.FourHourError);
        Assert.Equal(5, first.FourHour!.Streams.Count);
        Assert.Same(first.FourHour, (await Local()).FourHour);
        var other = await reader.ReadAsync(DesktopScope.Experiment, TestContext.Current.CancellationToken);
        Assert.Null(other.FourHour);
        Assert.Null(other.FourHourError);

        Publish(Book(), hash: new string('0', 64));
        var mismatch = await Local();
        Assert.NotNull(mismatch.FourHourError);
        Assert.Same(first.FourHour, mismatch.FourHour);
        Publish(Book(), "stopped");
        Assert.NotNull((await Local()).FourHourError);
        Publish(Book(), at: Close.AddHours(1));
        Assert.NotNull((await Local()).FourHourError);
        Publish(Book());
        Assert.Null((await Local()).FourHourError);
        File.WriteAllText(Path.Combine(DirectoryPath, "status.json"), """{"version":1,"version":2}""");
        Assert.NotNull((await Local()).FourHourError);
    }

    [Fact]
    public async Task InvalidPayloadHasNoLiveFallbackAndStaleHeartbeatKeepsHistoricalSnapshotOnly()
    {
        using DesktopJournalReader reader = new(_root.FullName, new Clock());
        Task<DesktopJournalState> Local() => reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Publish(Book() with { Execution = "unexpected" });
        Assert.Null((await Local()).FourHour);
        Publish(Book() with { Streams = [.. Book().Streams.Take(4)] });
        Assert.Null((await Local()).FourHour);
        Publish(Book() with { Streams = [.. Book().Streams.Select(s => s with { Candles = [s.Candles[0] with { Low = 120 }] })] });
        Assert.Null((await Local()).FourHour);
        var old = Close.AddHours(-4);
        var stale = Book() with
        {
            UpdatedUtc = old,
            Streams = [.. Book().Streams.Select(s => s with
            {
                SourceCloseUtc = old,
                Candles = [s.Candles[0] with { OpenUtc = old.AddHours(-4), CloseUtc = old, AvailableUtc = old }]
            })]
        };
        Publish(stale, at: old);
        var historical = await Local();
        Assert.NotNull(historical.FourHour);
        Assert.NotNull(historical.FourHourError);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
