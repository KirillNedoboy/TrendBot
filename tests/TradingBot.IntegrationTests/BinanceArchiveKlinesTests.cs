using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class BinanceArchiveKlinesTests
{
    [Fact]
    public async Task OfficialHashIsRequiredAndVerifiedCacheRetainsRetrievalClock()
    {
        string directory = Path.Combine(Path.GetTempPath(), "trendbot-archive-" + Guid.NewGuid().ToString("N"));
        byte[] payload = Zip("BTCUSDT-15m-2022-06.csv", "1654041600000,100,102,98,101,4,1654042499999,400,2,1,100,0");
        string hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        int calls = 0;
        using HttpClient client = new(new Handler(request =>
        {
            calls++;
            Assert.Equal("data.binance.vision", request.RequestUri!.Host);
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                    ? new StringContent(hash + "  BTCUSDT-15m-2022-06.zip") : new ByteArrayContent(payload)
            };
        }));
        try
        {
            ArchiveCapture first = await BinanceArchiveKlines.CaptureAsync(client, directory, "BTCUSDT", "15m", new(2022, 6, 1), TestContext.Current.CancellationToken);
            ArchiveCapture reopened = await BinanceArchiveKlines.CaptureAsync(client, directory, "BTCUSDT", "15m", new(2022, 6, 1), TestContext.Current.CancellationToken);
            Assert.Equal(2, calls);
            Assert.Equal(first, reopened);
            Assert.Equal(1654042499999, Assert.Single(first.Rows).ExchangeCloseMilliseconds);
            Assert.Contains("modeled", first.AvailabilityModel, StringComparison.Ordinal);
            await File.WriteAllBytesAsync(Path.Combine(directory, "BTCUSDT-15m-2022-06.zip"), [0, 1, 2], TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() => BinanceArchiveKlines.CaptureAsync(client, directory, "BTCUSDT", "15m", new(2022, 6, 1), TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task MissingArchiveIsNotInventedHistoryOrListingMetadata()
    {
        string directory = Path.Combine(Path.GetTempPath(), "trendbot-archive-" + Guid.NewGuid().ToString("N"));
        using HttpClient client = new(new Handler(_ => new(HttpStatusCode.NotFound)));
        try
        {
            ArchiveCapture capture = await BinanceArchiveKlines.CaptureAsync(client, directory, "HYPEUSDT", "1h", new(2020, 3, 1), TestContext.Current.CancellationToken);
            Assert.Equal("Missing404", capture.State);
            Assert.Empty(capture.Rows);
            Assert.Null(capture.Sha256);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("../BTCUSDT-15m-2022-06.csv", "1654041600000,100,102,98,101,4,1654042499999,400,2,1,100,0")]
    [InlineData("BTCUSDT-15m-2022-06.csv", "1654041600000,100,102,98,101,4,1654042500000,400,2,1,100,0")]
    [InlineData("BTCUSDT-15m-2022-06.csv", "1654041600000,100,99,98,101,4,1654042499999,400,2,1,100,0")]
    public void UnsafeMembersAndInvalidNativeBarsFailClosed(string name, string csv) =>
        Assert.Throws<InvalidDataException>(() => BinanceArchiveKlines.Parse(Zip(name, csv), "BTCUSDT", "15m", new(2022, 6, 1)));

    private static byte[] Zip(string name, string csv)
    {
        using MemoryStream bytes = new();
        using (ZipArchive zip = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry(name);
            using StreamWriter writer = new(entry.Open(), Encoding.UTF8);
            writer.WriteLine(csv);
        }
        return bytes.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
    }
}
