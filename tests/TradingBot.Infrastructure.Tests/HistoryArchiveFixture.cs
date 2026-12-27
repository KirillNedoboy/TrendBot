using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.Infrastructure.Tests;

internal static class HistoryArchiveFixture
{
    internal static HistoryArchiveOptions Options { get; } = new() { MinimumRequestInterval = TimeSpan.Zero, BatchRows = 2 };
    internal static HistoryArchiveKey Key(HistoryMarketProduct product = HistoryMarketProduct.UsdMPerpetual,
        string interval = "1h", HistoryArchivePeriod period = HistoryArchivePeriod.Daily, DateOnly? date = null) =>
        new(HistoryStoreFixture.Market(product, interval), period, date ?? new(2024, 2, 1));
    internal static HistoryAccessPolicy Policy(params HistoryArchiveKey[] keys) => new(keys.Select(static k => new HistoryAccessGrant(k.Series, k.Range)), []);
    internal static HistoryArchiveAuthorization Authorization(HistoryAccessPolicy policy) => new("synthetic-approval",
        new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero), "synthetic-test-terms", true, true, policy);
    internal static string Row(HistoryArchiveKey key, int index = 0, string close = "105.00000000", HistoryTimestampUnit? unit = null)
    {
        DateTimeOffset open = key.Range.StartUtc.AddHours(index * (key.Series.Interval.Code == "1d" ? 24 : 1));
        DateTimeOffset end = key.Series.Interval.EndExclusive(open);
        long scale = (unit ?? HistoryRawInterval.BinanceArchiveUnit(key.Series.Product, key.Date)) == HistoryTimestampUnit.Microseconds ? 1000 : 1;
        return string.Join(',', checked(open.ToUnixTimeMilliseconds() * scale).ToString(CultureInfo.InvariantCulture),
            "100.00000000000000000000000001", "120", "90", close, "4.00000000",
            checked(end.ToUnixTimeMilliseconds() * scale - 1).ToString(CultureInfo.InvariantCulture), "400", "17", "1.25", "125", "0");
    }
    internal static byte[] Zip(HistoryArchiveKey key, string csv, string? member = null, bool extraMember = false)
    {
        DateTimeOffset fixedTimestamp = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using MemoryStream bytes = new();
        using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = archive.CreateEntry(member ?? key.CsvName);
            entry.LastWriteTime = fixedTimestamp;
            using (StreamWriter writer = new(entry.Open(), new UTF8Encoding(false))) writer.Write(csv);
            if (extraMember)
            {
                ZipArchiveEntry extra = archive.CreateEntry("extra.txt");
                extra.LastWriteTime = fixedTimestamp;
            }
        }
        return bytes.ToArray();
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal const string Header = "open_time,open,high,low,close,volume,close_time,quote_volume,count,taker_buy_volume,taker_buy_quote_volume,ignore";

    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        internal Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : this((request, _) => Task.FromResult(send(request))) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            HttpResponseMessage response = await send(request, cancellationToken);
            response.RequestMessage ??= request;
            return response;
        }
    }
    internal static Handler Serve(HistoryArchiveKey key, byte[] payload) => new(request => new(HttpStatusCode.OK)
    {
        Content = request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
            ? new StringContent(Hash(payload) + "  " + key.ArchiveName) : new ByteArrayContent(payload)
    });
    internal static Clock After(HistoryArchiveKey key) => new(key.Range.EndExclusiveUtc.AddDays(10));
}
