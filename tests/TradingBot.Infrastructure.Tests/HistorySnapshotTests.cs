using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistorySnapshotTests
{
    [Fact]
    public void FrozenInputsPinsAndExportSurviveCorrectionResolutionAndReopen()
    {
        using HistoryStoreFixture fixture = new();
        HistorySlice first, second;
        string exported;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            writer.Commit(Batch("initial", bars: [Bar(0), Bar(1)]), cancellationToken: TestContext.Current.CancellationToken);
            first = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(first.DatasetId, writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId);
            exported = writer.ExportSnapshot(first.DatasetId, Series, Window, cancellationToken: TestContext.Current.CancellationToken);
            string bytes = File.ReadAllText(exported);
            Assert.Equal(exported, writer.ExportSnapshot(first.DatasetId, Series, Window, cancellationToken: TestContext.Current.CancellationToken));
            writer.Commit(Batch("correct", 1, [Bar(close: 106m)]), cancellationToken: TestContext.Current.CancellationToken);
            writer.Resolve(Id("review"), Bar().Key, Bar().RevisionHash, Bar(close: 106m).RevisionHash, "synthetic correction accepted", Origin.AddHours(3), cancellationToken: TestContext.Current.CancellationToken);
            second = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotEqual(first.DatasetId, second.DatasetId);
            Assert.Equal(105m, writer.ReadSnapshot(first.DatasetId, Series, Window).Bars[0].Revision.Values.Close);
            Assert.Equal(106m, second.Bars[0].Revision.Values.Close);
            Assert.DoesNotContain(second.Coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.Conflict);
            Assert.Single(writer.ReadSnapshotInput(second.DatasetId, Series, Window).Resolutions);
            Assert.Equal(bytes, File.ReadAllText(exported));
            Assert.Equal(first.Identity, writer.ReadExport(first.DatasetId, Series, Window).Identity);
            Assert.Equal(4, Count(writer.DatabasePath, "history_snapshot_pins"));
        }
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, Policy);
        Assert.Equal(first.Identity, reader.ReadSnapshot(first.DatasetId, Series, Window).Identity);
        Assert.Equal(second.Identity, reader.ReadSnapshot(second.DatasetId, Series, Window).Identity);
        Assert.Equal(first.Identity, reader.ReadExport(first.DatasetId, Series, Window).Identity);
    }

    [Fact]
    public void CausalCutStripsFutureRowsReceiptsAndConflictKnowledge()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed", bars: [Bar(0), Bar(1)]), cancellationToken: TestContext.Current.CancellationToken);
        CausalEventCursor cut = new(new(Origin.AddMinutes(90)), 1);
        HistorySlice before = writer.Freeze(Series, Window, cut, HistoryAvailabilityMode.Observed, cancellationToken: TestContext.Current.CancellationToken);
        writer.Commit(Batch("future-provenance", 1, [Bar(artifact: "late", availableAt: Origin.AddHours(5))]), cancellationToken: TestContext.Current.CancellationToken);
        writer.Commit(Batch("future-conflict", 2, [Bar(close: 106m, availableAt: Origin.AddHours(5))]), cancellationToken: TestContext.Current.CancellationToken);
        HistorySlice after = writer.Freeze(Series, Window, cut, HistoryAvailabilityMode.Observed, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(before.DatasetId, after.DatasetId);
        HistoryBarObservation bar = Assert.Single(after.Bars);
        Assert.Single(bar.Revision.Sources);
        Assert.Equal(1, bar.StableSequence);
        Assert.DoesNotContain(after.Coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.Conflict);
        Assert.Contains(writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Observed, cancellationToken: TestContext.Current.CancellationToken).Coverage.Issues,
            i => i.Kind == HistoryCoverageIssueKind.Conflict);
        HistorySlice empty = writer.Freeze(Series, Window, new(new(Origin), long.MaxValue), HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(empty.Bars); Assert.Equal(HistoryCoverageState.Unknown, empty.Coverage.State);
    }

    [Fact]
    public void PersistedPolicyCannotAuthorizeCurrentSnapshotExportOrParentReads()
    {
        using HistoryStoreFixture fixture = new();
        string id;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy))
        {
            writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken); id = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId;
            writer.ExportSnapshot(id, Series, Window, cancellationToken: TestContext.Current.CancellationToken);
        }
        using SqliteHistoryStore denied = SqliteHistoryStore.OpenWriter(fixture.Options, new([], []));
        Assert.Throws<InvalidOperationException>(() => denied.ReadSnapshot(id, Series, Window));
        Assert.Throws<InvalidOperationException>(() => denied.ReadExport(id, Series, Window));
        Assert.Throws<InvalidOperationException>(() => denied.ExportSnapshot(id, Series, Window, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<InvalidOperationException>(() => denied.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CorruptExportsAndSnapshotPinsFailWithoutOverwritingEvidence()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        HistorySlice frozen = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
        string export = writer.ExportSnapshot(frozen.DatasetId, Series, Window, cancellationToken: TestContext.Current.CancellationToken);
        string tampered = File.ReadAllText(export).Replace("105", "106", StringComparison.Ordinal);
        File.WriteAllText(export, tampered);
        Assert.Throws<InvalidDataException>(() => writer.ReadExport(frozen.DatasetId, Series, Window));
        Assert.Throws<InvalidDataException>(() => writer.ExportSnapshot(frozen.DatasetId, Series, Window, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(tampered, File.ReadAllText(export));
        writer.Commit(Batch("correction", 1, [Bar(close: 106m)]), TestContext.Current.CancellationToken);
        using SqliteConnection raw = Raw(writer.DatabasePath);
        Execute(raw, "UPDATE history_snapshot_pins SET revision='" + Bar(close: 106m).RevisionHash + "'");
        Assert.Throws<InvalidDataException>(() => writer.ReadSnapshot(frozen.DatasetId, Series, Window));
        Execute(raw, "DELETE FROM history_snapshot_pins");
        Assert.Throws<InvalidDataException>(() => writer.ReadSnapshot(frozen.DatasetId, Series, Window));
    }

    [Fact]
    public void DerivedRevisionsRequireExistingPinnedParentInputsAndPermissions()
    {
        using HistoryStoreFixture fixture = new();
        MarketSeriesKey derivedSeries = Market(interval: "4h", kind: HistorySeriesKind.Derived);
        HistoryAccessPolicy both = new([new(Series, Window), new(derivedSeries, Window)], []);
        HistoryBarRevision derived;
        string dataset;
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, both))
        {
            writer.Commit(Batch("parent", bars: Enumerable.Range(0, 4).Select(i => Bar(i))), cancellationToken: TestContext.Current.CancellationToken);
            HistorySlice parent = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken);
            HistoryDerivation lineage = new(parent.DatasetId, Series, new(parent.Bars.Select(static b =>
                new HistoryParentRevision(b.Revision.Key.OpenUtc, b.Revision.RevisionHash, b.StableSequence, b.Revision.AvailableAt(HistoryAvailabilityMode.Modeled)!.Value))),
                "synthetic-aggregate-v1", HistoryAvailabilityMode.Modeled, null);
            derived = new(new(derivedSeries, Origin), Bar().Values, new([]), lineage);
            HistoryDerivation wrongClock = new(parent.DatasetId, Series, lineage.Parents, lineage.AggregationVersion, HistoryAvailabilityMode.Observed, null);
            HistoryBarRevision mixedMode = new(derived.Key, derived.Values, new([]), wrongClock);
            Assert.Throws<InvalidOperationException>(() => writer.Commit(Batch("mixed-clock", bars: [mixedMode], series: derivedSeries, scope: "derived"),
                TestContext.Current.CancellationToken));
            writer.Commit(Batch("derived", bars: [derived], series: derivedSeries, scope: "derived"), cancellationToken: TestContext.Current.CancellationToken);
            dataset = writer.Freeze(derivedSeries, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId;
            Assert.Equal(1, Count(writer.DatabasePath, "history_snapshot_dependencies"));
            Assert.Equal(lineage, Assert.Single(writer.ReadSnapshot(dataset, derivedSeries, Window).Bars).Revision.Derivation);
        }
        using (SqliteHistoryStore denied = SqliteHistoryStore.OpenWriter(fixture.Options, new([new(derivedSeries, Window)], [])))
        {
            Assert.Throws<InvalidOperationException>(() => denied.Commit(Batch("no-parent-access", 1, [derived], derivedSeries, scope: "derived"), cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(dataset, denied.ReadSnapshot(dataset, derivedSeries, Window).DatasetId);
        }
        HistoryDerivation missing = new(Id("missing-parent"), Series, derived.Derivation!.Parents, "synthetic-aggregate-v1", HistoryAvailabilityMode.Modeled, null);
        HistoryBarRevision invalid = new(derived.Key, derived.Values, new([]), missing);
        using SqliteHistoryStore allowed = SqliteHistoryStore.OpenWriter(fixture.Options, both);
        Assert.Throws<KeyNotFoundException>(() => allowed.Commit(Batch("missing", 1, [invalid], derivedSeries, scope: "derived"), cancellationToken: TestContext.Current.CancellationToken));
        using SqliteConnection raw = Raw(allowed.DatabasePath);
        Execute(raw, "DELETE FROM history_snapshot_dependencies");
        Assert.Throws<InvalidDataException>(() => allowed.ReadSnapshot(dataset, derivedSeries, Window));
    }

    [Fact]
    public void ListingEvidenceAndSnapshotBudgetRemainExplicit()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        HistoryListingEvidence listing = new(Series, Origin.AddHours(2), "synthetic-listing");
        writer.Commit(Batch("listed", bars: [Bar(2)]) with { Listing = listing }, cancellationToken: TestContext.Current.CancellationToken);
        HistorySlice frozen = writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, listing, TestContext.Current.CancellationToken);
        Assert.Equal(22, frozen.Coverage.ExpectedBars);
        Assert.Contains(frozen.Coverage.Issues, i => i.Kind == HistoryCoverageIssueKind.NotApplicable);
        Assert.Equal(listing, writer.ReadSnapshot(frozen.DatasetId, Series, Window).Listing);
        using CancellationTokenSource canceled = new(); canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => writer.Freeze(Series, Window, Cut, HistoryAvailabilityMode.Modeled, cancellationToken: canceled.Token));
        Assert.Throws<OperationCanceledException>(() => writer.ExportSnapshot(frozen.DatasetId, Series, Window, canceled.Token));
    }
}
