using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class DesktopJournalReaderFaultsTests
{
    [Fact]
    public async Task MalformedOrPartialRuntimeFaultLinesDoNotAbortJournalRead()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("trendbot-faults-test-");
        try
        {
            string stateDir = DesktopPaths.StateDirectory(root.FullName, DesktopScope.Local);
            Directory.CreateDirectory(stateDir);
            string streamId = new DesktopSelection("BTCUSDT", "1h", DesktopScope.Local).StreamId;
            SignalScenarioPolicySet policies = new(
                1,
                new SignalScenarioExpiryPolicy(1, "fixture-expiry", TimeSpan.FromHours(1)),
                new SignalScenarioRearmPolicy(1, "fixture-rearm", TimeSpan.Zero, true),
                new SignalScenarioInvalidationPolicy(1, "fixture-invalidation", true, true));
            SignalScenarioProjectionSnapshot snapshot = new SignalScenarioProjectionEngine(policies).CreateInitialSnapshot();
            UtcTimestamp committedAt = new(new DateTimeOffset(2026, 12, 25, 23, 0, 0, TimeSpan.Zero));
            string inputHash = new('a', 64);
            SignalJournalDiagnostic diagnostic = SignalJournalDiagnostic.Create(streamId, "bar:1", inputHash, "no-confirmed-setup", ["fixture"]);
            using (SqliteSignalJournalStore store = SqliteSignalJournalStore.Open(Path.Combine(stateDir, "signal-journal.sqlite")))
            {
                Assert.True(store.Append(new SignalJournalCommit(streamId, 0, 1, "bar:1", inputHash, committedAt, committedAt, 1, null, snapshot, [], diagnostic: diagnostic)));
            }

            string faultsPath = Path.Combine(stateDir, "signal-journal.sqlite.runtime-faults.jsonl");
            File.WriteAllLines(faultsPath,
            [
                "",
                "{not-json",
                "{\"note\":\"missing disposition\"}",
                "{\"disposition\":\"instrument-quarantined\",\"context\":{}}",
                "{\"disposition\":\"instrument-quarantined\",\"context\":{\"symbol\":\"BTCUSDT\",\"stage\":\"native-intake\"},\"occurredUtc\":\"not-a-timestamp\"}",
                "{\"disposition\":\"instrument-quarantined\",\"context\":{\"symbol\":\"BTCUSDT\",\"stage\":\"native-intake\"},\"occurredUtc\":\"2026-12-26T00:00:00+00:00\"}"
            ]);

            using DesktopJournalReader reader = new(root.FullName, TimeProvider.System);
            DesktopJournalState state = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
            Assert.Equal(DesktopScope.Local, state.Scope);
            DesktopStreamJournal stream = Assert.Single(state.Streams);
            Assert.Equal("BTCUSDT", stream.Selection.Symbol);
            Assert.Equal("1h", stream.Selection.Timeframe);
            Assert.Equal("native-intake", stream.FaultStage);
            Assert.Null(stream.ReadError);

            // Second read with unchanged files must reuse the cached SQLite view instance.
            DesktopJournalState cachedState = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
            DesktopStreamJournal cachedStream = Assert.Single(cachedState.Streams);
            Assert.Same(stream.View, cachedStream.View);

            // Appending a new commit must invalidate the stamp cache immediately.
            UtcTimestamp secondAt = committedAt.Value.AddHours(1) is var dt ? new UtcTimestamp(dt) : committedAt;
            SignalJournalDiagnostic secondDiag = SignalJournalDiagnostic.Create(streamId, "bar:2", new('b', 64), "no-confirmed-setup", ["fixture"]);
            using (SqliteSignalJournalStore store = SqliteSignalJournalStore.Open(Path.Combine(stateDir, "signal-journal.sqlite")))
            {
                Assert.True(store.Append(new SignalJournalCommit(streamId, 1, 2, "bar:2", new('b', 64), secondAt, secondAt, 2, null, snapshot, [], diagnostic: secondDiag)));
            }

            DesktopJournalState refreshed = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
            DesktopStreamJournal refreshedStream = Assert.Single(refreshed.Streams);
            Assert.NotSame(stream.View, refreshedStream.View);
            Assert.Equal(2, refreshedStream.Snapshot.Checkpoint?.InputSequence);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
