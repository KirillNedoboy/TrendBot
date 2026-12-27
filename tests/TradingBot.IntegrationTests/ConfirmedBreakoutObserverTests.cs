using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class ConfirmedBreakoutObserverTests : IDisposable
{
    private static readonly DateTimeOffset First = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions LedgerJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private const string Symbol = "BTCUSDT";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("confirmed-breakout-");
    private string Source => Path.Combine(_root.FullName, ConfirmedBreakoutObserver.SourceDirectory);
    private string Output => Path.Combine(_root.FullName, ConfirmedBreakoutObserver.OutputDirectory);
    private string Journal => Path.Combine(Output, "journal.json");

    private sealed class Clock(DateTimeOffset at) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => at;
    }

    private Task<int> Observe(DateTimeOffset at, string mode = "Expansion") =>
        ConfirmedBreakoutObserver.RunAtRootAsync(["signal-only", "confirmed-breakout", "--mode", mode, "--observer", "once"],
            TextWriter.Null, TextWriter.Null, _root.FullName, new Clock(at), TestContext.Current.CancellationToken);

    private JsonElement Status() =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(Output, "status.json")));

    private SqliteNativeBarInputLedger Prepare()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "launch.json"),
            """{"kind":"desktop-isolated-public-signal-only-launch","marketData":"okx","execution":"none"}""");
        return SqliteNativeBarInputLedger.Open(Path.Combine(Source, "native-bars.sqlite"));
    }

    private static void Add(SqliteNativeBarInputLedger db, int hour, int sequence, string symbol = Symbol)
    {
        DateTimeOffset start = First.AddHours(hour);
        UtcTimestamp end = new(start.AddHours(1));
        int index = hour / 4;
        decimal close = index < 180 ? 100m + index / 10m : 120m;
        decimal width = index < 130 ? 2m : 1m;
        decimal volume = index < 180 ? 10m : 11m;
        BinanceKline kline = new(start.ToUnixTimeMilliseconds(), close, close + width, close - width, close,
            volume, end.Value.ToUnixTimeMilliseconds() - 1, close * volume, 1, 0m, 0m, "0", "1h", true);
        string stream = SignalOnlyStreamId.For(symbol, "1h");
        BinanceKlineSourceMetadata sourceMetadata = new(BinanceKlineSourceKind.Rest, stream, null, end, end, sequence);
        var revision = BinanceKlineIngestionBoundary.Evaluate(symbol, kline, sourceMetadata);
        Assert.NotNull(revision.CoreBar);
        string payload = JsonSerializer.Serialize(new { formatVersion = 1, symbol, kline, sourceMetadata }, LedgerJson);
        Assert.True(db.Append(stream, new(sequence, revision.Identity.EventId, revision.RevisionHash,
            NativeBarInputReceiptStatus.Accepted, payload, null, null, null, null)));
    }

    [Fact]
    public async Task RejectsOtherProfilesInvalidModesAndConcurrentWriters()
    {
        Assert.Equal(2, await Observe(First, "automatic"));
        Assert.False(Directory.Exists(Output));
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "launch.json"), """{"marketData":"other"}""");
        Assert.Equal(1, await Observe(First));
        Assert.Equal("unexpected-profile", Status().GetProperty("error").GetString());
        Assert.False(File.Exists(Path.Combine(Source, "native-bars.sqlite")));
        using var lease = File.Open(Path.Combine(Output, "observer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(1, await Observe(First));
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public async Task FutureAndGapCannotAdvanceSavedCursor()
    {
        using var db = Prepare();
        Add(db, 0, 1);
        Assert.Equal(1, await Observe(First));
        Assert.Equal("not-yet-available", Status().GetProperty("symbols")[0].GetProperty("error").GetString());
        Assert.False(File.Exists(Journal));
        Assert.Equal(1, await Observe(First.AddHours(1)));
        string saved = File.ReadAllText(Journal);
        Add(db, 2, 2);
        Assert.Equal(1, await Observe(First.AddHours(3)));
        Assert.Equal("hourly-gap", Status().GetProperty("symbols")[0].GetProperty("error").GetString());
        Assert.Equal(saved, File.ReadAllText(Journal));
    }

    [Fact]
    public async Task BootstrapRestartMissedSignalExpiryAndModeBindingAreDurable()
    {
        using var db = Prepare();
        for (int i = 0; i < 724; i++) Add(db, i, i + 1);
        foreach (string s in new[] { "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT" })
            Add(db, 723, 1, s);
        DateTimeOffset close = First.AddHours(724);
        Assert.Equal(0, await Observe(close));
        var status = Status();
        Assert.Equal("none", status.GetProperty("execution").GetString());
        Assert.Equal("bootstrap", status.GetProperty("symbols")[0].GetProperty("disposition").GetString());
        Assert.Equal(0, status.GetProperty("signalCount").GetInt32());
        string saved = File.ReadAllText(Journal);
        Assert.Equal(1, await Observe(close, "Retest"));
        Assert.Equal(saved, File.ReadAllText(Journal));
        Assert.Equal(1, await Observe(close.AddHours(1)));
        Assert.Equal("stale", Status().GetProperty("symbols")[0].GetProperty("state").GetString());
        Assert.Equal(saved, File.ReadAllText(Journal));

        // A second, isolated observer starts before the breakout and resumes after the close.
        string source = Path.Combine(_root.FullName, "restart");
        Directory.CreateDirectory(source);
        string isolated = Path.Combine(source, ConfirmedBreakoutObserver.SourceDirectory);
        Directory.CreateDirectory(isolated);
        File.Copy(Path.Combine(Source, "launch.json"), Path.Combine(isolated, "launch.json"));
        using var second = SqliteNativeBarInputLedger.Open(Path.Combine(isolated, "native-bars.sqlite"));
        string stream = SignalOnlyStreamId.For(Symbol, "1h");
        var receipts = db.Read(stream).Receipts;
        foreach (var r in receipts.Take(723)) second.Append(stream, r);
        Task<int> Restart(DateTimeOffset now) => ConfirmedBreakoutObserver.RunAtRootAsync(
            ["signal-only", "confirmed-breakout", "--mode", "Expansion", "--observer", "once"],
            TextWriter.Null, TextWriter.Null, source, new Clock(now), TestContext.Current.CancellationToken);
        Assert.Equal(1, await Restart(close.AddHours(-1))); // Four instruments are deliberately missing.
        second.Append(stream, receipts[^1]);
        Assert.Equal(1, await Restart(close.AddMinutes(1)));
        Assert.Equal(1, await Restart(close.AddMinutes(2)));
        var resumed = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(source, ConfirmedBreakoutObserver.OutputDirectory, "status.json")));
        Assert.Equal("missed", Assert.Single(resumed.GetProperty("recentSignals").EnumerateArray()).GetProperty("disposition").GetString());
        Assert.Equal(724, second.ReadCheckpoint(stream).LastIntakeSequence);
    }

    [Fact]
    public async Task CorruptJournalIsPreservedAndStopRequestPreventsWork()
    {
        Directory.CreateDirectory(Output);
        File.WriteAllText(Journal, "{}");
        Assert.Equal(1, await Observe(First));
        Assert.Equal("{}", File.ReadAllText(Journal));
        File.Move(Journal, Journal + ".corrupt");
        File.WriteAllText(Path.Combine(Output, "stop.request"), "stop");
        Assert.Equal(0, await Observe(First));
        Assert.Equal("stopped", Status().GetProperty("state").GetString());
        Assert.False(File.Exists(Journal));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
