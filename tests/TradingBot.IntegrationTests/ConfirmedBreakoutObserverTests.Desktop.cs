using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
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
}
