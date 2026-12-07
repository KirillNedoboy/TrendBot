using System.Globalization;
using Microsoft.Data.Sqlite;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryPersistenceTests
{
    [Fact]
    public void DecimalRawClockNullableProvenanceCoverageAndCheckpointSurviveReopen()
    {
        using HistoryStoreFixture fixture = new();
        HistoryBarRevision original = Bar();
        HistoryWriteBatch batch = Batch("first");
        HistoryCommitReceipt receipt;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            receipt = writer.Commit(batch, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(receipt, writer.Commit(batch, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Throws<InvalidOperationException>(() => writer.Commit(batch with { NextCheckpoint = "different" }, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Throws<InvalidOperationException>(() => writer.Commit(Batch("stale"), cancellationToken: TestContext.Current.CancellationToken));
        }
        using (SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, Policy))
        {
            HistoryBarRevision loaded = Assert.Single(reader.ReadPage(Series, Window, 4, cancellationToken: TestContext.Current.CancellationToken).Bars);
            Assert.Equal(original, loaded);
            Assert.Equal(100.00000000000000000000000001m, loaded.Values.Open);
            Assert.Equal(0.00000000000000000000000001m, loaded.Values.Volume);
            Assert.Null(loaded.Values.QuoteVolume); Assert.Null(loaded.Values.TradeCount);
            Assert.Null(loaded.Values.TakerBuyBaseVolume); Assert.Null(loaded.Values.TakerBuyQuoteVolume);
            Assert.Equal(HistoryTimestampUnit.Microseconds, loaded.Sources[0].RawInterval.Unit);
            Assert.Equal(original.Sources[0].RawInterval.InclusiveClose, loaded.Sources[0].RawInterval.InclusiveClose);
            Assert.Equal(new HistoryCheckpoint(1, "cursor-1", batch.CommitId), reader.GetCheckpoint(batch.CheckpointScope));
            HistoryCoverageReceipt coverage = reader.ReadCoverage(receipt.CoverageId, Series, Window);
            Assert.Equal(24, coverage.ExpectedBars); Assert.Equal(1, coverage.ActualBars);
            Assert.Equal(HistoryCoverageState.Partial, coverage.State);
            Assert.Contains(coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.Gap);
            Assert.Throws<InvalidOperationException>(() => reader.Commit(Batch("readonly"), cancellationToken: TestContext.Current.CancellationToken));
        }
        using SqliteConnection raw = Raw(Path.Combine(fixture.Options.DataRoot, "market-history.sqlite"));
        using SqliteCommand command = raw.CreateCommand();
        command.CommandText = "SELECT typeof(body),body FROM history_revisions";
        using SqliteDataReader row = command.ExecuteReader(); Assert.True(row.Read());
        Assert.Equal("text", row.GetString(0)); Assert.Contains("100.00000000000000000000000001", row.GetString(1), StringComparison.Ordinal);
        row.Close(); command.CommandText = "SELECT count(*) FROM pragma_table_info('history_revisions') WHERE type='REAL'";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void DuplicateProvenanceIsAppendOnlyAndConflictNeedsExplicitVersionedResolution()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        HistoryBarRevision first = Bar(), duplicate = Bar(artifact: "second-archive"), correction = Bar(close: 106m);
        Assert.Equal(first.RevisionHash, duplicate.RevisionHash);
        HistoryCommitReceipt initial = writer.Commit(Batch("initial"), cancellationToken: TestContext.Current.CancellationToken);
        HistoryCommitReceipt merged = writer.Commit(Batch("duplicate", 1, [duplicate]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(merged.Generation > initial.Generation);
        HistoryBarRevision combined = Assert.Single(writer.ReadRevisions(first.Key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, combined.Sources.Count);
        Assert.Equal(first.Values, combined.Values);
        HistoryCommitReceipt conflict = writer.Commit(Batch("conflict", 2, [correction]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, writer.ReadRevisions(first.Key, cancellationToken: TestContext.Current.CancellationToken).Count);
        Assert.Equal(first.RevisionHash, Assert.Single(writer.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars).RevisionHash);
        Assert.Equal(HistoryCoverageState.Conflict, writer.ReadCoverage(conflict.CoverageId, Series, Window).State);
        long resolution = writer.Resolve(Id("resolution"), first.Key, first.RevisionHash, correction.RevisionHash, "synthetic checksum review", Origin.AddHours(3), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(resolution, writer.Resolve(Id("resolution"), first.Key, first.RevisionHash, correction.RevisionHash, "synthetic checksum review", Origin.AddHours(3), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => writer.Resolve(Id("wrong-cas"), first.Key, first.RevisionHash, correction.RevisionHash, "stale", Origin.AddHours(3), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => writer.Resolve(Id("resolution"), first.Key, first.RevisionHash, first.RevisionHash, "changed", Origin.AddHours(3), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(correction.RevisionHash, Assert.Single(writer.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars).RevisionHash);
        Assert.Equal(2, Count(writer.DatabasePath, "history_revisions"));
        Assert.Equal(3, Count(writer.DatabasePath, "history_sources"));
        Assert.Equal(1, Count(writer.DatabasePath, "history_resolutions"));
    }

    [Fact]
    public void KeysetPagesAreIndexedBoundedAndRejectMutationBetweenPages()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("page-seed", bars: Enumerable.Range(0, 17).Reverse().Select(i => Bar(i))), cancellationToken: TestContext.Current.CancellationToken);
        List<DateTimeOffset> opens = [];
        HistoryPageCursor? cursor = null;
        do
        {
            HistoryPage page = writer.ReadPage(Series, Window, 3, cursor, TestContext.Current.CancellationToken);
            Assert.InRange(page.Bars.Count, 1, 3);
            opens.AddRange(page.Bars.Select(static b => b.Key.OpenUtc)); cursor = page.Next;
        } while (cursor is not null);
        Assert.Equal(Enumerable.Range(0, 17).Select(i => Origin.AddHours(i)), opens);
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.ReadPage(Series, Window, 17, cancellationToken: TestContext.Current.CancellationToken));
        HistoryPage first = writer.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Throws<ArgumentException>(() => writer.ReadPage(Series, new(Origin, Origin.AddHours(20)), 2, first.Next, TestContext.Current.CancellationToken));
        writer.Commit(Batch("mutation", 1, [Bar(17)]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => writer.ReadPage(Series, Window, 2, first.Next, TestContext.Current.CancellationToken));
        using SqliteConnection raw = Raw(writer.DatabasePath);
        using SqliteCommand plan = raw.CreateCommand();
        plan.CommandText = "EXPLAIN QUERY PLAN SELECT open,revision FROM history_accepted WHERE series=$series AND open >= $start AND open < $end AND open > $after ORDER BY open LIMIT 4";
        plan.Parameters.AddWithValue("$series", Series.Identity); plan.Parameters.AddWithValue("$start", Origin.UtcTicks);
        plan.Parameters.AddWithValue("$end", Window.EndExclusiveUtc.UtcTicks); plan.Parameters.AddWithValue("$after", Origin.UtcTicks);
        using SqliteDataReader rows = plan.ExecuteReader();
        List<string> details = [];
        while (rows.Read()) details.Add(rows.GetString(3));
        Assert.Contains(details, d => d.Contains("SEARCH history_accepted USING PRIMARY KEY", StringComparison.Ordinal));
        Assert.DoesNotContain(details, d => d.Contains("SCAN", StringComparison.Ordinal) || d.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Fact]
    public void MarketAndIntervalIdentitiesDoNotCollideAndAccessIsFailClosed()
    {
        using HistoryStoreFixture fixture = new();
        MarketSeriesKey spot = Market(HistoryMarketProduct.Spot), fourHour = Market(interval: "4h");
        HistoryAccessPolicy grants = new([new(Series, Window), new(spot, Window), new(fourHour, Window)], []);
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, grants);
        foreach (MarketSeriesKey series in new[] { Series, spot, fourHour })
            writer.Commit(Batch("seed-" + series.Identity, bars: [Bar(series: series)], series: series, scope: series.Identity), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, Count(writer.DatabasePath, "history_revisions"));
        foreach (MarketSeriesKey series in new[] { Series, spot, fourHour })
            Assert.Equal(series, Assert.Single(writer.ReadPage(series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars).Key.Series);
        HistoryAccessPolicy excluded = new(grants.Grants, [new("BINANCE", HistoryMarketProduct.UsdMPerpetual, "BTCUSDT", new(Origin, Origin.AddHours(1)), "protected")]);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, excluded);
        Assert.Throws<InvalidOperationException>(() => reader.ReadPage(Series, Window, 1, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => reader.ReadRevisions(Bar().Key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(reader.ReadPage(spot, Window, 1, cancellationToken: TestContext.Current.CancellationToken).Bars);
        Assert.Throws<InvalidOperationException>(() => reader.ReadPage(Market(interval: "1d"), Window, 1, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void BatchSourceRangeAndSnapshotBudgetsFailWithoutAdvancingState()
    {
        using HistoryStoreFixture fixture = new();
        HistoryStorageOptions options = fixture.Configuration("bounded", batch: 2, page: 1, snapshot: 2, sources: 1);
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(options, Policy);
        Assert.Throws<ArgumentException>(() => writer.Commit(Batch("too-many", bars: [Bar(0), Bar(1), Bar(2)]), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(writer.GetCheckpoint("synthetic-import"));
        writer.Commit(Batch("first"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => writer.Commit(Batch("sources", 1, [Bar(artifact: "other")]), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(Assert.Single(writer.ReadRevisions(Bar().Key, cancellationToken: TestContext.Current.CancellationToken)).Sources);
        Assert.Equal(1, writer.GetCheckpoint("synthetic-import")!.Version);
        writer.Commit(Batch("two", 1, [Bar(1)]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => writer.Commit(Batch("three", 2, [Bar(2)]), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, writer.GetCheckpoint("synthetic-import")!.Version);
        Assert.Equal(2, Count(writer.DatabasePath, "history_accepted"));
        using CancellationTokenSource canceled = new(); canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => writer.Commit(Batch("canceled", 2), canceled.Token));
        Assert.Throws<OperationCanceledException>(() => writer.ReadPage(Series, Window, 1, cancellationToken: canceled.Token));
        Assert.Equal(2, Count(writer.DatabasePath, "history_commits"));
    }

    [Fact]
    public void EquivalentDecimalScalesRetainOneValueRevision()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("integer", bars: [Bar(close: 105m)]), cancellationToken: TestContext.Current.CancellationToken);
        writer.Commit(Batch("scaled", 1, [Bar(close: decimal.Parse("105.0000", CultureInfo.InvariantCulture), artifact: "scaled")]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(writer.ReadRevisions(Bar().Key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, Assert.Single(writer.ReadRevisions(Bar().Key, cancellationToken: TestContext.Current.CancellationToken)).Sources.Count);
    }
}
