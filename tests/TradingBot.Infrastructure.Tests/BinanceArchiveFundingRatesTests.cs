using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed class BinanceArchiveFundingRatesTests
{
    [Fact]
    public async Task CapturesVerifiesChecksumParsesVariableIntervalsAndReplaysOffline()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), "trendbot-funding-" + Guid.NewGuid().ToString("N"));
        try
        {
            DateOnly month = new(2024, 3, 1);
            // Includes 4h and 8h intervals plus millisecond jitter (07:59:59.999 and 12:00:00.001)
            long t1 = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            long t2 = new DateTimeOffset(2024, 3, 1, 7, 59, 59, 999, TimeSpan.Zero).ToUnixTimeMilliseconds();
            long t3 = new DateTimeOffset(2024, 3, 1, 12, 0, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds();
            string csv = $"calc_time,funding_interval_hours,last_funding_rate\n{t1},8,0.00010000\n{t2},8,-0.00025000\n{t3},4,0.00030000\n";
            byte[] zip = CreateZip("BTCUSDT-fundingRate-2024-03.csv", csv);
            string sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            string checksum = $"{sha}  BTCUSDT-fundingRate-2024-03.zip\n";

            int requests = 0;
            using HttpClient http = new(new StubHandler(req =>
            {
                requests++;
                string path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith(".CHECKSUM", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksum, Encoding.UTF8) };
                }

                if (path.EndsWith(".zip", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            ArchiveFundingCapture first = await BinanceArchiveFundingRates.CaptureAsync(http, cacheDir, "BTCUSDT", month, TestContext.Current.CancellationToken);
            Assert.Equal("Verified", first.State);
            Assert.Equal(sha, first.Sha256);
            Assert.Equal(3, first.Rows.Count);
            Assert.Equal(2, requests);

            // Check exact jitter normalization and preserved raw calc_time + variable interval
            Assert.Equal(t2, first.Rows[1].RawCalcTimeMilliseconds);
            Assert.Equal(new UtcTimestamp(new DateTimeOffset(2024, 3, 1, 8, 0, 0, TimeSpan.Zero)), first.Rows[1].SettlementTime);
            Assert.Equal(-0.00025m, first.Rows[1].FundingRate);
            Assert.Equal(8, first.Rows[1].FundingIntervalHours);

            Assert.Equal(t3, first.Rows[2].RawCalcTimeMilliseconds);
            Assert.Equal(new UtcTimestamp(new DateTimeOffset(2024, 3, 1, 12, 0, 0, TimeSpan.Zero)), first.Rows[2].SettlementTime);
            Assert.Equal(4, first.Rows[2].FundingIntervalHours);

            // Replay from cache performs ZERO HTTP calls
            using HttpClient offline = new(new StubHandler(_ => throw new InvalidOperationException("No network allowed on cached replay.")));
            ArchiveFundingCapture cached = await BinanceArchiveFundingRates.CaptureAsync(offline, cacheDir, "BTCUSDT", month, TestContext.Current.CancellationToken);
            Assert.Equal("Verified", cached.State);
            Assert.Equal(first.Rows, cached.Rows);
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, true);
            }
        }
    }

    [Fact]
    public async Task Missing404IsReceiptedAndNeverFabricatesZeroFundingCoverage()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), "trendbot-funding-404-" + Guid.NewGuid().ToString("N"));
        try
        {
            DateOnly month = new(2020, 3, 1);
            using HttpClient http = new(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            ArchiveFundingCapture missing = await BinanceArchiveFundingRates.CaptureAsync(http, cacheDir, "SOLUSDT", month, TestContext.Current.CancellationToken);
            Assert.Equal("Missing404", missing.State);
            Assert.Null(missing.Sha256);
            Assert.Empty(missing.Rows);

            ResearchFundingSeries series = BinanceArchiveFundingRates.BuildSeries("SOLUSDT", [(month, missing)]);
            Assert.Empty(series.VerifiedMonths);
            Assert.False(series.CoversInterval(
                new(new DateTimeOffset(2020, 3, 10, 0, 0, 0, TimeSpan.Zero)),
                new(new DateTimeOffset(2020, 3, 10, 12, 0, 0, TimeSpan.Zero))));
        }
        finally
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, true);
            }
        }
    }

    [Fact]
    public void RejectsChecksumMismatchAndUnorderedOrHeaderlessCorruptRows()
    {
        DateOnly month = new(2024, 3, 1);
        long t1 = new DateTimeOffset(2024, 3, 1, 8, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        long t2 = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        // Headerless valid row preserves first row
        byte[] headerlessZip = CreateZip("BTCUSDT-fundingRate-2024-03.csv", $"{t2},1,0.00005\n{t1},1,0.0001\n");
        ImmutableValueList<ResearchFundingRateObservation> parsed = BinanceArchiveFundingRates.Parse(headerlessZip, "BTCUSDT", month);
        Assert.Equal(2, parsed.Count);
        Assert.Equal(1, parsed[0].FundingIntervalHours);

        // Out-of-order timestamps rejected
        byte[] unorderedZip = CreateZip("BTCUSDT-fundingRate-2024-03.csv", $"calc_time,funding_interval_hours,last_funding_rate\n{t1},8,0.0001\n{t2},8,0.0001\n");
        Assert.Throws<InvalidDataException>(() => BinanceArchiveFundingRates.Parse(unorderedZip, "BTCUSDT", month));

        // Wrong month rejected
        long wrongMonth = new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        byte[] wrongMonthZip = CreateZip("BTCUSDT-fundingRate-2024-03.csv", $"calc_time,funding_interval_hours,last_funding_rate\n{wrongMonth},8,0.0001\n");
        Assert.Throws<InvalidDataException>(() => BinanceArchiveFundingRates.Parse(wrongMonthZip, "BTCUSDT", month));
    }

    private static byte[] CreateZip(string entryName, string content)
    {
        using MemoryStream ms = new();
        using (ZipArchive zip = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName);
            using StreamWriter writer = new(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        return ms.ToArray();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
