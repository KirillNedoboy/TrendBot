using Microsoft.Data.Sqlite;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryBackupTests
{
    [Fact]
    public void OnlineBackupIncludesCommittedWalAndRestoresFrozenInputsToFreshRoot()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        // A real read transaction pins the pre-commit view, forcing new committed pages to remain in WAL.
        using SqliteConnection keeper = Raw(writer.DatabasePath);
        using SqliteTransaction oldView = keeper.BeginTransaction(deferred: true);
        Execute(keeper, "SELECT count(*) FROM history_meta", oldView);
        writer.Commit(Batch("seed", bars: [Bar(0), Bar(1)]), cancellationToken: TestContext.Current.CancellationToken);
        string dataset = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId;
        Assert.True(new FileInfo(writer.DatabasePath + "-wal").Length > 0);
        HistoryBackupReceipt backup = writer.CreateBackup(TestContext.Current.CancellationToken);
        Assert.True(backup.Bytes > 0);
        HistoryStorageOptions restored = fixture.Configuration("restored");
        SqliteHistoryStore.RestoreBackup(fixture.Options, backup, restored, TestContext.Current.CancellationToken);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(restored, Policy);
        Assert.Equal(2, reader.ReadPage(Series, Window, 4, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
        Assert.Equal(writer.ReadSnapshot(dataset, Series, Window).Identity, reader.ReadSnapshot(dataset, Series, Window).Identity);
        Assert.Equal(writer.GetCheckpoint("synthetic-import"), reader.GetCheckpoint("synthetic-import"));
        Assert.Equal(2, Count(reader.DatabasePath, "history_snapshot_pins"));
        Assert.Throws<IOException>(() => SqliteHistoryStore.RestoreBackup(fixture.Options, backup, restored, TestContext.Current.CancellationToken));
        Assert.Throws<IOException>(() => SqliteHistoryStore.RestoreBackup(fixture.Options, backup, fixture.Options, TestContext.Current.CancellationToken));
        Assert.Equal(2, writer.ReadPage(Series, Window, 4, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
    }

    [Fact]
    public void TamperedAndAliasedBackupsAreRejectedBeforeDestinationCreation()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        HistoryBackupReceipt receipt = writer.CreateBackup(TestContext.Current.CancellationToken);
        string backup = Path.Combine(fixture.Options.DataRoot, "backups", receipt.Id + ".sqlite");
        byte[] bytes = File.ReadAllBytes(backup); bytes[^1] ^= 1; File.WriteAllBytes(backup, bytes);
        HistoryStorageOptions destination = fixture.Configuration("not-restored");
        Assert.Throws<InvalidDataException>(() => SqliteHistoryStore.RestoreBackup(fixture.Options, receipt, destination, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(destination.DataRoot));
        string linked = Path.Combine(fixture.Repository, "protected-backup.sqlite");
        File.Move(backup, linked); HistorySafetyTests.CreateHardLink(backup, linked);
        Assert.Throws<IOException>(() => SqliteHistoryStore.RestoreBackup(fixture.Options, receipt, destination, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(destination.DataRoot));
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => writer.CreateBackup(cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => SqliteHistoryStore.RestoreBackup(fixture.Options, receipt, destination, cancellation.Token));
    }
}
