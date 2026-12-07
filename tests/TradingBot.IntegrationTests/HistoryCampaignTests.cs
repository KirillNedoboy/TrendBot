using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.App.History;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class HistoryCampaignTests
{
    [Fact]
    public async Task CampaignImportsAllNativeProductsAtFixedCutoffAndReopensWithoutNetwork()
    {
        using Fixture fixture = new();
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler, new DenyRest());
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, catalog.Series.Length); Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        Assert.All(catalog.Series, s => Assert.Equal(HistoryCoverageState.Complete, s.Coverage));
        Assert.Equal(new long[] { 2, 1, 2, 1 }, catalog.Series.Select(s => s.ActualBars));
        Assert.Equal(8, fixture.Requests);
        HistoryLibraryCatalog reopened = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(catalog.LibraryId, reopened.LibraryId); Assert.Equal(8, fixture.Requests);
        Assert.True(File.Exists(Path.Combine(fixture.Config.DataRoot, "catalog.json")));
        Assert.Single(Directory.GetFiles(Path.Combine(fixture.Config.DataRoot, "catalog-revisions")));
    }

    [Fact]
    public async Task GlobalReservationRefusesWorkBeforeHttpWhenBudgetCannotCoverTheArtifact()
    {
        using Fixture fixture = new();
        HistoryCampaign campaign = new(fixture.Config with { MaximumRequests = 1 }, new Clock(fixture.Config.CutoffUtc), fixture.Handler, new DenyRest());
        await Assert.ThrowsAsync<IOException>(() => campaign.RunAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, fixture.Requests); Assert.False(File.Exists(Path.Combine(fixture.Config.DataRoot, "catalog.json")));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        HistoryCampaignProgress progress = CoreJsonSerializer.Deserialize<HistoryCampaignProgress>(reader.GetCheckpoint("campaign:" + campaign.Identity)!.Cursor);
        Assert.Equal("Failed", progress.State); Assert.Equal(0, progress.ReservedRequests);
    }

    [Fact]
    public async Task MissingMonthlyArchiveUsesBoundedRestWithoutAListingInference()
    {
        using Fixture fixture = new() { MissingArchives = true };
        RepairRest rest = new(fixture.Config.CutoffUtc);
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler, rest);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        Assert.Equal(4, fixture.Requests); Assert.Equal(12, rest.Requests);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        Assert.All(catalog.Series, s => Assert.All(reader.ReadPage(s.Series, new(s.FirstAvailableOpenUtc, s.ClosedThroughUtc), 10,
            cancellationToken: TestContext.Current.CancellationToken).Bars, bar => Assert.Equal(HistorySourceKind.Rest, Assert.Single(bar.Sources).Kind)));
    }

    [Fact]
    public async Task InvalidArchiveClockIsRetainedAsEvidenceAndRestRepairKeepsNativeBoundaries()
    {
        using Fixture fixture = new() { BadArchiveClock = true };
        RepairRest rest = new(fixture.Config.CutoffUtc);
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler, rest);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, catalog.QualityEvidence.Count(p => p.StartsWith("archive-rejections/", StringComparison.Ordinal)));
        Assert.Equal(2, catalog.QualityEvidence.Count(p => p.StartsWith("archive-quality/", StringComparison.Ordinal)));
        Assert.Equal(6, rest.Requests);
        Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        foreach (HistoryLibrarySeries item in catalog.Series.Where(s => s.Series.Interval.Code == "1h"))
            Assert.All(reader.ReadPage(item.Series, new(item.FirstAvailableOpenUtc, item.ClosedThroughUtc), 10,
                cancellationToken: TestContext.Current.CancellationToken).Bars, bar =>
                Assert.Equal(3600000, bar.Sources[0].RawInterval.InclusiveClose - bar.Sources[0].RawInterval.Open + 1));
        foreach (string receipt in catalog.QualityEvidence.Where(p => p.StartsWith("archive-rejections/", StringComparison.Ordinal)))
        {
            HistoryArchiveRejection rejected = CoreJsonSerializer.Deserialize<HistoryArchiveRejection>(
                File.ReadAllText(Path.Combine(fixture.Config.DataRoot, receipt)));
            Assert.Equal(3600001, rejected.Fault.RawInclusiveClose - rejected.Fault.RawOpen + 1);
            Assert.True(File.Exists(Path.Combine(fixture.Config.DataRoot, "archive-cache", rejected.Sha256 + ".zip")));
        }
    }

    [Fact]
    public async Task RepairLargerThanOneAtomicBatchRemainsContiguousAndComplete()
    {
        using Fixture fixture = new(new(2024, 1, 20, 0, 0, 0, TimeSpan.Zero)) { BadArchiveClock = true };
        RepairRest rest = new(fixture.Config.CutoffUtc);
        HistoryCampaign campaign = new(fixture.Config with { MaximumRequests = 40 },
            new Clock(fixture.Config.CutoffUtc), fixture.Handler, rest);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        Assert.Equal(600, catalog.Series.Sum(s => s.ActualBars));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        foreach (HistoryLibrarySeries item in catalog.Series.Where(s => s.Series.Interval.Code == "1h"))
        {
            HistoryPage page = reader.ReadPage(item.Series, new(item.FirstAvailableOpenUtc, item.ClosedThroughUtc), 1024,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(288, page.Bars.Count);
            Assert.Equal(288, page.Bars.Select(b => b.Key.OpenUtc).Distinct().Count());
        }
    }

    [Fact]
    public async Task ApprovedUnavailableSourceRowsRemainPartialWithDurableEvidenceAndNoSyntheticBars()
    {
        using Fixture fixture = new() { MissingArchives = true };
        RepairRest rest = new(fixture.Config.CutoffUtc) { OmitFirstHourly = true };
        Clock clock = new(fixture.Config.CutoffUtc);
        HistoryCampaign initial = new(fixture.Config, clock, fixture.Handler, rest);
        HistoryCampaignAmendment approval = new("history-campaign-amendment-v1", initial.Identity, "synthetic-gap-approval",
            fixture.Config.CutoffUtc, fixture.Config.CutoffUtc.AddMinutes(2), true);
        HistoryCampaign campaign = new(fixture.Config, clock, fixture.Handler, rest, approval);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal("AcquisitionCompleteWithSourceGaps", catalog.State);
        Assert.All(catalog.Series.Where(s => s.Series.Interval.Code == "1h"), s =>
        { Assert.Equal(2, s.ExpectedBars); Assert.Equal(1, s.ActualBars); Assert.Equal(HistoryCoverageState.Partial, s.Coverage); });
        Assert.Equal(2, catalog.QualityEvidence.Length);
        using (SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy))
        {
            foreach (HistoryLibrarySeries item in catalog.Series.Where(s => s.Series.Interval.Code == "1h"))
            {
                HistoryLibraryChunk chunk = Assert.Single(item.Chunks);
                HistorySlice slice = reader.ReadSnapshot(chunk.DatasetId, item.Series, chunk.Range);
                Assert.Single(slice.Bars); Assert.Equal(HistoryCoverageState.Partial, slice.Coverage.State);
            }
            Assert.All(catalog.QualityEvidence, file =>
            {
                HistoryRestQualityReceipt receipt = CoreJsonSerializer.Deserialize<HistoryRestQualityReceipt>(reader.ReadEvidence(file));
                Assert.Equal("source-returned-no-row", Assert.Single(receipt.Issues).Code);
            });
        }
        int requests = rest.Requests;
        await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(requests, rest.Requests);
    }

    [Fact]
    public async Task UnapprovedSourceGapsRetainEvidenceButCannotCertifyCompletion()
    {
        using Fixture fixture = new() { MissingArchives = true };
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler,
            new RepairRest(fixture.Config.CutoffUtc) { OmitFirstHourly = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => campaign.RunAsync(TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(fixture.Config.DataRoot, "catalog.json")));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        Assert.Single(reader.ListEvidence("rest-quality"));
    }

    [Fact]
    public async Task EntirelyAbsentRepairSegmentCanFinishOnlyWithEvidenceForEveryExpectedOpen()
    {
        using Fixture fixture = new() { MissingArchives = true };
        Clock clock = new(fixture.Config.CutoffUtc);
        RepairRest rest = new(fixture.Config.CutoffUtc) { OmitAllHourly = true };
        HistoryCampaign initial = new(fixture.Config, clock, fixture.Handler, rest);
        HistoryCampaignAmendment approval = new("history-campaign-amendment-v1", initial.Identity, "synthetic-gap-approval",
            fixture.Config.CutoffUtc, fixture.Config.CutoffUtc.AddMinutes(2), true);
        HistoryCampaign campaign = new(fixture.Config, clock, fixture.Handler, rest, approval);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.All(catalog.Series.Where(s => s.Series.Interval.Code == "1h"), s => Assert.Equal(0, s.ActualBars));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        foreach (HistoryLibrarySeries item in catalog.Series.Where(s => s.Series.Interval.Code == "1h"))
        {
            HistoryLibraryChunk chunk = Assert.Single(item.Chunks);
            Assert.Empty(reader.ReadSnapshot(chunk.DatasetId, item.Series, chunk.Range).Bars);
        }
        Assert.All(reader.ListEvidence("rest-quality"), file =>
            Assert.All(CoreJsonSerializer.Deserialize<HistoryRestQualityReceipt>(reader.ReadEvidence(file)).Issues,
                issue => Assert.Equal("source-returned-no-row", issue.Code)));
    }

    [Fact]
    public async Task ArchiveCloseBeforeOpenIsQuarantinedAndIndependentlyRepairedWithoutNormalization()
    {
        using Fixture fixture = new() { BadArchiveCloseBeforeOpen = true };
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler,
            new RepairRest(fixture.Config.CutoffUtc));
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        Assert.All(catalog.QualityEvidence.Where(p => p.StartsWith("archive-rejections/", StringComparison.Ordinal)), file =>
        {
            HistoryArchiveRejection receipt = CoreJsonSerializer.Deserialize<HistoryArchiveRejection>(reader.ReadEvidence(file));
            Assert.Equal("raw-close-before-open", receipt.Fault.Reason);
            Assert.True(receipt.Fault.RawInclusiveClose < receipt.Fault.RawOpen);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidArchivedCandleSurvivesAnotherBadClockWhenRestHasNoValidRowForIt(bool badOpen)
    {
        using Fixture fixture = new() { BadArchiveClock = !badOpen, BadArchiveOpen = badOpen };
        RepairRest rest = new(fixture.Config.CutoffUtc) { OmitHour = 23 };
        HistoryCampaign campaign = new(fixture.Config, new Clock(fixture.Config.CutoffUtc), fixture.Handler, rest);
        HistoryLibraryCatalog catalog = await campaign.RunAsync(TestContext.Current.CancellationToken);
        Assert.All(catalog.Series, s => Assert.Equal(s.ExpectedBars, s.ActualBars));
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, campaign.Policy);
        foreach (HistoryLibrarySeries item in catalog.Series.Where(s => s.Series.Interval.Code == "1h"))
        {
            HistoryBarRevision validArchive = reader.ReadPage(item.Series, new(item.FirstAvailableOpenUtc, item.ClosedThroughUtc), 10,
                cancellationToken: TestContext.Current.CancellationToken).Bars.Single(b => b.Key.OpenUtc.Hour == 23);
            Assert.Equal(HistorySourceKind.Archive, Assert.Single(validArchive.Sources).Kind);
            Assert.Equal(3600000, validArchive.Sources[0].RawInterval.InclusiveClose - validArchive.Sources[0].RawInterval.Open + 1);
        }
        Assert.All(catalog.QualityEvidence.Where(p => p.StartsWith("archive-quality/", StringComparison.Ordinal)), file =>
        {
            HistoryArchiveRecoveryReceipt receipt = CoreJsonSerializer.Deserialize<HistoryArchiveRecoveryReceipt>(reader.ReadEvidence(file));
            Assert.Equal(1, receipt.ValidRows);
            Assert.Equal(badOpen ? "native-open-boundary" : "native-close-boundary", Assert.Single(receipt.RejectedRows).Reason);
        });
    }

    [Fact]
    public async Task OwnerAmendmentRetainsCampaignIdentitySpentCountersAndOriginalStart()
    {
        using Fixture fixture = new();
        Clock clock = new(fixture.Config.CutoffUtc.AddDays(2).AddHours(6));
        HistoryCampaign initial = new(fixture.Config, clock, fixture.Handler, new DenyRest());
        string scope = "campaign:" + initial.Identity;
        DateTimeOffset started = fixture.Config.CutoffUtc.AddMinutes(-10);
        HistoryCampaignProgress saved = new("history-campaign-progress-v1", initial.Identity, "Failed", started,
            0, 20, 31L * 1024 * 1024, 1, "synthetic-crash");
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Storage, initial.Policy))
        {
            MarketSeriesKey series = initial.Policy.Grants.First(g => g.Series.Interval.Code == "1h").Series;
            DateTimeOffset open = fixture.Config.Sources[0].FirstAvailableHourlyUtc;
            writer.Commit(new(new string('e', 64), scope, 0, CoreJsonSerializer.Serialize(saved), series,
                new(open, open.AddHours(1)), new([]), null), TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAsync<IOException>(() => initial.RunAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, fixture.Requests);
        HistoryCampaignAmendment approval = new("history-campaign-amendment-v1", initial.Identity, "synthetic-resume-approval",
            clock.Now, clock.Now.AddMinutes(30), false, 64L * 1024 * 1024, 28,
            new(clock.Now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero));
        HistoryCampaign resumed = new(fixture.Config, clock, fixture.Handler, new DenyRest(), approval);
        await resumed.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(initial.Identity, resumed.Identity);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Storage, initial.Policy);
        HistoryCampaignProgress completed = CoreJsonSerializer.Deserialize<HistoryCampaignProgress>(reader.GetCheckpoint(scope)!.Cursor);
        Assert.Equal(started, completed.StartedAt); Assert.Equal(28, completed.ReservedRequests);
        Assert.True(completed.ReservedNetworkBytes >= saved.ReservedNetworkBytes);
        Assert.Equal("Completed", completed.State);
    }

    [Fact]
    public async Task AcceptedImportRefreshesClosedTailWithOverlapAndReusesPinnedHistoricalMonths()
    {
        using Fixture fixture = new(); Clock clock = new(fixture.Config.CutoffUtc);
        RepairRest rest = new(fixture.Config.CutoffUtc.AddHours(1));
        HistoryCampaign campaign = new(fixture.Config, clock, fixture.Handler, rest);
        HistoryLibraryCatalog imported = await campaign.RunAsync(TestContext.Current.CancellationToken);
        clock.Now = fixture.Config.CutoffUtc.AddHours(1);
        HistoryCampaignAmendment approval = new("history-campaign-amendment-v1", campaign.Identity, "synthetic-tail-time-approval",
            fixture.Config.CutoffUtc, fixture.Config.CutoffUtc.AddMinutes(61), false);
        campaign = new(fixture.Config, clock, fixture.Handler, rest, approval);
        HistoryLibraryCatalog refreshed = await campaign.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(8, fixture.Requests); Assert.Equal(6, rest.Requests);
        foreach (HistoryLibrarySeries item in refreshed.Series)
        {
            HistoryLibrarySeries before = imported.Series.Single(s => s.Series == item.Series);
            Assert.Equal(item.ExpectedBars, item.ActualBars);
            Assert.Equal(before.Chunks[0].DatasetId, item.Chunks[0].DatasetId);
            Assert.Equal(item.Series.Interval.Floor(clock.Now), item.ClosedThroughUtc);
        }
        Assert.Equal(8, refreshed.Series.Sum(s => s.ActualBars));
        int requests = rest.Requests;
        await campaign.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(requests, rest.Requests);
        Assert.NotEqual(imported.ImmutablePath(), refreshed.ImmutablePath());
        Assert.True(File.Exists(imported.ImmutablePath()));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string workspace = Path.Combine(Path.GetTempPath(), "trendbot-mi04-campaign-" + Guid.NewGuid().ToString("N"));
        internal HistoryCampaignConfiguration Config { get; }
        internal HistoryStorageOptions Storage => new(Config.DataRoot, Config.RepositoryRoot, Config.MaximumDatabaseBytes, 0, 128, 1024, 4096, 32, 65536, 8 * 1024 * 1024);
        internal int Requests { get; private set; }
        internal bool MissingArchives { get; init; }
        internal bool BadArchiveClock { get; init; }
        internal bool BadArchiveCloseBeforeOpen { get; init; }
        internal bool BadArchiveOpen { get; init; }
        internal Fixture(DateTimeOffset? firstAvailable = null)
        {
            string repository = Path.Combine(workspace, "repository"); Directory.CreateDirectory(repository);
            DateTimeOffset first = firstAvailable ?? new(2024, 1, 31, 22, 0, 0, TimeSpan.Zero);
            Config = new("history-campaign-v1", "BTCUSDT", Path.Combine(workspace, "library"), repository,
                "synthetic-owner-approval", first, "synthetic-terms", true, new(2024, 2, 1, 0, 0, 0, TimeSpan.Zero),
                [new(HistoryMarketProduct.Spot, first, new string('a', 64)), new(HistoryMarketProduct.UsdMPerpetual, first, new string('b', 64))],
                8 * 1024 * 1024, 32 * 1024 * 1024, 0, 20, 32 * 1024 * 1024, TimeSpan.FromMinutes(1));
        }
        internal HttpMessageHandler Handler() => new ArchiveHandler(this);
        public void Dispose() => Directory.Delete(workspace, recursive: true);

        private sealed class ArchiveHandler(Fixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                fixture.Requests++;
                if (fixture.MissingArchives) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
                string path = request.RequestUri!.AbsolutePath;
                string archive = Path.GetFileName(path.Replace(".CHECKSUM", string.Empty, StringComparison.Ordinal));
                bool hourly = archive.Contains("-1h-", StringComparison.Ordinal);
                DateTimeOffset start = hourly ? fixture.Config.Sources[0].FirstAvailableHourlyUtc
                    : new(fixture.Config.Sources[0].FirstAvailableHourlyUtc.UtcDateTime.Date, TimeSpan.Zero);
                string csvName = archive[..^4] + ".csv";
                using MemoryStream payload = new();
                using (ZipArchive zip = new(payload, ZipArchiveMode.Create, leaveOpen: true))
                {
                    ZipArchiveEntry entry = zip.CreateEntry(csvName);
                    entry.LastWriteTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using StreamWriter csv = new(entry.Open(), new UTF8Encoding(false));
                    for (int i = 0; i < (hourly ? 2 : 1); i++)
                    {
                        DateTimeOffset open = start.AddHours(hourly ? i : 0), end = hourly ? open.AddHours(1) : open.AddDays(1);
                        long close = end.ToUnixTimeMilliseconds() - (fixture.BadArchiveClock && hourly && i == 0 ? 0 : 1);
                        if (fixture.BadArchiveCloseBeforeOpen && hourly && i == 0) close = open.ToUnixTimeMilliseconds() - 1;
                        if (fixture.BadArchiveOpen && hourly && i == 0) { open = open.AddMilliseconds(789); close += 789; }
                        csv.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{open.ToUnixTimeMilliseconds()},100,120,90,105,2,{close},210,7,1,105,0"));
                    }
                }
                byte[] bytes = payload.ToArray();
                HttpContent content = path.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                    ? new StringContent(Convert.ToHexStringLower(SHA256.HashData(bytes)) + "  " + archive)
                    : new ByteArrayContent(bytes);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
            }
        }
    }
    private sealed class RepairRest(DateTimeOffset now) : IHistoryPublicSource
    {
        internal int Requests { get; private set; }
        internal bool OmitFirstHourly { get; init; }
        internal bool OmitAllHourly { get; init; }
        internal int? OmitHour { get; init; }
        public Task<HistoryRestPage> GetClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken)
        {
            Requests++;
            List<HistoryBarRevision> bars = [];
            for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = series.Interval.EndExclusive(open))
            {
                DateTimeOffset end = series.Interval.EndExclusive(open);
                HistorySourceReceipt receipt = new(HistorySourceKind.Rest, "synthetic-rest", new(open.ToUnixTimeMilliseconds(),
                    end.ToUnixTimeMilliseconds() - 1, HistoryTimestampUnit.Milliseconds), now, now, end, "synthetic-modeled-close");
                bars.Add(new(new(series, open), new(100, 120, 90, 105, 2, 210, 7, 1, 105), new([receipt]), null));
            }
            List<HistoryRestIssue> issues = [];
            if (OmitHour is { } omitted && series.Interval.Code == "1h")
                foreach (HistoryBarRevision absent in bars.Where(b => b.Key.OpenUtc.Hour == omitted).ToArray())
                { bars.Remove(absent); issues.Add(new(absent.Key.OpenUtc, "source-returned-no-row", null)); }
            if (OmitAllHourly && series.Interval.Code == "1h")
            {
                issues.AddRange(bars.Select(b => new HistoryRestIssue(b.Key.OpenUtc, "source-returned-no-row", null)));
                bars.Clear();
            }
            if (OmitFirstHourly && series.Interval.Code == "1h"
                && range.StartUtc.Hour == 22)
            {
                bars.RemoveAt(0); issues.Add(new(range.StartUtc, "source-returned-no-row", null));
            }
            return Task.FromResult(new HistoryRestPage(bars, "synthetic-rest", now, issues));
        }
        public Task<IHistoryKlineSession> ConnectAsync(MarketSeriesKey series, CancellationToken cancellationToken) => throw new InvalidOperationException("No live subscription in a historical campaign.");
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class DenyRest : IHistoryPublicSource
    {
        public Task<HistoryRestPage> GetClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken) => throw new InvalidOperationException("Complete archives must not use REST.");
        public Task<IHistoryKlineSession> ConnectAsync(MarketSeriesKey series, CancellationToken cancellationToken) => throw new InvalidOperationException("Fixed historical campaign must not open WS.");
    }
}
