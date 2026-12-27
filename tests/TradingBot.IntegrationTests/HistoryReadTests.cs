using System.Security.Cryptography;
using System.Text;
using TradingBot.App.History;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class HistoryReadTests
{
    private static readonly DateTimeOffset Start = new(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddMonths(1);
    private static readonly string[] NativeIntervals = ["1h", "1d"];
    private static readonly string[] GrantedIntervals = ["1h", "1d", "4h", "1w", "1M"];

    [Fact]
    public void NativeKeysetPagesReadPinnedRowsOnceAndRejectStaleCatalogTokens()
    {
        using Fixture fixture = new();
        HistoryReadRequest request = fixture.Request("1h", 128);
        List<HistoryReadBar> result = [];
        do
        {
            HistoryReadResponse page = HistoryReadService.Read(fixture.Catalog, request, TestContext.Current.CancellationToken);
            result.AddRange(page.Bars);
            if (page.NextAfterOpenUtc is null) break;
            request = request with { AfterOpenUtc = page.NextAfterOpenUtc, ExpectedCatalogId = page.CatalogId };
        } while (true);
        Assert.Equal(696, result.Count); Assert.Equal(696, result.Select(b => b.OpenUtc).Distinct().Count());
        Assert.Equal(Start, result[0].OpenUtc); Assert.Equal(End, result[^1].EndExclusiveUtc);
        Assert.Throws<InvalidOperationException>(() => HistoryReadService.Read(fixture.Catalog, request with { ExpectedCatalogId = new string('f', 64) }, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("4h", 174)]
    [InlineData("1w", 3)]
    [InlineData("1M", 1)]
    public void CalendarDerivedRowsKeepExactVolumeAndParentIdentityWithoutIncompletePrefixes(string interval, int count)
    {
        using Fixture fixture = new();
        HistoryReadRequest request = fixture.Request(interval, 512);
        HistoryReadResponse result = HistoryReadService.Read(fixture.Catalog, request, TestContext.Current.CancellationToken);
        Assert.Equal(count, result.Bars.Length);
        Assert.All(result.Bars, bar =>
        {
            Assert.NotNull(bar.ParentDatasetId);
            Assert.Equal((decimal)(bar.EndExclusiveUtc - bar.OpenUtc).TotalHours * 2, bar.Values.Volume);
            Assert.True(bar.EndExclusiveUtc <= End); Assert.True(bar.AvailableAt <= End);
        });
        if (interval == "1w") Assert.Contains("incomplete-or-unavailable-calendar-parents", result.QualityReasons);
    }

    [Fact]
    public void RewindAndObservedCutsNeverExposeFutureOrLateReceiptsAndPinnedReadSurvivesNewData()
    {
        using Fixture fixture = new();
        HistoryReadRequest request = fixture.Request("1h", 128) with { AsOfUtc = Start.AddHours(3) };
        HistoryReadResponse before = HistoryReadService.Read(fixture.Catalog, request, TestContext.Current.CancellationToken);
        Assert.Equal(3, before.Bars.Length); Assert.All(before.Bars, b => Assert.True(b.EndExclusiveUtc <= request.AsOfUtc));
        HistoryReadResponse rewind = HistoryReadService.Read(fixture.Catalog, request with { AsOfUtc = Start.AddHours(1) }, TestContext.Current.CancellationToken);
        Assert.Single(rewind.Bars);
        Assert.Empty(HistoryReadService.Read(fixture.Catalog, request with { AvailabilityMode = HistoryAvailabilityMode.Observed }, TestContext.Current.CancellationToken).Bars);
        fixture.AppendAfterCut();
        Assert.Equal(CoreJsonSerializer.Serialize(before), CoreJsonSerializer.Serialize(HistoryReadService.Read(fixture.Catalog, request, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void MissingParentNeverProducesSyntheticDerivedCandleAndExcludedReadFailsBeforeStoreAccess()
    {
        using Fixture fixture = new(omitHour: 1);
        HistoryReadResponse result = HistoryReadService.Read(fixture.Catalog,
            fixture.Request("4h", 512) with { AsOfUtc = Start.AddHours(4) }, TestContext.Current.CancellationToken);
        Assert.Empty(result.Bars); Assert.Contains("incomplete-or-unavailable-calendar-parents", result.QualityReasons);
        Assert.Equal(new HistoryTimeRange(Start, Start.AddHours(4)), Assert.Single(result.Gaps).Range);
        HistoryReadRequest denied = fixture.Request("1h", 128) with { Range = new(Start.AddYears(-1), Start) };
        Assert.Throws<InvalidOperationException>(() => HistoryReadService.Read(fixture.Catalog, denied, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task QueryProtocolRejectsTruncationAndUnsupportedVersionsWithoutFallback()
    {
        using Fixture fixture = new();
        string path = fixture.Catalog.Publish();
        string request = CoreJsonSerializer.Serialize(fixture.Request("1h", 2));
        using StringWriter output = new();
        int truncated = await HistoryReadCommands.RunAsync(["history", "query", "--catalog", path], new StringReader(request), output,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, truncated); Assert.Equal("error", CoreJsonSerializer.Deserialize<HistoryReadEnvelope>(output.ToString()).Kind);
        output.GetStringBuilder().Clear();
        int accepted = await HistoryReadCommands.RunAsync(["history", "query", "--catalog", path], new StringReader(request + "\n"), output,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, accepted); Assert.Equal(2, CoreJsonSerializer.Deserialize<HistoryReadEnvelope>(output.ToString()).Data!.Bars.Length);
        HistoryReadResponse shared = ImmutableHistoryQuery.Read(fixture.Catalog, fixture.Request("1h", 2), TestContext.Current.CancellationToken);
        Assert.Equal(CoreJsonSerializer.Serialize(new HistoryReadEnvelope(ImmutableHistoryQuery.Version, "data", shared, null)) + output.NewLine,
            output.ToString());
        output.GetStringBuilder().Clear();
        int badVersion = await HistoryReadCommands.RunAsync(["history", "query", "--catalog", path],
            new StringReader(CoreJsonSerializer.Serialize(fixture.Request("1h", 2) with { Version = "future" }) + "\n"), output,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, badVersion);
    }

    [Fact]
    public void ReviewedDatasetKeepsOldPinsAndObservedReplayWaitsForResolutionTime()
    {
        using Fixture fixture = new();
        DateTimeOffset decision = End.AddDays(2);
        HistoryLibraryCatalog reviewed = fixture.ReviewFirst(decision);
        HistoryReadRequest request = fixture.Request("1h", 8) with
        {
            Range = new(Start, Start.AddHours(4)),
            ExpectedCatalogId = null,
            AvailabilityMode = HistoryAvailabilityMode.Observed,
            AsOfUtc = End.AddDays(1).AddHours(1)
        };
        HistoryReadResponse before = HistoryReadService.Read(reviewed, request, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(before.Bars, b => b.OpenUtc == Start);
        HistoryReadResponse after = HistoryReadService.Read(reviewed, request with { AsOfUtc = decision }, TestContext.Current.CancellationToken);
        HistoryReadBar chosen = after.Bars.Single(b => b.OpenUtc == Start);
        Assert.Equal(106m, chosen.Values.Close); Assert.Equal(decision, chosen.AvailableAt);
        HistoryReadResponse old = HistoryReadService.Read(fixture.Catalog, request, TestContext.Current.CancellationToken);
        Assert.Equal(105m, old.Bars.Single(b => b.OpenUtc == Start).Values.Close);
        MarketSeriesKey derived = Market("4h");
        HistoryReadRequest aggregate = request with { Series = derived };
        Assert.Empty(HistoryReadService.Read(reviewed, aggregate, TestContext.Current.CancellationToken).Bars);
        Assert.Equal(decision, Assert.Single(HistoryReadService.Read(reviewed, aggregate with { AsOfUtc = decision },
            TestContext.Current.CancellationToken).Bars).AvailableAt);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string workspace = Path.Combine(Path.GetTempPath(), "trendbot-mi05-read-" + Guid.NewGuid().ToString("N"));
        private readonly SqliteHistoryStore writer;
        private readonly MarketSeriesKey hourly = Market("1h");
        internal HistoryLibraryCatalog Catalog { get; }
        internal Fixture(int? omitHour = null)
        {
            string repository = Path.Combine(workspace, "repository"); Directory.CreateDirectory(repository);
            HistoryAccessPolicy policy = new(GrantedIntervals.Select(code =>
                new HistoryAccessGrant(Market(code), new(Start.AddMonths(-1), End.AddDays(1)))), []);
            HistoryStorageOptions storage = new(Path.Combine(workspace, "history"), repository, 32 * 1024 * 1024, 0, 128, 1024, 4096, 32, 65536, 8 * 1024 * 1024);
            writer = SqliteHistoryStore.OpenWriter(storage, policy);
            List<HistoryLibrarySeries> items = [];
            foreach (string interval in NativeIntervals)
            {
                MarketSeriesKey series = Market(interval); List<HistoryBarRevision> bars = [];
                for (DateTimeOffset open = Start; open < End; open = series.Interval.EndExclusive(open))
                    if (interval != "1h" || (open - Start).TotalHours != omitHour) bars.Add(Bar(series, open));
                int batch = 0;
                foreach (HistoryBarRevision[] page in bars.Chunk(128))
                {
                    string scope = interval + ":" + batch++;
                    writer.Commit(new(Hash(scope), scope, 0, "seed", series, new(Start, End), new(page), null));
                }
                HistorySlice slice = writer.Freeze(series, new(Start, End), new(new(End), long.MaxValue), HistoryAvailabilityMode.Modeled);
                items.Add(new(series, Start, Hash("earliest"), End, series.Interval.CountBars(new(Start, End)), bars.Count,
                    Hash("revisions"), slice.Coverage.State, [new(slice.DatasetId, new(Start, End))]));
            }
            Catalog = new("history-library-v1", Hash("library"), storage.DataRoot, storage.RepositoryRoot, storage.MaximumDatabaseBytes, 0,
                End, policy.Grants.ToArray(), [], items.ToArray(), "test-pinned", []);
        }
        internal HistoryReadRequest Request(string code, int maximum) => new("history-read-v1", Market(code),
            new(new BarInterval(code).Floor(Start), new BarInterval(code).Floor(End)), End, HistoryAvailabilityMode.Modeled, maximum,
            Path.GetFileNameWithoutExtension(Catalog.ImmutablePath()), null);
        internal void AppendAfterCut() => writer.Commit(new(Hash("after-cut"), "after-cut", 0, "seed", hourly,
            new(End, End.AddHours(1)), new([Bar(hourly, End)]), null));
        internal HistoryLibraryCatalog ReviewFirst(DateTimeOffset decision)
        {
            HistoryBarRevision original = Bar(hourly, Start);
            HistoryBarRevision correction = new(original.Key, new(100, 120, 90, 106, 2, 210, 7, 1, 105), original.Sources, null);
            writer.Commit(new(Hash("correction"), "correction", 0, "seed", hourly, new(Start, End), new([correction]), null));
            writer.Resolve(Hash("review"), original.Key, original.RevisionHash, correction.RevisionHash, "synthetic reviewed correction", decision);
            HistorySlice slice = writer.Freeze(hourly, new(Start, End), new(new(decision), long.MaxValue), HistoryAvailabilityMode.Modeled);
            HistoryLibrarySeries[] series = Catalog.Series.Select(s => s.Series == hourly
                ? s with { Chunks = [new(slice.DatasetId, new(Start, End))] } : s).ToArray();
            return Catalog with { Series = series, UpdatedAt = decision };
        }
        private static HistoryBarRevision Bar(MarketSeriesKey series, DateTimeOffset open)
        {
            DateTimeOffset end = series.Interval.EndExclusive(open);
            HistorySourceReceipt receipt = new(HistorySourceKind.Rest, "synthetic", new(open.ToUnixTimeMilliseconds(),
                end.ToUnixTimeMilliseconds() - 1, HistoryTimestampUnit.Milliseconds), End.AddDays(1), End.AddDays(1), end, "synthetic-modeled");
            return new(new(series, open), new(100, 120, 90, 105, 2, 210, 7, 1, 105), new([receipt]), null);
        }
        public void Dispose() { writer.Dispose(); Directory.Delete(workspace, recursive: true); }
    }
    private static MarketSeriesKey Market(string interval) => new("BINANCE", HistoryMarketProduct.Spot, "BTCUSDT", new(interval),
        interval is "1h" or "1d" ? HistorySeriesKind.Native : HistorySeriesKind.Derived, BarInterval.CalendarVersion);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
