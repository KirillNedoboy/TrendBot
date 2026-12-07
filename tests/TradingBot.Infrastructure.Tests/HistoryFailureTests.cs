using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryFailureTests
{
    [Fact]
    public void LateCheckpointFailureRollsBackBarsCoverageAndCommitTogether()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        using SqliteConnection raw = Raw(writer.DatabasePath);
        Execute(raw, "CREATE TRIGGER fail_checkpoint BEFORE UPDATE ON history_checkpoints BEGIN SELECT RAISE(ABORT,'synthetic checkpoint failure'); END");
        SqliteException failure = Assert.Throws<SqliteException>(() => writer.Commit(Batch("rollback", 1, [Bar(1)]), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(19, failure.SqliteErrorCode);
        Assert.Equal(1, writer.GetCheckpoint("synthetic-import")!.Version);
        Assert.Single(writer.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars);
        Assert.Equal(1, Count(writer.DatabasePath, "history_coverage"));
        Assert.Equal(1, Count(writer.DatabasePath, "history_commits"));
        Execute(raw, "DROP TRIGGER fail_checkpoint");
        Assert.Equal(2, writer.Commit(Batch("rollback", 1, [Bar(1)]), cancellationToken: TestContext.Current.CancellationToken).CheckpointVersion);
    }

    [Fact]
    public void ActualSqliteFullRollsBackAndCanBeReopened()
    {
        using HistoryStoreFixture fixture = new();
        HistoryStorageOptions limited = fixture.Configuration("small", databaseBytes: 128 * 1024);
        string database;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(limited, Policy))
        {
            database = writer.DatabasePath;
            writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
            string artifact = new('x', 8192);
            SqliteException failure = Assert.Throws<SqliteException>(() => writer.Commit(Batch("full", 1,
                Enumerable.Range(1, 20).Select(i => Bar(i, artifact: artifact + i))), cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(13, failure.SqliteErrorCode);
            Assert.Equal(1, writer.GetCheckpoint("synthetic-import")!.Version);
            Assert.Single(writer.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars);
            Assert.Equal(1, Count(database, "history_commits"));
        }
        using SqliteHistoryStore reopened = SqliteHistoryStore.OpenWriter(limited, Policy);
        Assert.Single(reopened.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars);
        Assert.True(new FileInfo(database).Length <= limited.MaximumDatabaseBytes);
    }

    [Fact]
    public void FreeSpaceReserveRefusesBeforeCreatingAnyRoot()
    {
        using HistoryStoreFixture fixture = new();
        long free = new DriveInfo(Path.GetPathRoot(fixture.Workspace)!).AvailableFreeSpace;
        HistoryStorageOptions options = fixture.Configuration("unaffordable", reserve: checked(free + 1));
        Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(options, Policy));
        Assert.False(Directory.Exists(options.DataRoot));
    }

    [Fact]
    public void WalReaderKeepsItsSnapshotWhileWriterCommitsAndExternalBusyIsBounded()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, Policy);
        using SqliteConnection raw = Raw(writer.DatabasePath);
        using (SqliteTransaction read = raw.BeginTransaction(deferred: true))
        {
            using SqliteCommand count = raw.CreateCommand(); count.Transaction = read; count.CommandText = "SELECT count(*) FROM history_accepted";
            Assert.Equal(1L, (long)count.ExecuteScalar()!);
            writer.Commit(Batch("concurrent", 1, [Bar(1)]), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1L, (long)count.ExecuteScalar()!);
            Assert.Equal(2, reader.ReadPage(Series, Window, 3, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
            Assert.Equal(1, writer.CheckpointWal(TestContext.Current.CancellationToken).Busy);
        }
        Assert.Equal(0, writer.CheckpointWal(TestContext.Current.CancellationToken).Busy);
        using (SqliteTransaction blocked = raw.BeginTransaction(deferred: false))
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            SqliteException failure = Assert.Throws<SqliteException>(() => writer.Commit(Batch("busy", 2, [Bar(2)]), cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(5, failure.SqliteErrorCode);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(4));
            Assert.Equal(2, reader.GetCheckpoint("synthetic-import")!.Version);
        }
        Assert.Equal(3, writer.Commit(Batch("busy", 2, [Bar(2)]), cancellationToken: TestContext.Current.CancellationToken).CheckpointVersion);
    }

    [Fact]
    public void SecondWriterIsRefusedAndLeaseIsReleasedAfterDispose()
    {
        using HistoryStoreFixture fixture = new();
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(fixture.Options, Policy));
            using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, Policy);
            Assert.Single(reader.ReadPage(Series, Window, 1, cancellationToken: TestContext.Current.CancellationToken).Bars);
        }
        using SqliteHistoryStore reopened = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        Assert.Equal(1, reopened.GetCheckpoint("synthetic-import")!.Version);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("foreign")]
    [InlineData("owner")]
    [InlineData("schema")]
    public void ForeignUnsupportedAndWrongOwnerDatabasesAreNotMigrated(string kind)
    {
        using HistoryStoreFixture fixture = new();
        string database;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy)) database = writer.DatabasePath;
        using (SqliteConnection raw = Raw(database))
            Execute(raw, kind switch
            {
                "version" => "PRAGMA user_version=999",
                "foreign" => "PRAGMA application_id=0; PRAGMA user_version=0; CREATE TABLE foreign_data(value TEXT)",
                "schema" => "CREATE TABLE foreign_data(value TEXT)",
                _ => "UPDATE history_meta SET owner='not-this-root'"
            });
        byte[] before = SHA256.HashData(File.ReadAllBytes(database));
        Assert.Throws<InvalidDataException>(() => SqliteHistoryStore.OpenWriter(fixture.Options, Policy));
        Assert.Throws<InvalidDataException>(() => SqliteHistoryStore.OpenReader(fixture.Options, Policy));
        Assert.Throws<InvalidDataException>(() => SqliteHistoryStore.OpenReader(fixture.Options, Policy, verifyIntegrity: false));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(database)));
    }

    [Fact]
    public void SchemaZeroMigratesOnceAndPayloadOrNativeCorruptionIsExplicit()
    {
        using HistoryStoreFixture fixture = new();
        string database;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            database = writer.DatabasePath; writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
            using SqliteConnection raw = Raw(database);
            Execute(raw, "UPDATE history_revisions SET body=replace(body,'105','106')");
            Assert.Throws<InvalidDataException>(() => writer.ReadPage(Series, Window, 1, cancellationToken: TestContext.Current.CancellationToken));
        }
        using (SqliteHistoryStore viewport = SqliteHistoryStore.OpenReader(fixture.Options, Policy, verifyIntegrity: false))
            Assert.Throws<InvalidDataException>(() => viewport.ReadPage(Series, Window, 1, cancellationToken: TestContext.Current.CancellationToken));
        File.WriteAllBytes(database, new byte[4096]);
        SqliteException error = Assert.Throws<SqliteException>(() => SqliteHistoryStore.OpenWriter(fixture.Options, Policy));
        Assert.Equal(26, error.SqliteErrorCode);
        Assert.Equal(26, Assert.Throws<SqliteException>(() => SqliteHistoryStore.OpenReader(fixture.Options, Policy, verifyIntegrity: false)).SqliteErrorCode);
    }
}
