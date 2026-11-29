using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed class BinanceArchiveTradesTests
{
    private static readonly DateOnly TestDate = new(2026, 11, 28);

    [Fact]
    public void ParseNormalizesBuyerMakerDuplicatesConflictsOrderAndIdDiscontinuity()
    {
        byte[] zip = CreateZip("BTCUSDT", TestDate, string.Join('\n',
            Header,
            Row(3, 3, 3, "100.3", "0.3", false),
            Row(1, 1, 1, "100.1", "0.1", true),
            Row(1, 1, 1, "100.1", "0.1", true),
            Row(1, 1, 1, "100.2", "0.1", true)) + "\n");

        BinanceArchiveTradesCapture capture = BinanceArchiveTrades.Parse(zip, "BTCUSDT", TestDate);
        Assert.Equal(4, capture.Manifest.RawRowCount);

        Assert.Equal(2, capture.Trades.Count);
        Assert.Equal(1, capture.Trades[0].AggregateTradeId);
        Assert.Equal(PublicTradeAggressorSide.Sell, capture.Trades[0].AggressorSide);
        Assert.Equal(PublicTradeAggressorSide.Buy, capture.Trades[1].AggressorSide);
        Assert.Equal(PublicQuantityUnit.Unspecified, capture.Trades[0].QuantityUnit);
        Assert.Equal(PublicTimestampPrecision.UnixMilliseconds,
            capture.Trades[0].TimestampPrecision);
        Assert.Contains(capture.Diagnostics,
            value => value.Code == PublicCaptureDiagnosticCode.Duplicate);
        Assert.Contains(capture.Diagnostics,
            value => value.Code == PublicCaptureDiagnosticCode.Conflict);
        Assert.Contains(capture.Diagnostics,
            value => value.Code == PublicCaptureDiagnosticCode.InputOutOfOrder);
        Assert.Contains(capture.Diagnostics,
            value => value.Code == PublicCaptureDiagnosticCode.AggregateIdDiscontinuity);
    }

    [Fact]
    public void ParseRejectsInvalidSchemaUnitsAndTimestampDate()
    {
        byte[] badHeader = CreateZip("BTCUSDT", TestDate, string.Join('\n',
            "wrong,header", Row(1, 1, 1, "100", "1", false)) + "\n");
        Assert.Throws<InvalidDataException>(() =>
            BinanceArchiveTrades.Parse(badHeader, "BTCUSDT", TestDate));

        byte[] badBuyerMaker = CreateZip("BTCUSDT", TestDate, string.Join('\n',
            Header, Row(1, 1, 1, "100", "0", false)) + "\n");
        Assert.Throws<InvalidDataException>(() =>
            BinanceArchiveTrades.Parse(badBuyerMaker, "BTCUSDT", TestDate));

        byte[] traversal = CreateZip("BTCUSDT", TestDate,
            string.Join('\n', Header, Row(1, 1, 1, "100", "1", false)) + "\n",
            "../escape.csv");
        Assert.Throws<InvalidDataException>(() =>
            BinanceArchiveTrades.Parse(traversal, "BTCUSDT", TestDate));

        byte[] wrongDate = CreateZip("BTCUSDT", TestDate, string.Join('\n',
            Header, Row(1, 1, 1, "100", "1", false,
                new DateTimeOffset(2026, 11, 27, 23, 59, 59, TimeSpan.Zero))) + "\n");
        Assert.Throws<InvalidDataException>(() =>
            BinanceArchiveTrades.Parse(wrongDate, "BTCUSDT", TestDate));
    }

    [Fact]
    public async Task CaptureIsChecksumVerifiedIdempotentAndReadOnlyReplayable()
    {
        byte[] archive = CreateZip("BTCUSDT", TestDate,
            string.Join('\n', Header, Row(1, 1, 1, "100", "1", false)) + "\n");
        using TemporaryDirectory fixture = new();
        using ArchiveHandler handler = new(archive, "BTCUSDT", TestDate);
        using HttpClient http = new(handler);

        BinanceArchiveTradesCapture first = await BinanceArchiveTrades.CaptureAsync(
            http, fixture.Path, "BTCUSDT", TestDate, TestContext.Current.CancellationToken);
        BinanceArchiveTradesCapture second = await BinanceArchiveTrades.CaptureAsync(
            http, fixture.Path, "BTCUSDT", TestDate, TestContext.Current.CancellationToken);
        BinanceArchiveTradesCapture replay = await BinanceArchiveTrades.ReadCachedAsync(
            fixture.Path, "BTCUSDT", TestDate, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BinanceArchiveTradesCacheState.Verified, first.Manifest.State);
        Assert.Equal(first.Manifest, second.Manifest);
        Assert.Equal(first.Manifest, replay.Manifest);
        Assert.Equal(first.Trades, replay.Trades);
        Assert.Equal(2, handler.RequestCount);

        string archivePath = Directory.GetFiles(fixture.Path, "*.zip").Single();
        byte[] corrupt = await File.ReadAllBytesAsync(archivePath, TestContext.Current.CancellationToken);
        corrupt[^1] ^= 0x01;
        await File.WriteAllBytesAsync(archivePath, corrupt, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BinanceArchiveTrades.ReadCachedAsync(fixture.Path, "BTCUSDT", TestDate, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IncompletePartialIsRefusedThenExplicitlyRecoveredWithoutDeletion()
    {
        byte[] archive = CreateZip("BTCUSDT", TestDate,
            string.Join('\n', Header, Row(1, 1, 1, "100", "1", false)) + "\n");
        using TemporaryDirectory fixture = new();
        string partial = Path.Combine(fixture.Path, "BTCUSDT-aggTrades-2026-11-28.zip.part");
        await File.WriteAllBytesAsync(partial, [1, 2, 3], TestContext.Current.CancellationToken);
        using ArchiveHandler handler = new(archive, "BTCUSDT", TestDate);
        using HttpClient http = new(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BinanceArchiveTrades.CaptureAsync(http, fixture.Path, "BTCUSDT", TestDate, TestContext.Current.CancellationToken));
        BinanceArchiveTradesCapture capture = await BinanceArchiveTrades.CaptureAsync(
            http, fixture.Path, "BTCUSDT", TestDate,
            new BinanceArchiveTradesOptions { RecoverIncompleteCache = true }, TestContext.Current.CancellationToken);

        Assert.Equal(BinanceArchiveTradesCacheState.Verified, capture.Manifest.State);
        Assert.NotEmpty(Directory.GetFiles(fixture.Path, "*.incomplete-archive-*"));
        Assert.True(File.Exists(Path.Combine(fixture.Path,
            "BTCUSDT-aggTrades-2026-11-28.zip")));
    }

    [Fact]
    public async Task ChecksumCorruptionRedirectCancellationAndSizeCapsFailClosed()
    {
        byte[] archive = CreateZip("BTCUSDT", TestDate,
            string.Join('\n', Header, Row(1, 1, 1, "100", "1", false)) + "\n");
        using TemporaryDirectory checksumFixture = new();
        using ArchiveHandler badChecksum = new(archive, "BTCUSDT", TestDate,
            overrideHash: new string('0', 64));
        using HttpClient badChecksumHttp = new(badChecksum);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceArchiveTrades.CaptureAsync(
            badChecksumHttp, checksumFixture.Path, "BTCUSDT", TestDate, TestContext.Current.CancellationToken));

        using TemporaryDirectory redirectFixture = new();
        using RedirectHandler redirect = new();
        using HttpClient redirectHttp = new(redirect);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceArchiveTrades.CaptureAsync(
            redirectHttp, redirectFixture.Path, "BTCUSDT", TestDate, TestContext.Current.CancellationToken));

        using TemporaryDirectory capFixture = new();
        using ArchiveHandler capHandler = new(archive, "BTCUSDT", TestDate);
        using HttpClient capHttp = new(capHandler);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceArchiveTrades.CaptureAsync(
            capHttp, capFixture.Path, "BTCUSDT", TestDate,
            new BinanceArchiveTradesOptions { MaxCompressedBytes = 1 }, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(capFixture.Path, "*.manifest.json"));

        using TemporaryDirectory cancelFixture = new();
        using ArchiveHandler cancelHandler = new(archive, "BTCUSDT", TestDate);
        using HttpClient cancelHttp = new(cancelHandler);
        using CancellationTokenSource cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BinanceArchiveTrades.CaptureAsync(
            cancelHttp, cancelFixture.Path, "BTCUSDT", TestDate,
            cancellationToken: cancelled.Token));
    }

    private const string Header =
        "agg_trade_id,price,quantity,first_trade_id,last_trade_id,transact_time,is_buyer_maker";

    private static string Row(long aggregateId, long firstId, long lastId, string price,
        string quantity, bool buyerMaker, DateTimeOffset? timestamp = null)
    {
        long milliseconds = (timestamp ?? new DateTimeOffset(2026, 11, 28, 12, 0, 0,
            TimeSpan.Zero)).ToUnixTimeMilliseconds() + aggregateId;
        return $"{aggregateId},{price},{quantity},{firstId},{lastId},{milliseconds},{buyerMaker.ToString().ToLowerInvariant()}";
    }

    private static byte[] CreateZip(string symbol, DateOnly date, string csv,
        string? memberName = null)
    {
        using MemoryStream output = new();
        using (ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true))
        using (StreamWriter writer = new(archive.CreateEntry(memberName
            ?? $"{symbol}-aggTrades-{date:yyyy-MM-dd}.csv").Open(), new UTF8Encoding(false)))
        {
            writer.Write(csv);
        }

        return output.ToArray();
    }

    private sealed class ArchiveHandler : HttpMessageHandler
    {
        private readonly byte[] _archive;
        private readonly string _checksum;
        private readonly string _archiveName;

        public ArchiveHandler(byte[] archive, string symbol, DateOnly date, string? overrideHash = null)
        {
            _archive = archive;
            _archiveName = $"{symbol}-aggTrades-{date:yyyy-MM-dd}.zip";
            string hash = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
            _checksum = $"{overrideHash ?? hash}  {_archiveName}\n";
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            bool checksum = request.RequestUri?.AbsolutePath.EndsWith(".CHECKSUM",
                StringComparison.Ordinal) == true;
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = checksum
                    ? new StringContent(_checksum, Encoding.UTF8)
                    : new ByteArrayContent(_archive)
            };
            return Task.FromResult(response);
        }
    }

    private sealed class RedirectHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(
                HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://other.example/archive") }
            });
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory() => Path = Directory.CreateTempSubdirectory().FullName;
        public string Path { get; }
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
