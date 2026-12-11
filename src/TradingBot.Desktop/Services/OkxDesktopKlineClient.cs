using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.Exchange.Binance;

namespace TradingBot.Desktop.Services;

/// <summary>Read-only public OKX v5 USDT-SWAP candle client used only when the local workspace explicitly configures marketData=okx.</summary>
public sealed class OkxDesktopKlineClient(HttpClient httpClient, TimeProvider clock, Uri? baseUri = null)
{
    public static readonly Uri DefaultBaseUri = new("https://www.okx.com");
    private const int CandlesPageLimit = 300;
    private const int HistoryCandlesPageLimit = 100;
    private const int MaxPaginationRequests = 20;

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    private readonly Uri _baseUri = baseUri ?? DefaultBaseUri;

    public async Task<IReadOnlyList<BinanceKline>> GetKlinesAsync(string symbol, string interval,
        int limit, DateTimeOffset startTime, DateTimeOffset endTime, CancellationToken cancellationToken = default)
    {
        string instId = ToOkxInstId(symbol);
        string bar = ToOkxBar(interval);
        long intervalMs = IntervalMilliseconds(interval);
        int maxRows = Math.Clamp(limit, 1, 499);
        long startMs = startTime.ToUnixTimeMilliseconds();
        long endMs = endTime.ToUnixTimeMilliseconds();

        SortedDictionary<long, BinanceKline> collected = [];
        long cursorAfter = checked(endMs + 1L);
        bool useHistoryEndpoint = false;
        for (int page = 0; page < MaxPaginationRequests; page++)
        {
            string endpoint = useHistoryEndpoint ? "/api/v5/market/history-candles" : "/api/v5/market/candles";
            int pageLimit = Math.Min(useHistoryEndpoint ? HistoryCandlesPageLimit : CandlesPageLimit, Math.Max(maxRows - collected.Count, 50));
            StringBuilder query = new();
            query.Append("instId=").Append(Uri.EscapeDataString(instId))
                .Append("&bar=").Append(Uri.EscapeDataString(bar))
                .Append("&limit=").Append(pageLimit.ToString(CultureInfo.InvariantCulture))
                .Append("&after=").Append(cursorAfter.ToString(CultureInfo.InvariantCulture));

            using JsonDocument document = await GetOkxDataAsync(endpoint, query.ToString(), cancellationToken)
                .ConfigureAwait(false);
            JsonElement data = document.RootElement.GetProperty("data");
            int rowCount = data.GetArrayLength();
            if (rowCount == 0)
            {
                if (!useHistoryEndpoint)
                {
                    useHistoryEndpoint = true;
                    continue;
                }
                break;
            }

            long oldestOpen = long.MaxValue;
            foreach (JsonElement row in data.EnumerateArray())
            {
                BinanceKline kline = ParseCandleRow(row, interval, intervalMs);
                if (kline.OpenTimeMilliseconds < oldestOpen) oldestOpen = kline.OpenTimeMilliseconds;
                if (kline.OpenTimeMilliseconds >= startMs && kline.OpenTimeMilliseconds <= endMs)
                    collected[kline.OpenTimeMilliseconds] = kline;
            }

            if (oldestOpen <= startMs || collected.Count >= maxRows || oldestOpen >= cursorAfter) break;
            cursorAfter = oldestOpen;
        }

        return collected.Values.Take(maxRows).ToArray();
    }

    private async Task<JsonDocument> GetOkxDataAsync(string path, string query, CancellationToken cancellationToken)
    {
        UriBuilder builder = new(_baseUri) { Path = path, Query = query };
        using HttpRequestMessage request = new(HttpMethod.Get, builder.Uri);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"OKX public API HTTP {(int)response.StatusCode} ({path})", null, response.StatusCode);

        JsonDocument document = JsonDocument.Parse(body);
        try
        {
            string? code = document.RootElement.TryGetProperty("code", out JsonElement codeEl) ? codeEl.GetString() : null;
            if (!StringComparer.Ordinal.Equals(code, "0"))
                throw new HttpRequestException($"OKX API error {code ?? "unknown"} ({path})", null, HttpStatusCode.BadGateway);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static string ToOkxInstId(string symbol)
    {
        string upper = symbol.Trim().ToUpperInvariant();
        if (upper.EndsWith("-USDT-SWAP", StringComparison.Ordinal)) return upper;
        if (upper.EndsWith("USDT", StringComparison.Ordinal) && upper.Length > 4) return upper[..^4] + "-USDT-SWAP";
        throw new ArgumentException($"Unsupported OKX USDT-SWAP symbol '{symbol}'.", nameof(symbol));
    }

    private static string ToOkxBar(string interval) => interval switch
    {
        "1m" => "1m",
        "5m" => "5m",
        "15m" => "15m",
        "30m" => "30m",
        "1h" => "1H",
        "4h" => "4H",
        "1d" => "1Dutc",
        _ => throw new ArgumentException($"Unsupported OKX candle interval '{interval}'.", nameof(interval))
    };

    private static long IntervalMilliseconds(string interval) => interval switch
    {
        "1m" => 60_000L,
        "5m" => 300_000L,
        "15m" => 900_000L,
        "30m" => 1_800_000L,
        "1h" => 3_600_000L,
        "4h" => 14_400_000L,
        "1d" => 86_400_000L,
        _ => throw new ArgumentException($"Unsupported OKX candle interval '{interval}'.", nameof(interval))
    };

    private static BinanceKline ParseCandleRow(JsonElement row, string interval, long intervalMs)
    {
        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 9)
            throw new InvalidDataException("OKX candle row has fewer than 9 elements.");
        long openMs = long.Parse(row[0].GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture);
        decimal open = decimal.Parse(row[1].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        decimal high = decimal.Parse(row[2].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        decimal low = decimal.Parse(row[3].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        decimal close = decimal.Parse(row[4].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        decimal baseVol = decimal.Parse(row[6].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        decimal quoteVol = decimal.Parse(row[7].GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);
        bool isClosed = StringComparer.Ordinal.Equals(row[8].GetString(), "1");
        long closeMs = checked(openMs + intervalMs - 1L);
        return new BinanceKline(openMs, open, high, low, close, baseVol, closeMs, quoteVol,
            tradeCount: 0, takerBuyBaseVolume: 0m, takerBuyQuoteVolume: 0m, ignore: "0",
            timeframe: interval, isClosed: isClosed);
    }

    internal DateTimeOffset UtcNow => _clock.GetUtcNow();
}
