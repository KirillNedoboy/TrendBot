using System.Net;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryArchiveFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryArchiveImportTests
{
    [Theory]
    [InlineData(HistoryMarketProduct.Spot, "1h")]
    [InlineData(HistoryMarketProduct.Spot, "1d")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1h")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1d")]
    public async Task CompleteMonthlyArchivePersistsEveryBarAndResumesOffline(HistoryMarketProduct product, string interval)
    {
        using HistoryStoreFixture fixture = new();
        HistoryArchiveKey key = Key(product, interval, HistoryArchivePeriod.Monthly);
        int expected = checked((int)key.Series.Interval.CountBars(key.Range));
        byte[] zip = Zip(key, Header + "\n" + string.Join('\n', Enumerable.Range(0, expected).Select(i => Row(key, i))));
        HistoryStorageOptions storage = fixture.Configuration("history", databaseBytes: 16 * 1024 * 1024, batch: 128, snapshot: 1024, snapshotBytes: 4 * 1024 * 1024);
        HistoryArchiveReceipt saved;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(storage, Policy(key)))
        using (BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options with { BatchRows = 128 }, After(key), Serve(key, zip)))
        {
            HistoryArchiveImportResult result = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
            saved = result.Receipt;
            Assert.Equal(expected, result.NewlyCommittedRows);
            Assert.Equal(expected, result.Coverage.ActualBars);
            Assert.Equal(HistoryCoverageState.Complete, result.Coverage.State);
            Assert.Null(result.Coverage.Listing);
            Assert.Equal(2, importer.Metrics.Requests);
            Assert.Equal(zip.LongLength, saved.CompressedBytes);
            Assert.Equal(Hash(zip), saved.Sha256);
        }
        using SqliteHistoryStore reopened = SqliteHistoryStore.OpenWriter(storage, Policy(key));
        Handler offline = new(_ => throw new InvalidOperationException("Network is not permitted on resume."));
        using BinanceHistoryArchiveImporter resume = new(reopened, Authorization(Policy(key)), Options, After(key), offline);
        HistoryArchiveImportResult repeated = await resume.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, repeated.NewlyCommittedRows); Assert.Equal(saved, repeated.Receipt);
        Assert.Equal(expected, repeated.Coverage.ActualBars); Assert.Empty(offline.Requests);
        Assert.Equal(expected, HistoryStoreFixture.Count(reopened.DatabasePath, "history_revisions"));
        Assert.Equal(expected, HistoryStoreFixture.Count(reopened.DatabasePath, "history_sources"));
    }

    [Fact]
    public async Task CorrectedArchiveRetainsBothRevisionsAndOldFrozenInputs()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        byte[] original = Zip(key, Row(key)), corrected = Zip(key, Row(key, close: "106"));
        byte[] current = original;
        Handler handler = new(request => new(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
            ? new StringContent(Hash(current) + "  " + key.ArchiveName) : new ByteArrayContent(current)
        });
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), handler);
        HistoryArchiveImportResult first = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        HistorySlice frozen = writer.Freeze(key.Series, key.Range, new(new(key.Range.EndExclusiveUtc.AddDays(20)), long.MaxValue),
            HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
        HistoryArchiveImportResult same = await importer.ImportAsync(key, true, TestContext.Current.CancellationToken);
        Assert.Equal(first.Receipt.ContentId, same.Receipt.ContentId); Assert.Equal(0, same.NewlyCommittedRows);
        Assert.Equal(3, handler.Requests.Count);
        current = corrected;
        HistoryArchiveImportResult change = await importer.ImportAsync(key, true, TestContext.Current.CancellationToken);
        Assert.NotEqual(first.Receipt.ContentId, change.Receipt.ContentId);
        Assert.Equal(HistoryCoverageState.Conflict, change.Coverage.State);
        HistoryBarKey bar = new(key.Series, key.Range.StartUtc);
        ImmutableValueList<HistoryBarRevision> revisions = writer.ReadRevisions(bar, TestContext.Current.CancellationToken);
        Assert.Equal(2, revisions.Count);
        Assert.Contains(revisions.SelectMany(static r => r.Sources), s => s.ArtifactId.Contains(Hash(original), StringComparison.Ordinal));
        Assert.Equal(105m, Assert.Single(writer.ReadPage(key.Series, key.Range, 2, cancellationToken: TestContext.Current.CancellationToken).Bars).Values.Close);
        Assert.Equal(frozen.Identity, writer.ReadSnapshot(frozen.DatasetId, key.Series, key.Range).Identity);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(fixture.Options.DataRoot, "archive-cache"), "*.zip").Length);
    }

    [Fact]
    public async Task Temporary404IsRecheckedOnlyAfterTtlAndNeverBecomesListingEvidence()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key(); Clock clock = After(key);
        bool available = false; byte[] zip = Zip(key, Row(key));
        Handler handler = new(request => !available ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                ? new StringContent(Hash(zip) + "  " + key.ArchiveName) : new ByteArrayContent(zip)
        });
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, clock, handler);
        HistoryArchiveImportResult missing = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HistoryArchiveState.Missing404, missing.Receipt.State); Assert.Equal(HistoryCoverageState.Unknown, missing.Coverage.State);
        Assert.Null(missing.Coverage.Listing);
        available = true;
        await importer.ImportAsync(key, true, TestContext.Current.CancellationToken);
        Assert.Single(handler.Requests);
        clock.Now += Options.MissingTtl;
        HistoryArchiveImportResult fetched = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HistoryArchiveState.Verified, fetched.Receipt.State); Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(1, fetched.Coverage.ActualBars); Assert.Equal(2, HistoryStoreFixture.Count(writer.DatabasePath, "history_archive_receipts"));
    }

    [Fact]
    public async Task Archive404AfterChecksumIsAlsoTemporary()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        Handler handler = new(request => request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new StringContent(new string('a', 64) + "  " + key.ArchiveName) } : new(HttpStatusCode.NotFound));
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), handler);
        HistoryArchiveImportResult result = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HistoryArchiveState.Missing404, result.Receipt.State); Assert.Equal("archive", result.Receipt.ResponseStage);
        Assert.Equal(0, result.Coverage.ActualBars); Assert.Null(writer.GetCheckpoint("archive:" + result.Receipt.ContentId));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task FailedSecondBatchResumesAtCommittedRowWithoutNetworkOrDuplicateSources()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        byte[] zip = Zip(key, string.Join('\n', Enumerable.Range(0, 6).Select(i => Row(key, i))));
        string scope;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key)))
        using (BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), Serve(key, zip)))
        {
            using SqliteConnection raw = HistoryStoreFixture.Raw(writer.DatabasePath);
            HistoryStoreFixture.Execute(raw, "CREATE TRIGGER archive_fail BEFORE UPDATE ON history_checkpoints WHEN NEW.version=2 BEGIN SELECT RAISE(ABORT,'synthetic second batch'); END");
            SqliteException error = await Assert.ThrowsAsync<SqliteException>(() => importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(19, error.SqliteErrorCode);
            HistoryArchiveReceipt receipt = writer.GetArchiveReceipt(key)!; scope = "archive:" + receipt.ContentId;
            Assert.Equal(HistoryArchiveState.Verified, receipt.State);
            Assert.Equal(1, writer.GetCheckpoint(scope)!.Version); Assert.Equal(2, HistoryStoreFixture.Count(writer.DatabasePath, "history_accepted"));
            HistoryStoreFixture.Execute(raw, "DROP TRIGGER archive_fail");
        }
        using SqliteHistoryStore reopened = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        Handler offline = new(_ => throw new InvalidOperationException("Resume cannot access HTTP."));
        using BinanceHistoryArchiveImporter resume = new(reopened, Authorization(Policy(key)), Options, After(key), offline);
        HistoryArchiveImportResult result = await resume.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, result.NewlyCommittedRows); Assert.Equal(6, result.Coverage.ActualBars);
        Assert.Equal(3, reopened.GetCheckpoint(scope)!.Version); Assert.Empty(offline.Requests);
        Assert.Equal(6, HistoryStoreFixture.Count(reopened.DatabasePath, "history_sources"));
        Assert.Equal(0, (await resume.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken)).NewlyCommittedRows);
    }

    [Fact]
    public async Task UnpublishedStagingAndUnreceiptedContentRecoverWithoutInventingRetrievalTime()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key(); byte[] zip = Zip(key, Row(key));
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        string folder = Path.Combine(fixture.Options.DataRoot, "archive-cache"); Directory.CreateDirectory(folder);
        string part = Path.Combine(folder, key.Identity + "." + Guid.NewGuid().ToString("N") + ".part");
        await File.WriteAllTextAsync(part, "interrupted transfer", TestContext.Current.CancellationToken);
        string orphan = Path.Combine(folder, Hash(zip) + ".zip"); await File.WriteAllBytesAsync(orphan, zip, TestContext.Current.CancellationToken);
        Clock clock = After(key); Handler handler = Serve(key, zip);
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, clock, handler);
        HistoryArchiveImportResult result = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(File.Exists(part)); Assert.Equal(zip, await File.ReadAllBytesAsync(orphan, TestContext.Current.CancellationToken));
        Assert.Equal(clock.Now, result.Receipt.RetrievedAt); Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, result.Coverage.ActualBars);
    }
}
