using System.Net;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryArchiveFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryArchiveSafetyTests
{
    [Fact]
    public async Task DeniedFutureAndPartialArtifactAccessFailBeforeAnyHttp()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        Handler handler = new(_ => throw new InvalidOperationException("HTTP must not run."));
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using (BinanceHistoryArchiveImporter denied = new(writer, Authorization(new([], [])), Options, After(key), handler))
            await Assert.ThrowsAsync<InvalidOperationException>(() => denied.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Handler futureHandler = new(_ => throw new InvalidOperationException("HTTP must not run."));
        using BinanceHistoryArchiveImporter future = new(writer, Authorization(Policy(key)), Options, new Clock(key.Range.StartUtc), futureHandler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => future.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests); Assert.Empty(futureHandler.Requests);
        Assert.Throws<InvalidOperationException>(() => new HistoryArchiveAuthorization("no-assent", key.Range.StartUtc, "test", false, true, Policy(key)));
        HistoryArchiveKey month = Key(period: HistoryArchivePeriod.Monthly);
        Assert.Throws<InvalidOperationException>(() => HistoryArchivePlan.Create(month.Series, month.Range, Policy(key), 2));
        Assert.Equal(0, HistoryStoreFixture.Count(writer.DatabasePath, "history_archive_receipts"));
    }

    [Theory]
    [InlineData(403)]
    [InlineData(418)]
    [InlineData(429)]
    [InlineData(451)]
    [InlineData(503)]
    public async Task ProviderRefusalNeverTriggersFallbackRetryOrAlternateRoute(int code)
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        Handler handler = new(_ => new((HttpStatusCode)code));
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), handler);
        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(() => importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal((HttpStatusCode)code, error.StatusCode); Assert.Single(handler.Requests);
        Assert.Equal("data.binance.vision", handler.Requests[0].Host);
        Assert.Equal(0, HistoryStoreFixture.Count(writer.DatabasePath, "history_revisions"));
        Assert.Null(writer.GetArchiveReceipt(key));
    }

    [Theory]
    [InlineData("malformed-checksum")]
    [InlineData("wrong-name")]
    [InlineData("mismatch")]
    [InlineData("redirect")]
    [InlineData("zip-limit")]
    [InlineData("network-limit")]
    public async Task InvalidResponseCannotPublishVerifiedReceiptOrAcceptedBars(string kind)
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key(); byte[] zip = Zip(key, Row(key));
        Handler handler = new(request =>
        {
            if (kind == "redirect") return new(HttpStatusCode.Redirect) { Headers = { Location = new("https://example.invalid/") } };
            if (!request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            string text = kind switch { "malformed-checksum" => "not-a-hash", "wrong-name" => Hash(zip) + "  other.zip", "mismatch" => new string('a', 64) + "  " + key.ArchiveName, _ => Hash(zip) + "  " + key.ArchiveName };
            return new(HttpStatusCode.OK) { Content = new StringContent(text) };
        });
        HistoryArchiveOptions options = kind switch
        {
            "zip-limit" => Options with { MaximumZipBytes = 1 },
            "network-limit" => Options with { MaximumNetworkBytes = 4 },
            _ => Options
        };
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), options, After(key), handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(writer.GetArchiveReceipt(key)); Assert.Equal(0, HistoryStoreFixture.Count(writer.DatabasePath, "history_accepted"));
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Options.DataRoot, "archive-cache"), "*.part"));
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Options.DataRoot, "archive-cache"), "*.zip"));
    }

    [Fact]
    public async Task TimeoutCancellationAndRequestBudgetDoNotAdvanceImport()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        Handler waiting = new(async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new(HttpStatusCode.OK); });
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        using (BinanceHistoryArchiveImporter timeout = new(writer, Authorization(Policy(key)), Options with { RequestTimeout = TimeSpan.FromMilliseconds(100) }, After(key), waiting))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timeout.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(waiting.Requests); Assert.Null(writer.GetArchiveReceipt(key));
        Handler canceledHandler = new(_ => throw new InvalidOperationException("Canceled request cannot call HTTP."));
        using CancellationTokenSource canceled = new(); canceled.Cancel();
        using (BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), canceledHandler))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportAsync(key, cancellationToken: canceled.Token));
        Assert.Empty(canceledHandler.Requests);
        Handler bounded = Serve(key, Zip(key, Row(key)));
        using BinanceHistoryArchiveImporter limited = new(writer, Authorization(Policy(key)), Options with { MaximumRequests = 1 }, After(key), bounded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => limited.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(bounded.Requests); Assert.Equal(0, HistoryStoreFixture.Count(writer.DatabasePath, "history_commits"));
    }

    [Fact]
    public async Task CacheBudgetAndHardLinkedEvidenceFailClosedWithoutEvictionOrNetworkRepair()
    {
        using HistoryStoreFixture fixture = new(); HistoryArchiveKey key = Key();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy(key));
        string folder = Path.Combine(fixture.Options.DataRoot, "archive-cache"); Directory.CreateDirectory(folder);
        string retained = Path.Combine(folder, "unreceipted.zip"); await File.WriteAllBytesAsync(retained, new byte[4096], TestContext.Current.CancellationToken);
        Handler none = new(_ => throw new InvalidOperationException("No HTTP with exhausted storage budget."));
        using (BinanceHistoryArchiveImporter full = new(writer, Authorization(Policy(key)), Options with { MaximumZipBytes = 4096, MaximumCacheBytes = 4096 }, After(key), none))
            await Assert.ThrowsAsync<IOException>(() => full.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(none.Requests); Assert.Equal(4096, new FileInfo(retained).Length);
        File.Delete(retained);
        byte[] zip = Zip(key, Row(key)); Handler handler = Serve(key, zip);
        using BinanceHistoryArchiveImporter importer = new(writer, Authorization(Policy(key)), Options, After(key), handler);
        HistoryArchiveImportResult first = await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
        string cache = Path.Combine(folder, first.Receipt.Sha256 + ".zip"), protectedPath = Path.Combine(fixture.Repository, "protected.zip");
        File.Move(cache, protectedPath); HistorySafetyTests.CreateHardLink(cache, protectedPath);
        await Assert.ThrowsAsync<IOException>(() => importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Requests.Count); Assert.Equal(zip, await File.ReadAllBytesAsync(protectedPath, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("OneDrive")]
    [InlineData("OneDrive - Synthetic")]
    public void WorkingHistoryRootsCannotUseOneDrive(string directory)
    {
        using HistoryStoreFixture fixture = new();
        Assert.Throws<IOException>(() => fixture.Configuration(directory + Path.DirectorySeparatorChar + "history"));
        Assert.False(Directory.Exists(Path.Combine(fixture.Workspace, directory)));
    }
}
