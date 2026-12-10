using System.Net;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryArchiveFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryArchiveRangeTests
{
    [Fact]
    public async Task MonthlyFirstThenOnlyMissingDayIsRepairedWithDailyProvenance()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey month = Key(period: HistoryArchivePeriod.Monthly);
        HistoryArchiveKey day = Key(date: new(2024, 2, 2));
        int expected = checked((int)month.Series.Interval.CountBars(month.Range));
        byte[] monthly = Zip(month, string.Join('\n', Enumerable.Range(0, expected).Where(static i => i != 25).Select(i => Row(month, i))));
        byte[] daily = Zip(day, string.Join('\n', Enumerable.Range(0, 24).Select(i => Row(day, i))));
        Handler handler = new(request =>
        {
            bool isMonth = request.RequestUri!.AbsolutePath.Contains("/monthly/", StringComparison.Ordinal);
            HistoryArchiveKey key = isMonth ? month : day; byte[] payload = isMonth ? monthly : daily;
            Assert.Contains(key.ArchiveName, request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                ? new StringContent(Hash(payload) + "  " + key.ArchiveName) : new ByteArrayContent(payload)
            };
        });
        HistoryStorageOptions storage = fixture.Configuration("history", databaseBytes: 16 * 1024 * 1024, batch: 128, snapshot: 1024, snapshotBytes: 4 * 1024 * 1024);
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(storage, Policy(month));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(month)), Options with { BatchRows = 128 }, After(month), handler);
        ImmutableValueList<HistoryArchiveImportResult> results = await importer.ImportRangeAsync(month.Series, month.Range, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, results.Count); Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(HistoryArchivePeriod.Monthly, results[0].Receipt.Key.Period);
        Assert.Equal(day, results[1].Receipt.Key);
        Assert.Equal(HistoryCoverageState.Complete, results[0].Coverage.State);
        Assert.Equal(expected, writer.CurrentArchiveCoverage(month, TestContext.Current.CancellationToken).ActualBars);
        HistoryBarRevision overlap = Assert.Single(writer.ReadRevisions(new(month.Series, day.Range.StartUtc), TestContext.Current.CancellationToken));
        Assert.Equal(2, overlap.Sources.Count);
    }

    [Fact]
    public async Task Monthly404FallsBackToDailyButDoesNotInventPreListingHistory()
    {
        using HistoryStoreFixture fixture = new();
        HistoryArchiveKey month = Key(interval: "1d", period: HistoryArchivePeriod.Monthly);
        Handler handler = new(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/monthly/", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
            string name = Path.GetFileName(request.RequestUri.AbsolutePath).Replace(".CHECKSUM", "", StringComparison.Ordinal);
            string dateText = name[^14..^4];
            DateOnly date = DateOnly.ParseExact(dateText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            // First two days absent is archive evidence only, not exchange listing proof.
            if (date.Day < 3) return new(HttpStatusCode.NotFound);
            HistoryArchiveKey day = Key(interval: "1d", date: date); byte[] payload = Zip(day, Row(day));
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                ? new StringContent(Hash(payload) + "  " + day.ArchiveName) : new ByteArrayContent(payload)
            };
        });
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(month));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(month)), Options, After(month), handler);
        ImmutableValueList<HistoryArchiveImportResult> result = await importer.ImportRangeAsync(month.Series, month.Range, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(30, result.Count);
        HistoryCoverageReceipt coverage = writer.CurrentArchiveCoverage(month, TestContext.Current.CancellationToken);
        Assert.Equal(29, coverage.ExpectedBars); Assert.Equal(27, coverage.ActualBars);
        Assert.Equal(HistoryCoverageState.Partial, coverage.State); Assert.Null(coverage.Listing);
        Assert.DoesNotContain(coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.NotApplicable);
        Assert.All(handler.Requests, uri => Assert.Equal("data.binance.vision", uri.Host));
    }

    [Fact]
    public void PlansAreBoundedMonthlyFirstAndNeverAcquireAnExcludedWholeArtifact()
    {
        HistoryArchiveKey month = Key(period: HistoryArchivePeriod.Monthly);
        HistoryTimeRange range = new(new(2024, 1, 31, 0, 0, 0, TimeSpan.Zero), new(2024, 3, 2, 0, 0, 0, TimeSpan.Zero));
        HistoryAccessPolicy allowed = new([new(month.Series, range)], []);
        ImmutableValueList<HistoryArchiveKey> plan = HistoryArchivePlan.Create(month.Series, range, allowed, 3);
        Assert.Equal(3, plan.Count); Assert.Equal(month, plan[0]);
        Assert.Equal(new DateOnly(2024, 1, 31), plan[1].Date); Assert.Equal(new DateOnly(2024, 3, 1), plan[2].Date);
        Assert.Throws<InvalidOperationException>(() => HistoryArchivePlan.Create(month.Series, range, allowed, 2));
        HistoryAccessPolicy excluded = new(allowed.Grants, [new("BINANCE", month.Series.Product, "BTCUSDT", new(month.Range.StartUtc, month.Range.StartUtc.AddHours(1)), "protected fixture")]);
        Assert.Throws<InvalidOperationException>(() => HistoryArchivePlan.Create(month.Series, range, excluded, 3));
    }

    [Fact]
    public async Task AdditiveV1MigrationPreservesFrozenInputsAndBackupIncludesArchiveReceipts()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        string database, snapshotId;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key)))
        {
            database = writer.DatabasePath;
            writer.Commit(HistoryStoreFixture.Batch("old", bars: [HistoryStoreFixture.Bar()]), TestContext.Current.CancellationToken);
            snapshotId = writer.Freeze(key.Series, key.Range, HistoryStoreFixture.Cut, HistoryAvailabilityMode.Modeled,
                cancellationToken: TestContext.Current.CancellationToken).DatasetId;
        }
        using (SqliteConnection raw = HistoryStoreFixture.Raw(database))
            HistoryStoreFixture.Execute(raw, "DROP TABLE history_resolution_evidence; DROP TABLE history_archive_latest; DROP TABLE history_archive_receipts; PRAGMA user_version=1");
        using (SqliteHistoryStore oldReader = SqliteHistoryStore.OpenReader(fixture.Options, Policy(key)))
            Assert.Single(oldReader.ReadSnapshot(snapshotId, key.Series, key.Range).Bars);
        using SqliteHistoryStore migrated = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        Assert.Single(migrated.ReadSnapshot(snapshotId, key.Series, key.Range).Bars);
        byte[] payload = Zip(key, Row(key));
        using BinanceHistoryArchiveImporter importer = new(migrated, Authorization(Policy(key)), Options, After(key), Serve(key, payload));
        HistoryArchiveImportResult result = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        HistoryBackupReceipt backup = migrated.CreateBackup(TestContext.Current.CancellationToken);
        HistoryStorageOptions restored = fixture.Configuration("restored");
        SqliteHistoryStore.RestoreBackup(fixture.Options, backup, restored, TestContext.Current.CancellationToken);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(restored, Policy(key));
        Assert.Equal(result.Receipt, reader.GetArchiveReceipt(key));
        Assert.Equal(migrated.GetCheckpoint("archive:" + result.Receipt.ContentId), reader.GetCheckpoint("archive:" + result.Receipt.ContentId));
        Assert.Single(reader.ReadSnapshot(snapshotId, key.Series, key.Range).Bars);
    }
}
