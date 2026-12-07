using TradingBot.App.History;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class HistoryCampaignTests
{
    [Fact]
    public async Task OwnerRestPolicyPublishesReviewedDatasetAndNeverRewritesPriorSnapshot()
    {
        using Fixture fixture = new(); Clock clock = new(fixture.Config.CutoffUtc);
        RepairRest rest = new(fixture.Config.CutoffUtc.AddHours(1));
        HistoryCampaign campaign = new(fixture.Config, clock, fixture.Handler, rest);
        HistoryLibraryCatalog old = await campaign.RunAsync(TestContext.Current.CancellationToken);
        HistoryLibrarySeries item = old.Series.Single(s => s.Series.Product == HistoryMarketProduct.Spot && s.Series.Interval.Code == "1h");
        HistoryLibraryChunk oldChunk = Assert.Single(item.Chunks);
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Storage, campaign.Policy))
        {
            HistoryBarRevision original = writer.ReadPage(item.Series, oldChunk.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars[0];
            HistorySourceReceipt receipt = new(HistorySourceKind.Rest, "synthetic-official-rest", original.Sources[0].RawInterval,
                fixture.Config.CutoffUtc, fixture.Config.CutoffUtc, original.EndExclusiveUtc, "synthetic-modeled-close");
            HistoryBarRevision corrected = new(original.Key, new(100, 120, 90, 106, 2, 210, 7, 1, 105), new([receipt]), null);
            writer.Commit(new(new string('f', 64), "synthetic-correction", 0, "seed", item.Series, oldChunk.Range, new([corrected]), null),
                TestContext.Current.CancellationToken);
            Assert.Single(writer.ReadUnresolvedConflicts(item.Series, oldChunk.Range, TestContext.Current.CancellationToken));
        }
        clock.Now = fixture.Config.CutoffUtc.AddHours(1);
        HistoryCampaignAmendment approval = new("history-campaign-amendment-v1", campaign.Identity, "synthetic-rest-policy",
            fixture.Config.CutoffUtc, fixture.Config.CutoffUtc.AddMinutes(61), false, SourceResolutionPolicy: "official-rest-priority-v1");
        campaign = new(fixture.Config, clock, fixture.Handler, rest, approval);
        HistoryLibraryCatalog reviewed = await campaign.RefreshAsync(TestContext.Current.CancellationToken);
        HistoryLibrarySeries selected = reviewed.Series.Single(s => s.Series == item.Series);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        HistorySnapshotInput current = reader.ReadSnapshotInput(selected.Chunks[0].DatasetId, item.Series, selected.Chunks[0].Range);
        Assert.Equal(106m, current.Slice.Bars[0].Revision.Values.Close);
        Assert.Equal(105m, reader.ReadSnapshot(oldChunk.DatasetId, item.Series, oldChunk.Range).Bars[0].Revision.Values.Close);
        Assert.NotEqual(oldChunk.DatasetId, current.Slice.DatasetId); Assert.Single(current.Resolutions);
        Assert.Empty(reader.ReadUnresolvedConflicts(item.Series, oldChunk.Range, TestContext.Current.CancellationToken));
        Assert.Equal(2, reader.ReadRevisions(current.Slice.Bars[0].Revision.Key, TestContext.Current.CancellationToken).Count);
        Assert.Contains(reviewed.QualityEvidence, file => file.StartsWith("source-resolutions/", StringComparison.Ordinal));
    }
}
