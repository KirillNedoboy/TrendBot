using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryResolutionTests
{
    [Fact]
    public void RestPriorityRetainsBothRevisionsAndCreatesNewFrozenEvidenceEvenWhenAcceptedValueWasAlreadyRest()
    {
        using HistoryStoreFixture fixture = new(); using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        HistoryBarRevision rest = Rest(106m);
        writer.Commit(Batch("rest-first", bars: [rest]), TestContext.Current.CancellationToken);
        HistorySlice original = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
        writer.Commit(Batch("archive-later", 1, [Bar()]), TestContext.Current.CancellationToken);
        Assert.Single(writer.ReadUnresolvedConflicts(Series, Window, TestContext.Current.CancellationToken));
        HistorySourceResolutionApproval approval = new("official-rest-priority-v1", "synthetic-owner", Origin.AddHours(2));
        writer.ResolveRestConflicts(Series, Window, approval, Origin.AddHours(3), TestContext.Current.CancellationToken);
        Assert.Empty(writer.ReadUnresolvedConflicts(Series, Window, TestContext.Current.CancellationToken));
        Assert.Equal(2, writer.ReadRevisions(rest.Key, TestContext.Current.CancellationToken).Count);
        HistorySnapshotInput selected = writer.ReadSnapshotInput(writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled,
            cancellationToken: TestContext.Current.CancellationToken).DatasetId, Series, Window);
        Assert.NotEqual(original.DatasetId, selected.Slice.DatasetId);
        Assert.Equal(rest.RevisionHash, Assert.Single(selected.Slice.Bars).Revision.RevisionHash);
        Assert.Equal(2, Assert.Single(selected.Resolutions).ReviewedRevisions.Length);
        Assert.Equal(original.Identity, writer.ReadSnapshot(original.DatasetId, Series, Window).Identity);
        long generation = Count(writer.DatabasePath, "history_resolutions");
        writer.ResolveRestConflicts(Series, Window, approval, Origin.AddHours(4), TestContext.Current.CancellationToken);
        Assert.Equal(generation, Count(writer.DatabasePath, "history_resolutions"));
        Assert.Single(writer.ListEvidence("source-resolutions"));
        writer.Commit(Batch("new-unreviewed", 2, [Bar(close: 107m)]), TestContext.Current.CancellationToken);
        Assert.Single(writer.ReadUnresolvedConflicts(Series, Window, TestContext.Current.CancellationToken));
        Assert.Contains(writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).Coverage.Issues,
            i => i.Kind == HistoryCoverageIssueKind.Conflict);
        Assert.Equal(selected.Slice.Identity, writer.ReadSnapshot(selected.Slice.DatasetId, Series, Window).Identity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingRestOrMultipleRestValuesCannotBeAutomaticallyResolved(bool multipleRest)
    {
        using HistoryStoreFixture fixture = new(); using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("first", bars: [multipleRest ? Rest(105m) : Bar()]), TestContext.Current.CancellationToken);
        writer.Commit(Batch("second", 1, [multipleRest ? Rest(106m) : Bar(close: 106m)]), TestContext.Current.CancellationToken);
        if (multipleRest) writer.Commit(Batch("third", 2, [Bar(close: 104m)]), TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => writer.ResolveRestConflicts(Series, Window,
            new("official-rest-priority-v1", "synthetic-owner", Origin.AddHours(2)), Origin.AddHours(3), TestContext.Current.CancellationToken));
        Assert.Equal(0, Count(writer.DatabasePath, "history_resolutions"));
        Assert.Single(writer.ReadUnresolvedConflicts(Series, Window, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ObservedFreezeDoesNotUseResolutionBeforeItsDecisionTime()
    {
        using HistoryStoreFixture fixture = new(); using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("first"), TestContext.Current.CancellationToken);
        writer.Commit(Batch("second", 1, [Rest(106m)]), TestContext.Current.CancellationToken);
        writer.ResolveRestConflicts(Series, Window, new("official-rest-priority-v1", "synthetic-owner", Origin.AddHours(2)),
            Origin.AddHours(3), TestContext.Current.CancellationToken);
        HistorySnapshotInput before = writer.ReadSnapshotInput(writer.Freeze(Series, Window, new(new(Origin.AddHours(2)), long.MaxValue),
            HistoryAvailabilityMode.Observed, cancellationToken: TestContext.Current.CancellationToken).DatasetId, Series, Window);
        Assert.Empty(before.Resolutions); Assert.Contains(before.Slice.Coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.Conflict);
        HistorySnapshotInput after = writer.ReadSnapshotInput(writer.Freeze(Series, Window, new(new(Origin.AddHours(3)), long.MaxValue),
            HistoryAvailabilityMode.Observed, cancellationToken: TestContext.Current.CancellationToken).DatasetId, Series, Window);
        Assert.Single(after.Resolutions); Assert.DoesNotContain(after.Slice.Coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.Conflict);
    }


    [Fact]
    public void SchemaTwoReadOnlySnapshotsRemainReadableAndWriterMigrationPreservesTheirIds()
    {
        using HistoryStoreFixture fixture = new(); string dataset;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            writer.Commit(Batch("seed"), TestContext.Current.CancellationToken);
            dataset = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId;
        }
        string database = Path.Combine(fixture.Options.DataRoot, "market-history.sqlite");
        using (var raw = Raw(database)) Execute(raw, "DROP TABLE history_resolution_evidence; PRAGMA user_version=2");
        using (SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, Policy))
            Assert.Equal(105m, Assert.Single(reader.ReadSnapshot(dataset, Series, Window).Bars).Revision.Values.Close);
        using SqliteHistoryStore migrated = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        Assert.Equal(dataset, migrated.ReadSnapshot(dataset, Series, Window).DatasetId);
        Assert.Equal(0, Count(database, "history_resolution_evidence"));
    }
    private static HistoryBarRevision Rest(decimal close)
    {
        HistoryBarRevision source = Bar(close: close);
        HistorySourceReceipt old = source.Sources[0];
        HistorySourceReceipt rest = new(HistorySourceKind.Rest, "synthetic-official-rest", old.RawInterval, old.RetrievedAt,
            old.ObservedAt, old.ModeledAvailableAt, old.AvailabilityModel);
        return new(source.Key, source.Values, new([rest]), null);
    }
}
