using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class ConfirmedBreakoutObserverTests
{
    [Fact]
    public async Task DesktopCommitsWholeStreamsAndRejectsGapsCorruptionAndConcurrentWriters()
    {
        Task<int> ObserveDesktop(DateTimeOffset now) => ConfirmedBreakoutObserver.RunDesktopAsync(
            ["signal-only", "desktop-four-hour", "--observer", "once"], TextWriter.Null, TextWriter.Null,
            _root.FullName, new Clock(now), TestContext.Current.CancellationToken);
        var folder = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.DesktopDirectory);
        var journal = Path.Combine(folder, "journal.json");
        var heartbeat = Path.Combine(folder, "status.json");
        FourHourBook Committed()
        {
            var bytes = File.ReadAllBytes(journal);
            var status = JsonSerializer.Deserialize<FourHourHeartbeat>(File.ReadAllBytes(heartbeat), LedgerJson)!;
            Assert.Equal("completed", status.State);
            Assert.Equal("none", status.Execution);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), status.JournalSha256);
            var book = JsonSerializer.Deserialize<FourHourBook>(bytes, LedgerJson)!;
            FourHourBookValidation.Validate(book);
            return book;
        }

        using var db = Prepare();
        IReadOnlyList<string> symbols = FourHourUniverse.AllSymbols;
        foreach (var symbol in symbols)
            for (int i = 0; i < 8; i++) Add(db, i, i + 1, symbol);
        var close = First.AddHours(8);
        Assert.Equal(0, await ObserveDesktop(close));
        var initial = Committed();
        Assert.Equal("running", initial.State);
        Assert.All(initial.Streams, s =>
        {
            Assert.Equal(2, s.Candles.Count);
            Assert.Equal("warmup", s.State);
            Assert.Equal(close, s.SourceCloseUtc);
        });
        Assert.Equal(0, await ObserveDesktop(close.AddMinutes(1)));
        Assert.Equal(initial.Streams[0].PrefixHash, Committed().Streams[0].PrefixHash);
        Assert.False(Directory.Exists(Output));
        foreach (var symbol in symbols)
        {
            if (symbol != Symbol) Add(db, 8, 9, symbol);
            Add(db, 9, symbol == Symbol ? 9 : 10, symbol);
        }
        Assert.Equal(1, await ObserveDesktop(close.AddHours(2)));
        var degraded = Committed();
        Assert.Equal("degraded", degraded.State);
        Assert.Equal("hourly-gap", degraded.Streams[0].Error);
        Assert.Equal(initial.Streams[0].PrefixHash, degraded.Streams[0].PrefixHash);
        Assert.All(degraded.Streams.Skip(1), s => Assert.Equal(close.AddHours(2), s.SourceCloseUtc));
        using (File.Open(Path.Combine(folder, "observer.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, await ObserveDesktop(close.AddHours(2)));
        Assert.Equal(degraded.UpdatedUtc, Committed().UpdatedUtc);
        File.WriteAllText(journal, "{}");
        Assert.Equal(1, await ObserveDesktop(close.AddHours(2)));
        Assert.Equal("{}", File.ReadAllText(journal));
        Assert.Equal(9, db.ReadCheckpoint(SignalOnlyStreamId.For(Symbol, "1h")).LastIntakeSequence);
    }

    [Fact]
    public async Task DesktopSnapshotRetriesReplacementWhileWindowsReaderHoldsTarget()
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = Path.Combine(_root.FullName, "replacement.json");
        File.WriteAllText(path, "previous");
        Task write;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            write = Task.Run(() => ConfirmedBreakoutObserver.Replace(path, "next", retryWindowsSharing: true),
                TestContext.Current.CancellationToken);
            for (int i = 0; i < 30 && !Directory.EnumerateFiles(_root.FullName, "replacement.json.*.tmp").Any()
                && !write.IsCompleted; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            Assert.False(write.IsCompleted);
            Assert.True(Directory.EnumerateFiles(_root.FullName, "replacement.json.*.tmp").Any());
            Assert.Equal("previous", File.ReadAllText(path));
        }
        await write;
        Assert.Equal("next", File.ReadAllText(path));
        Assert.Empty(Directory.EnumerateFiles(_root.FullName, "replacement.json.*.tmp"));
    }

    [Fact]
    public void DesktopKeepsSignalProvenanceAndTerminalOutcomesAcrossRecovery()
    {
        DateTimeOffset decision = First.AddHours(4), available = decision.AddSeconds(3), observed = decision.AddSeconds(5);
        FourHourSignal signal = new("signal", Symbol, FourHourStrategies.Prizrak, "Long", decision,
            decision.AddHours(1), 100m, 97m, 97m, "Pending", null, null, null, null, null, null, [new(decision, 97m)]);
        FourHourSeries previous = new(Symbol, "ready", null, decision.AddHours(-1), "watch", "watch", [], []);
        var availability = new Dictionary<DateTimeOffset, DateTimeOffset> { [decision] = available };
        HashSet<DateTimeOffset> liveCloses = [decision];
        FourHourSignal Record(FourHourSeries? prior, DateTimeOffset start, DateTimeOffset now, FourHourSignal next) =>
            Assert.Single(ConfirmedBreakoutObserver.MergeFourHourSignals([next], availability, prior, start, now, liveCloses));

        Assert.Equal("History", Record(null, First, observed, signal).Origin);
        Assert.Equal("Recovery", Record(previous, decision.AddSeconds(1), observed, signal).Origin);
        Assert.Equal("Recovery", Record(previous, First, signal.ExpiresUtc, signal).Origin);
        Assert.ThrowsAny<InvalidOperationException>(() => Record(previous, First, decision, signal));
        var live = Record(previous, First, observed, signal);
        Assert.Equal("Live", live.Origin);
        Assert.Equal(available, live.AvailableUtc);
        var committed = previous with { SourceCloseUtc = decision, Signals = [live] };
        var later = signal.ExpiresUtc.AddMinutes(1);
        var expired = Record(committed, later, later, signal with { State = "Expired", Reason = "limit-unfilled" });
        Assert.Equal("Live", expired.Origin);
        Assert.Equal(observed, expired.ObservedUtc);
        var done = committed with { SourceCloseUtc = signal.ExpiresUtc, Signals = [expired] };
        Assert.Equal(expired, Record(done, later, later, expired));
        Assert.ThrowsAny<InvalidOperationException>(() => Record(done, later, later, signal));
        Assert.ThrowsAny<InvalidOperationException>(() => Record(done, later, later, expired with { Limit = 101m }));
        Assert.ThrowsAny<InvalidOperationException>(() => ConfirmedBreakoutObserver.MergeFourHourSignals(
            [], availability, done, later, later, liveCloses));
    }

    [Fact]
    public async Task DesktopPersistsAcceptedBreakoutV2DeduplicatesAndRecoversAcrossRestart()
    {
        Task<int> ObserveDesktop(DateTimeOffset now) => ConfirmedBreakoutObserver.RunDesktopAsync(
            ["signal-only", "desktop-four-hour", "--observer", "once"], TextWriter.Null, TextWriter.Null,
            _root.FullName, new Clock(now), TestContext.Current.CancellationToken);

        static void AppendOhlc(SqliteNativeBarInputLedger ledger, int hour, int seq, string symbol,
            decimal o, decimal h, decimal l, decimal c, decimal v)
        {
            DateTimeOffset start = First.AddHours(hour);
            UtcTimestamp end = new(start.AddHours(1));
            BinanceKline kline = new(start.ToUnixTimeMilliseconds(), o, h, l, c,
                v, end.Value.ToUnixTimeMilliseconds() - 1, c * v, 1, 0m, 0m, "0", "1h", true);
            string stream = SignalOnlyStreamId.For(symbol, "1h");
            BinanceKlineSourceMetadata sourceMetadata = new(BinanceKlineSourceKind.Rest, stream, null, end, end, seq);
            var revision = BinanceKlineIngestionBoundary.Evaluate(symbol, kline, sourceMetadata);
            Assert.NotNull(revision.CoreBar);
            string payload = JsonSerializer.Serialize(new { formatVersion = 1, symbol, kline, sourceMetadata }, LedgerJson);
            Assert.True(ledger.Append(stream, new(seq, revision.Identity.EventId, revision.RevisionHash,
                NativeBarInputReceiptStatus.Accepted, payload, null, null, null, null)));
        }

        using var db = Prepare();
        decimal price = 50000m;
        decimal unit = price * 0.002m;
        int btcCount = 360;
        for (int i = 0; i < btcCount; i++)
        {
            decimal delta = i < 100 ? unit * 0.2m
                : i < 150 ? unit * 2.5m
                : i < 190 ? -unit * 1.2m
                : i < 240 ? -unit * 2.2m
                : i < 290 ? unit * 2.8m
                : -unit * 1.8m;
            decimal next = Math.Max(price * 0.5m, price + delta);
            decimal hi = Math.Max(price, next) + unit * 0.8m;
            decimal lo = Math.Min(price, next) - unit * 0.8m;
            AppendOhlc(db, i, i + 1, Symbol, price, hi, lo, next, i >= 100 ? 4000m : 1000m);
            price = next;
        }
        foreach (string sym in FourHourUniverse.AllSymbols.Where(static s => s != Symbol))
        {
            for (int i = 0; i < 8; i++)
                AppendOhlc(db, i, i + 1, sym, 100m, 101m, 99m, 100m, 1000m);
        }

        var folder = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.DesktopDirectory);
        var heartbeatPath = Path.Combine(folder, "status.json");
        var journalPath = Path.Combine(folder, "journal.json");
        var sqlitePath = Path.Combine(folder, SqliteFourHourJournalStore.FileName);

        var t0 = First.AddHours(btcCount);
        _ = await ObserveDesktop(t0);
        var status0 = JsonSerializer.Deserialize<FourHourHeartbeat>(File.ReadAllBytes(heartbeatPath), LedgerJson)!;
        Assert.Equal("none", status0.Execution);
        var book0 = JsonSerializer.Deserialize<FourHourBook>(File.ReadAllBytes(journalPath), LedgerJson)!;
        using var reader0 = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath);
        var snap0 = reader0.ReadSnapshot()!;
        Assert.NotNull(snap0.Variants);
        snap0.Variants!.Validate(book0, status0.JournalSha256);

        var v2First = snap0.Variants.Trades
            .Where(static t => t.Variant == "accepted-close-breakout-v2-core-be1.5")
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();
        Assert.NotEmpty(v2First);
        Assert.All(v2First, static t => Assert.Equal("History", t.Origin));
        string[] firstIds = v2First.Select(static t => t.SignalId).ToArray();
        Assert.Equal(firstIds.Length, firstIds.Distinct(StringComparer.Ordinal).Count());

        // Second run with NO new bars: dedup preserves exact SignalIds, counts, and Origins.
        _ = await ObserveDesktop(t0.AddMinutes(5));
        using var reader1 = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath);
        var snap1 = reader1.ReadSnapshot()!;
        var status1 = JsonSerializer.Deserialize<FourHourHeartbeat>(File.ReadAllBytes(heartbeatPath), LedgerJson)!;
        var book1 = JsonSerializer.Deserialize<FourHourBook>(File.ReadAllBytes(journalPath), LedgerJson)!;
        snap1.Variants!.Validate(book1, status1.JournalSha256);
        var v2Second = snap1.Variants.Trades
            .Where(static t => t.Variant == "accepted-close-breakout-v2-core-be1.5")
            .OrderBy(static t => t.DecisionUtc)
            .ToArray();
        Assert.Equal(firstIds, v2Second.Select(static t => t.SignalId).ToArray());
        Assert.All(v2Second, static t => Assert.Equal("History", t.Origin));

        // Simulate strategy toggle with NO new bars (changedSymbols empty): rows and SHA-256 MUST stay consistent.
        string? prevToggle = Environment.GetEnvironmentVariable(TradingBot.Backtesting.UnifiedVariantModelEngine.AcceptedBreakoutV2DisableEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(TradingBot.Backtesting.UnifiedVariantModelEngine.AcceptedBreakoutV2DisableEnvVar, "1");
            _ = await ObserveDesktop(t0.AddMinutes(6));
            using var readerOff = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath);
            var snapOff = readerOff.ReadSnapshot()!;
            var statusOff = JsonSerializer.Deserialize<FourHourHeartbeat>(File.ReadAllBytes(heartbeatPath), LedgerJson)!;
            var bookOff = JsonSerializer.Deserialize<FourHourBook>(File.ReadAllBytes(journalPath), LedgerJson)!;
            snapOff.Variants!.Validate(bookOff, statusOff.JournalSha256);
            Assert.DoesNotContain(snapOff.Variants.Trades, static t => t.Variant == "accepted-close-breakout-v2-core-be1.5");

            Environment.SetEnvironmentVariable(TradingBot.Backtesting.UnifiedVariantModelEngine.AcceptedBreakoutV2DisableEnvVar, null);
            _ = await ObserveDesktop(t0.AddMinutes(7));
            using var readerOn = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath);
            var snapOn = readerOn.ReadSnapshot()!;
            var statusOn = JsonSerializer.Deserialize<FourHourHeartbeat>(File.ReadAllBytes(heartbeatPath), LedgerJson)!;
            var bookOn = JsonSerializer.Deserialize<FourHourBook>(File.ReadAllBytes(journalPath), LedgerJson)!;
            snapOn.Variants!.Validate(bookOn, statusOn.JournalSha256);
            var v2Restored = snapOn.Variants.Trades
                .Where(static t => t.Variant == "accepted-close-breakout-v2-core-be1.5")
                .OrderBy(static t => t.DecisionUtc)
                .ToArray();
            Assert.Equal(firstIds, v2Restored.Select(static t => t.SignalId).ToArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable(TradingBot.Backtesting.UnifiedVariantModelEngine.AcceptedBreakoutV2DisableEnvVar, prevToggle);
        }

        // Append 2 more closed bars after restart: historical signals remain History/Recovery, never re-emitted as Live.
        for (int i = btcCount; i < btcCount + 2; i++)
        {
            decimal next = price - unit * 1.5m;
            AppendOhlc(db, i, i + 1, Symbol, price, price + unit * 0.5m, next - unit * 0.5m, next, 3000m);
            price = next;
        }
        _ = await ObserveDesktop(First.AddHours(btcCount + 2));
        using var reader2 = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath);
        var snap2 = reader2.ReadSnapshot()!;
        var v2Third = snap2.Variants!.Trades
            .Where(static t => t.Variant == "accepted-close-breakout-v2-core-be1.5")
            .ToDictionary(static t => t.SignalId, StringComparer.Ordinal);
        foreach (string id in firstIds)
        {
            Assert.True(v2Third.ContainsKey(id));
            // Re-enabling after a toggle with an existing journal labels historical rows "Recovery" (never "Live").
            Assert.NotEqual("Live", v2Third[id].Origin);
            Assert.True(v2Third[id].Origin is "History" or "Recovery");
        }
    }
}
