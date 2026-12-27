using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

/// <summary>Public OKX v5 USDT-SWAP REST adapter for research and signal-only market data (no private endpoints).</summary>
public sealed class OkxPublicRestClient : IBinancePublicRestClient, IBinanceDepthSnapshotSource
{
    public static readonly Uri DefaultBaseUri = new("https://www.okx.com");
    private const int CandlesPageLimit = 300;
    private const int HistoryCandlesPageLimit = 100;
    private const int MaxPaginationRequests = 20;

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly TimeProvider _timeProvider;

    public OkxPublicRestClient(HttpClient httpClient, Uri? baseUri = null, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _baseUri = baseUri ?? DefaultBaseUri;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static string ToOkxInstId(string symbol)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        string upper = symbol.Trim().ToUpperInvariant();
        if (upper.EndsWith("-USDT-SWAP", StringComparison.Ordinal))
        {
            return upper;
        }
        if (upper.EndsWith("USDT", StringComparison.Ordinal) && upper.Length > 4)
        {
            return upper[..^4] + "-USDT-SWAP";
        }
        throw new ArgumentException($"Unsupported OKX USDT-SWAP symbol '{symbol}'.", nameof(symbol));
    }

    public static string ToOkxBar(string interval) => interval switch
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

    public static string? FromOkxChannel(string channel) => channel switch
    {
        "candle1m" => "1m",
        "candle5m" => "5m",
        "candle15m" => "15m",
        "candle30m" => "30m",
        "candle1H" => "1h",
        "candle4H" => "4h",
        "candle1Dutc" => "1d",
        _ => null
    };

    public static long IntervalMilliseconds(string interval) => interval switch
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

    public Task<IReadOnlyList<BinanceKline>> GetKlinesAsync(string symbol, string interval,
        int? limit = null, DateTimeOffset? startTime = null, DateTimeOffset? endTime = null,
        CancellationToken cancellationToken = default) =>
        GetKlinesAsync(symbol, interval, limit, startTime, endTime, MaxPaginationRequests, scheduledRecovery: false, cancellationToken);

    internal Task<IReadOnlyList<BinanceKline>> GetDogePilotCandlesAsync(CancellationToken cancellationToken) =>
        GetObserverCandlesAsync("DOGE-USDT-SWAP", cancellationToken);

    internal async Task<IReadOnlyList<BinanceKline>> GetObserverCandlesAsync(string instrument, CancellationToken cancellationToken)
    {
        using var document = await GetOkxDataAsync("/api/v5/market/candles",
            "instId=" + Uri.EscapeDataString(instrument) + "&bar=1H&limit=96", cancellationToken).ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        int count = data.GetArrayLength();
        if (count > 96) throw new InvalidDataException("OKX 1H response exceeds row limit.");
        List<BinanceKline> result = new(count);
        HashSet<long> opens = [];
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 9
                || row[8].GetString() is not ("0" or "1"))
                throw new InvalidDataException("Invalid OKX 1H candle shape or confirmation.");
            var candle = ParseCandleRow(row, "1h", 3_600_000);
            if (!opens.Add(candle.OpenTimeMilliseconds))
                throw new InvalidDataException("Duplicate OKX 1H candle open.");
            result.Add(candle);
        }
        return result;
    }

    internal async Task<bool> ObserverListingAsync(string instrument, CancellationToken token)
    {
        using var doc = await GetOkxDataAsync("/api/v5/public/instruments",
            "instType=SWAP&instId=" + Uri.EscapeDataString(instrument), token).ConfigureAwait(false);
        var rows = doc.RootElement.GetProperty("data");
        if (rows.GetArrayLength() != 1) return false;
        var row = rows[0];
        bool Is(string key, string value) => row.TryGetProperty(key, out var x) && x.ValueEquals(value);
        return Is("instId", instrument) && Is("instType", "SWAP") && Is("ctType", "linear")
            && Is("state", "live") && Is("settleCcy", "USDT")
            && Is("instFamily", instrument[..^5]);
    }
    internal Task<IReadOnlyList<BinanceKline>> GetScheduledClosedKlinesAsync(string symbol, string interval,
        int limit, DateTimeOffset startTime, DateTimeOffset endTime, CancellationToken cancellationToken) =>
        GetKlinesAsync(symbol, interval, limit, startTime, endTime, 2, scheduledRecovery: true, cancellationToken);

    private async Task<IReadOnlyList<BinanceKline>> GetKlinesAsync(string symbol, string interval,
        int? limit, DateTimeOffset? startTime, DateTimeOffset? endTime, int maximumPageRequests,
        bool scheduledRecovery, CancellationToken cancellationToken)
    {
        string instId = ToOkxInstId(symbol);
        string bar = ToOkxBar(interval);
        long intervalMs = IntervalMilliseconds(interval);
        int maxRows = limit is > 0 ? limit.Value : CandlesPageLimit;
        long? startMs = startTime?.ToUnixTimeMilliseconds();
        long? endMs = endTime?.ToUnixTimeMilliseconds();

        SortedDictionary<long, BinanceKline> collected = [];
        long? cursorAfter;
        if (startMs is { } s)
        {
            long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            long boundedEnd = endMs is { } e ? e : nowMs;
            long windowEnd = Math.Min(boundedEnd, checked(s + ((long)maxRows * intervalMs)));
            cursorAfter = checked(windowEnd + intervalMs);
        }
        else if (endMs is { } e)
        {
            cursorAfter = checked(e + intervalMs);
        }
        else
        {
            cursorAfter = null;
        }

        bool useHistoryEndpoint = false;
        for (int page = 0; page < maximumPageRequests; page++)
        {
            string endpoint = useHistoryEndpoint ? "/api/v5/market/history-candles" : "/api/v5/market/candles";
            int pageLimit = Math.Min(useHistoryEndpoint ? HistoryCandlesPageLimit : CandlesPageLimit, Math.Max(maxRows, 50));
            StringBuilder query = new();
            query.Append("instId=").Append(Uri.EscapeDataString(instId))
                .Append("&bar=").Append(Uri.EscapeDataString(bar))
                .Append("&limit=").Append(pageLimit.ToString(CultureInfo.InvariantCulture));
            if (cursorAfter is { } after)
            {
                query.Append("&after=").Append(after.ToString(CultureInfo.InvariantCulture));
            }

            using JsonDocument document = await GetOkxDataAsync(endpoint, query.ToString(), scheduledRecovery, cancellationToken)
                .ConfigureAwait(false);
            JsonElement data = document.RootElement.GetProperty("data");
            int rowCount = data.GetArrayLength();
            if (rowCount == 0)
            {
                if (!useHistoryEndpoint && startMs is not null)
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
                if (kline.OpenTimeMilliseconds < oldestOpen)
                {
                    oldestOpen = kline.OpenTimeMilliseconds;
                }
                if ((startMs is null || kline.OpenTimeMilliseconds >= startMs.Value)
                    && (endMs is null || kline.OpenTimeMilliseconds <= endMs.Value))
                {
                    collected[kline.OpenTimeMilliseconds] = kline;
                }
            }

            if (startMs is null || oldestOpen <= startMs.Value || collected.Count >= maxRows)
            {
                break;
            }
            if (cursorAfter is { } prevAfter && oldestOpen >= prevAfter)
            {
                break;
            }
            cursorAfter = oldestOpen;
        }

        return collected.Values.Take(maxRows).ToArray();
    }

    public async Task<BinanceOpenInterest> GetOpenInterestAsync(string symbol, CancellationToken cancellationToken = default)
    {
        string instId = ToOkxInstId(symbol);
        using JsonDocument document = await GetOkxDataAsync(
            "/api/v5/public/open-interest",
            $"instType=SWAP&instId={Uri.EscapeDataString(instId)}",
            cancellationToken).ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"OKX returned no open interest for {instId}.");
        }
        JsonElement item = data[0];
        if (item.TryGetProperty("instId", out JsonElement instEl)
            && (instEl.ValueKind != JsonValueKind.String
                || !StringComparer.Ordinal.Equals(instEl.GetString(), instId)))
        {
            throw new InvalidDataException($"OKX open interest instrument mismatch for {instId}.");
        }
        if (!item.TryGetProperty("oiCcy", out JsonElement oiCcy)
            || oiCcy.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
            || (oiCcy.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(oiCcy.GetString())))
        {
            throw new InvalidDataException($"OKX open interest for {instId} is missing base-currency oiCcy.");
        }
        decimal oi = ParseDecimal(oiCcy);
        long ts = ParseLong(item.GetProperty("ts"));
        return new BinanceOpenInterest(symbol.ToUpperInvariant(), oi, ts);
    }

    public async Task<IReadOnlyList<BinanceMarkPrice>> GetMarkPricesAsync(string? symbol = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            throw new ArgumentException("OKX mark-price query requires a symbol.", nameof(symbol));
        }
        string instId = ToOkxInstId(symbol);
        using JsonDocument document = await GetOkxDataAsync(
            "/api/v5/public/mark-price",
            $"instType=SWAP&instId={Uri.EscapeDataString(instId)}",
            cancellationToken).ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            return [];
        }
        JsonElement item = data[0];
        decimal markPx = ParseDecimal(item.GetProperty("markPx"));
        long ts = ParseLong(item.GetProperty("ts"));
        return [new BinanceMarkPrice(symbol.ToUpperInvariant(), markPx, markPx, markPx, 0m, ts, ts)];
    }

    public async Task<BinanceDepthSnapshot> GetDepthSnapshotAsync(string symbol, int? limit = null,
        CancellationToken cancellationToken = default)
    {
        string instId = ToOkxInstId(symbol);
        int sz = Math.Clamp(limit ?? 10, 1, 400);
        using JsonDocument document = await GetOkxDataAsync(
            "/api/v5/market/books",
            $"instId={Uri.EscapeDataString(instId)}&sz={sz.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken).ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"OKX returned no order book for {instId}.");
        }
        UtcTimestamp now = new(_timeProvider.GetUtcNow());
        JsonElement item = data[0];
        long ts = ParseLong(item.GetProperty("ts"));
        long seqId = item.TryGetProperty("seqId", out JsonElement seq) && seq.ValueKind != JsonValueKind.Null
            ? ParseLong(seq)
            : ts;
        BinanceDepthLevel[] bids = ParseBookLevels(item.GetProperty("bids"));
        BinanceDepthLevel[] asks = ParseBookLevels(item.GetProperty("asks"));
        return new BinanceDepthSnapshot(seqId, ts, ts, bids, asks, symbol.ToUpperInvariant(), now, now);
    }

    public async Task<BinanceServerTime> GetServerTimeAsync(CancellationToken cancellationToken = default)
    {
        using JsonDocument document = await GetOkxDataAsync("/api/v5/public/time", string.Empty, cancellationToken)
            .ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            throw new InvalidDataException("OKX returned no server time.");
        }
        return new BinanceServerTime(ParseLong(data[0].GetProperty("ts")));
    }

    public async Task<OIUpdate> GetOpenInterestEventAsync(string symbol, CancellationToken cancellationToken = default) =>
        (await GetOpenInterestAsync(symbol, cancellationToken).ConfigureAwait(false)).ToCoreUpdate();

    public async Task<FundingUpdate> GetMarkFundingEventAsync(string symbol, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            throw new ArgumentException("OKX mark-price query requires a symbol.", nameof(symbol));
        }
        string instId = ToOkxInstId(symbol);
        using JsonDocument document = await GetOkxDataAsync(
            "/api/v5/public/mark-price",
            $"instType=SWAP&instId={Uri.EscapeDataString(instId)}",
            cancellationToken).ConfigureAwait(false);
        JsonElement data = document.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"OKX returned no mark price for {symbol}.");
        }
        JsonElement item = data[0];
        if (item.TryGetProperty("instId", out JsonElement instEl)
            && (instEl.ValueKind != JsonValueKind.String
                || !StringComparer.Ordinal.Equals(instEl.GetString(), instId)))
        {
            throw new InvalidDataException($"OKX mark-price instrument mismatch for {instId}.");
        }
        if (!item.TryGetProperty("fundingRate", out JsonElement fundingEl)
            || fundingEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
            || (fundingEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(fundingEl.GetString())))
        {
            throw new InvalidDataException($"OKX mark-price response for {instId} does not contain observed funding rate.");
        }
        JsonElement nextFundingEl;
        if (!item.TryGetProperty("nextFundingTime", out nextFundingEl)
            && !item.TryGetProperty("fundingTime", out nextFundingEl))
        {
            throw new InvalidDataException($"OKX mark-price response for {instId} does not contain observed funding time.");
        }
        if (nextFundingEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
            || (nextFundingEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(nextFundingEl.GetString())))
        {
            throw new InvalidDataException($"OKX mark-price response for {instId} does not contain valid funding time.");
        }
        decimal markPx = ParseDecimal(item.GetProperty("markPx"));
        decimal fundingRate = ParseDecimal(fundingEl);
        long nextFundingMs = ParseLong(nextFundingEl);
        long ts = ParseLong(item.GetProperty("ts"));
        return new BinanceMarkPrice(symbol.ToUpperInvariant(), markPx, markPx, markPx, fundingRate, nextFundingMs, ts)
            .ToCoreFundingUpdate();
    }

    public async Task<IReadOnlyList<BinanceKlineIngestionResult>> GetKlineIngestionResultsAsync(
        string symbol, string interval, int? limit = null, DateTimeOffset? startTime = null,
        DateTimeOffset? endTime = null,
        IReadOnlyDictionary<BinanceKlineIdentity, BinanceKlineAcceptedRevision>? acceptedRevisions = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<BinanceKline> klines = await GetKlinesAsync(symbol, interval, limit, startTime, endTime, cancellationToken)
            .ConfigureAwait(false);
        UtcTimestamp observed = new(_timeProvider.GetUtcNow());
        List<BinanceKlineIngestionResult> results = new(klines.Count);
        for (int index = 0; index < klines.Count; index++)
        {
            BinanceKline kline = klines[index];
            BinanceKlineIdentity id = BinanceKlineIdentity.Create(symbol, kline.Timeframe, kline.OpenTimeMilliseconds);
            BinanceKlineAcceptedRevision? prior = acceptedRevisions is not null && acceptedRevisions.TryGetValue(id, out BinanceKlineAcceptedRevision? existing)
                ? existing
                : null;
            BinanceKlineSourceMetadata source = new(BinanceKlineSourceKind.Rest,
                $"okx-usdt-swap-rest:{symbol}:{interval}", null, observed, observed, index);
            results.Add(BinanceKlineIngestionBoundary.Evaluate(symbol, kline, source, prior));
        }
        return results;
    }

    public Task<BinanceExchangeInfo> GetExchangeInfoAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ExchangeInfo is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<ExchangeEligibilityMetadata>> GetExchangeEligibilityMetadataAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Eligibility metadata is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<BinancePriceTicker>> GetPriceTickersAsync(string? symbol = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Price tickers are not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<Binance24HourTicker>> Get24HourTickersAsync(string? symbol = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("24h tickers are not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<BinanceRecentTrade>> GetRecentTradesAsync(string symbol, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Recent trades REST is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<BinanceAggregateTrade>> GetAggregateTradesAsync(string symbol, long? fromId = null, long? startTimeMilliseconds = null, long? endTimeMilliseconds = null, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Aggregate trades REST is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<BinanceFundingRate>> GetFundingHistoryAsync(string symbol, long? startTimeMilliseconds = null, long? endTimeMilliseconds = null, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Funding history REST is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<BinanceFundingInfo>> GetFundingInfoAsync(string? symbol = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Funding info REST is not implemented for OKX public signal-only mode.");

    Task<BinanceDepthSnapshot> IBinanceDepthSnapshotSource.GetDepthSnapshotAsync(string symbol, int limit, CancellationToken cancellationToken) =>
        GetDepthSnapshotAsync(symbol, limit, cancellationToken);

    public Task<IReadOnlyList<Trade>> GetRecentTradeEventsAsync(string symbol, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Recent trade events REST is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<Trade>> GetAggregateTradeEventsAsync(string symbol, long? fromId = null, long? startTimeMilliseconds = null, long? endTimeMilliseconds = null, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Aggregate trade events REST is not implemented for OKX public signal-only mode.");

    public Task<IReadOnlyList<FundingUpdate>> GetFundingHistoryEventsAsync(string symbol, long? startTimeMilliseconds = null, long? endTimeMilliseconds = null, int? limit = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Funding history events REST is not implemented for OKX public signal-only mode.");

    private Task<JsonDocument> GetOkxDataAsync(string path, string query, CancellationToken cancellationToken) =>
        GetOkxDataAsync(path, query, scheduledRecovery: false, cancellationToken);

    private async Task<JsonDocument> GetOkxDataAsync(string path, string query, bool scheduledRecovery,
        CancellationToken cancellationToken)
    {
        UriBuilder builder = new(_baseUri) { Path = path, Query = query };
        using HttpRequestMessage request = new(HttpMethod.Get, builder.Uri);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        TimeSpan? retryAfter = response.Headers.RetryAfter is { Date: { } at }
            ? at - _timeProvider.GetUtcNow() : response.Headers.RetryAfter?.Delta;
        if (scheduledRecovery && !response.IsSuccessStatusCode)
            throw new OkxScheduledRestException(response.StatusCode, retryAfter);

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"OKX public API HTTP {(int)response.StatusCode} ({path}): {body}",
                null, response.StatusCode);
        }
        JsonDocument document = JsonDocument.Parse(body);
        try
        {
            string? code = document.RootElement.TryGetProperty("code", out JsonElement codeEl)
                ? codeEl.GetString()
                : null;
            if (!StringComparer.Ordinal.Equals(code, "0"))
            {
                if (scheduledRecovery) throw new OkxScheduledRestException(HttpStatusCode.BadGateway, retryAfter);
                string msg = document.RootElement.TryGetProperty("msg", out JsonElement msgEl)
                    ? msgEl.GetString() ?? "OKX error"
                    : "OKX error";
                throw new HttpRequestException(
                    $"OKX API error {code} ({path}): {msg}",
                    null, HttpStatusCode.BadGateway);
            }
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    internal static BinanceKline ParseCandleRow(JsonElement row, string interval, long intervalMs)
    {
        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 9)
        {
            throw new InvalidDataException("OKX candle row has fewer than 9 elements.");
        }
        long openMs = ParseLong(row[0]);
        decimal open = ParseDecimal(row[1]);
        decimal high = ParseDecimal(row[2]);
        decimal low = ParseDecimal(row[3]);
        decimal close = ParseDecimal(row[4]);
        decimal baseVol = ParseDecimal(row[6]);
        decimal quoteVol = ParseDecimal(row[7]);
        bool isClosed = StringComparer.Ordinal.Equals(row[8].GetString(), "1");
        long closeMs = checked(openMs + intervalMs - 1L);
        return new BinanceKline(openMs, open, high, low, close, baseVol, closeMs, quoteVol,
            tradeCount: 0, takerBuyBaseVolume: 0m, takerBuyQuoteVolume: 0m, ignore: "0",
            timeframe: interval, isClosed: isClosed);
    }

    internal static BinanceDepthLevel[] ParseBookLevels(JsonElement array)
    {
        List<BinanceDepthLevel> levels = [];
        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2)
            {
                continue;
            }
            decimal price = ParseDecimal(entry[0]);
            decimal qty = ParseDecimal(entry[1]);
            if (price > 0m && qty >= 0m)
            {
                levels.Add(new BinanceDepthLevel(price, qty));
            }
        }
        return [.. levels];
    }

    internal static decimal ParseDecimal(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => element.GetDecimal(),
        JsonValueKind.String => decimal.Parse(element.GetString()!, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Expected decimal token, got {element.ValueKind}.")
    };

    internal static long ParseLong(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => element.GetInt64(),
        JsonValueKind.String => long.Parse(element.GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Expected integer token, got {element.ValueKind}.")
    };
}

/// <summary>Public OKX v5 WebSocket streamer for live candles, mark price, trades, and full depth.</summary>
public sealed class OkxPublicWebSocketClient
{
    public static readonly Uri BusinessUri = new("wss://ws.okx.com:8443/ws/v5/business");
    public static readonly Uri PublicUri = new("wss://ws.okx.com:8443/ws/v5/public");
    private static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(45);

    private readonly TimeProvider _timeProvider;

    public OkxPublicWebSocketClient(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async IAsyncEnumerable<BinanceStreamEnvelope> ReadKlinesAsync(string symbol,
        IReadOnlyList<string> timeframes, Action<BinanceStreamDiagnostic>? onDiagnostic = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string upperSymbol = symbol.ToUpperInvariant();
        string instId = OkxPublicRestClient.ToOkxInstId(upperSymbol);
        object[] args = timeframes
            .Distinct(StringComparer.Ordinal)
            .Select(tf => (object)new { channel = "candle" + OkxPublicRestClient.ToOkxBar(tf), instId })
            .ToArray();
        string subscribePayload = JsonSerializer.Serialize(new { op = "subscribe", args });

        long sequence = 0;
        long reconnectGeneration = 0;
        TimeSpan backoff = TimeSpan.FromSeconds(1);

        while (!cancellationToken.IsCancellationRequested)
        {
            string sessionId = $"okx-business-{upperSymbol}-{++reconnectGeneration}";
            if (reconnectGeneration > 1)
            {
                onDiagnostic?.Invoke(new BinanceStreamDiagnostic(
                    BinanceStreamDiagnosticKind.Reconnect, sessionId, null, null,
                    "OKX business WebSocket reconnecting.", sequence, new UtcTimestamp(_timeProvider.GetUtcNow())));
            }

            using ClientWebSocket ws = new();
            bool connected = false;
            try
            {
                using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(BusinessUri, connectCts.Token).ConfigureAwait(false);
                await SendTextAsync(ws, subscribePayload, connectCts.Token).ConfigureAwait(false);
                connected = true;
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is WebSocketException or IOException or OperationCanceledException)
            {
                onDiagnostic?.Invoke(new BinanceStreamDiagnostic(
                    BinanceStreamDiagnosticKind.Disconnect, sessionId, null, null,
                    $"OKX business connect error: {exception.Message}", sequence,
                    new UtcTimestamp(_timeProvider.GetUtcNow())));
            }

            if (!connected)
            {
                await Task.Delay(backoff, _timeProvider, cancellationToken).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 15));
                continue;
            }

            DateTimeOffset nextPing = _timeProvider.GetUtcNow().Add(KeepaliveInterval);
            while (!cancellationToken.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                string? text;
                try
                {
                    if (_timeProvider.GetUtcNow() >= nextPing)
                    {
                        await SendTextAsync(ws, "ping", cancellationToken).ConfigureAwait(false);
                        nextPing = _timeProvider.GetUtcNow().Add(KeepaliveInterval);
                    }
                    text = await ReceiveTextAsync(ws, ReceiveTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                    && exception is WebSocketException or IOException or OperationCanceledException)
                {
                    onDiagnostic?.Invoke(new BinanceStreamDiagnostic(
                        BinanceStreamDiagnosticKind.Disconnect, sessionId, null, null,
                        $"OKX business stream interrupted: {exception.Message}", sequence,
                        new UtcTimestamp(_timeProvider.GetUtcNow())));
                    break;
                }

                if (text is null)
                {
                    break;
                }
                if (StringComparer.Ordinal.Equals(text, "pong"))
                {
                    continue;
                }

                IReadOnlyList<BinanceStreamEnvelope> envelopes;
                try
                {
                    UtcTimestamp received = new(_timeProvider.GetUtcNow());
                    envelopes = ParseCandleMessage(text, upperSymbol, sessionId, sequence, received);
                    sequence += envelopes.Count;
                }
                catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException)
                {
                    onDiagnostic?.Invoke(new BinanceStreamDiagnostic(
                        BinanceStreamDiagnosticKind.ParseError, sessionId, null, null,
                        $"OKX candle parse error: {exception.Message}", sequence,
                        new UtcTimestamp(_timeProvider.GetUtcNow())));
                    continue;
                }

                foreach (BinanceStreamEnvelope envelope in envelopes)
                {
                    yield return envelope;
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(backoff, _timeProvider, cancellationToken).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 15));
            }
        }
    }

    public async Task ReadPublicMultiLaneAsync(string symbol,
        Action<BinanceStreamEnvelope> onMarket,
        Action<BinanceOrderBookState> onBook,
        CancellationToken cancellationToken = default) =>
        await ReadPublicMultiLaneAsync(symbol, onMarket, onBook, onLiquidation: null, cancellationToken)
            .ConfigureAwait(false);

    public async Task ReadPublicMultiLaneAsync(string symbol,
        Action<BinanceStreamEnvelope> onMarket,
        Action<BinanceOrderBookState> onBook,
        Action<BinanceStreamEnvelope>? onLiquidation,
        CancellationToken cancellationToken = default)
    {
        string upperSymbol = symbol.ToUpperInvariant();
        string instId = OkxPublicRestClient.ToOkxInstId(upperSymbol);
        string subscribePayload = JsonSerializer.Serialize(new
        {
            op = "subscribe",
            args = new object[]
            {
                new { channel = "mark-price", instId },
                new { channel = "trades", instId },
                new { channel = "books", instId },
                new { channel = "liquidation-orders", instType = "SWAP" }
            }
        });

        long generation = 0;
        TimeSpan backoff = TimeSpan.FromSeconds(1);

        while (!cancellationToken.IsCancellationRequested)
        {
            string sessionId = $"okx-public-{upperSymbol}-{++generation}";
            using ClientWebSocket ws = new();
            bool connected = false;
            try
            {
                using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(PublicUri, connectCts.Token).ConfigureAwait(false);
                await SendTextAsync(ws, subscribePayload, connectCts.Token).ConfigureAwait(false);
                connected = true;
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is WebSocketException or IOException or OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"OKX public connect error ({sessionId}): {exception.GetType().Name}: {exception.Message}");
            }

            if (!connected)
            {
                await Task.Delay(backoff, _timeProvider, cancellationToken).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 15));
                continue;
            }

            long sequence = 0;
            DateTimeOffset nextPing = _timeProvider.GetUtcNow().Add(KeepaliveInterval);
            List<BinanceStreamEnvelope> marketEvents = [];
            List<BinanceOrderBookState> bookStates = [];
            List<BinanceStreamEnvelope> liquidationEvents = [];
            OkxLocalOrderBook localBook = new();

            while (!cancellationToken.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                string? text;
                try
                {
                    if (_timeProvider.GetUtcNow() >= nextPing)
                    {
                        await SendTextAsync(ws, "ping", cancellationToken).ConfigureAwait(false);
                        nextPing = _timeProvider.GetUtcNow().Add(KeepaliveInterval);
                    }
                    text = await ReceiveTextAsync(ws, ReceiveTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    break;
                }

                if (text is null)
                {
                    break;
                }
                if (StringComparer.Ordinal.Equals(text, "pong"))
                {
                    continue;
                }

                marketEvents.Clear();
                bookStates.Clear();
                liquidationEvents.Clear();
                try
                {
                    UtcTimestamp received = new(_timeProvider.GetUtcNow());
                    ParsePublicMessage(text, upperSymbol, sessionId, generation, ref received, marketEvents, bookStates, ref sequence, localBook, liquidationEvents);
                }
                catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or ArgumentException)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"OKX public message parse error ({sessionId}): {exception.GetType().Name}: {exception.Message}");
                    continue;
                }

                foreach (BinanceStreamEnvelope env in marketEvents)
                {
                    onMarket(env);
                }
                foreach (BinanceOrderBookState book in bookStates)
                {
                    onBook(book);
                }
                if (onLiquidation is not null)
                {
                    foreach (BinanceStreamEnvelope liq in liquidationEvents)
                    {
                        onLiquidation(liq);
                    }
                }
                if (localBook.NeedsResync)
                {
                    break;
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(backoff, _timeProvider, cancellationToken).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 15));
            }
        }
    }

    public static IReadOnlyList<BinanceStreamEnvelope> ParseCandleMessage(string json, string symbol,
        string sessionId, long startingSequence, UtcTimestamp receivedAt)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("arg", out JsonElement arg)
            || arg.ValueKind != JsonValueKind.Object
            || root.EnumerateObject().Count(field => field.NameEquals("arg")) != 1
            || arg.EnumerateObject().Count(field => field.NameEquals("instId")) != 1
            || arg.EnumerateObject().Count(field => field.NameEquals("channel")) != 1
            || arg.EnumerateObject().Count(field => field.NameEquals("instType")) > 1
            || !arg.TryGetProperty("instId", out JsonElement instId)
            || instId.ValueKind != JsonValueKind.String
            || !StringComparer.Ordinal.Equals(instId.GetString(), OkxPublicRestClient.ToOkxInstId(symbol))
            || (arg.TryGetProperty("instType", out JsonElement instType)
                && (instType.ValueKind != JsonValueKind.String || instType.GetString() != "SWAP"))
            || !root.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        string? channel = arg.TryGetProperty("channel", out JsonElement ch) && ch.ValueKind == JsonValueKind.String
            ? ch.GetString()
            : null;
        string? interval = channel is null ? null : OkxPublicRestClient.FromOkxChannel(channel);
        if (interval is null)
        {
            return [];
        }
        long intervalMs = OkxPublicRestClient.IntervalMilliseconds(interval);
        string streamName = BinanceSubscription.Kline(symbol, interval).StreamName;
        List<BinanceStreamEnvelope> envelopes = [];
        long seq = startingSequence;
        foreach (JsonElement row in data.EnumerateArray())
        {
            BinanceKline kline = OkxPublicRestClient.ParseCandleRow(row, interval, intervalMs);
            long eventMs = kline.IsClosed ? kline.CloseTimeMilliseconds : receivedAt.Value.ToUnixTimeMilliseconds();
            BinanceKlineEvent evt = new(symbol, eventMs, kline, streamName);
            UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(kline.CloseTimeMilliseconds));
            envelopes.Add(new BinanceStreamEnvelope(sessionId, seq++, evt, receivedAt, receivedAt, exchangeTime, json));
        }
        return envelopes;
    }

    public static void ParsePublicMessage(string json, string symbol, string sessionId, long generation,
        ref UtcTimestamp receivedAt, List<BinanceStreamEnvelope> marketEvents, List<BinanceOrderBookState> bookStates)
    {
        long sequence = generation;
        ParsePublicMessage(json, symbol, sessionId, generation, ref receivedAt, marketEvents, bookStates, ref sequence);
    }

    public static void ParsePublicMessage(string json, string symbol, string sessionId, long generation,
        ref UtcTimestamp receivedAt, List<BinanceStreamEnvelope> marketEvents, List<BinanceOrderBookState> bookStates,
        ref long sequence, OkxLocalOrderBook? localBook = null, List<BinanceStreamEnvelope>? liquidationEvents = null)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("arg", out JsonElement arg)
            || arg.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        string? channel = arg.TryGetProperty("channel", out JsonElement ch) && ch.ValueKind == JsonValueKind.String
            ? ch.GetString()
            : null;
        string? action = root.TryGetProperty("action", out JsonElement actionEl) && actionEl.ValueKind == JsonValueKind.String
            ? actionEl.GetString()
            : null;
        string expectedInstId = OkxPublicRestClient.ToOkxInstId(symbol);
        if (!StringComparer.Ordinal.Equals(channel, "liquidation-orders"))
        {
            if (arg.EnumerateObject().Count(static field => field.NameEquals("instId")) != 1
                || !arg.TryGetProperty("instId", out JsonElement instId)
                || instId.ValueKind != JsonValueKind.String
                || !StringComparer.Ordinal.Equals(instId.GetString(), expectedInstId))
            {
                return;
            }
        }
        if (StringComparer.Ordinal.Equals(channel, "mark-price"))
        {
            string streamName = BinanceSubscription.MarkPrice(symbol).StreamName;
            foreach (JsonElement item in data.EnumerateArray())
            {
                decimal markPx = OkxPublicRestClient.ParseDecimal(item.GetProperty("markPx"));
                long ts = OkxPublicRestClient.ParseLong(item.GetProperty("ts"));
                BinanceMarkPriceEvent evt = new(symbol, ts, markPx, markPx, 0m, ts, streamName);
                UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(ts));
                marketEvents.Add(new BinanceStreamEnvelope(sessionId, sequence++, evt, receivedAt, receivedAt, exchangeTime, json));
            }
        }
        else if (StringComparer.Ordinal.Equals(channel, "trades"))
        {
            string streamName = BinanceSubscription.AggregateTrade(symbol).StreamName;
            foreach (JsonElement item in data.EnumerateArray())
            {
                string? side = item.TryGetProperty("side", out JsonElement sideEl) && sideEl.ValueKind == JsonValueKind.String
                    ? sideEl.GetString()
                    : null;
                bool isBuyerMaker;
                if (StringComparer.OrdinalIgnoreCase.Equals(side, "sell"))
                {
                    isBuyerMaker = true;
                }
                else if (StringComparer.OrdinalIgnoreCase.Equals(side, "buy"))
                {
                    isBuyerMaker = false;
                }
                else
                {
                    continue;
                }
                long tradeId = OkxPublicRestClient.ParseLong(item.GetProperty("tradeId"));
                decimal px = OkxPublicRestClient.ParseDecimal(item.GetProperty("px"));
                decimal sz = OkxPublicRestClient.ParseDecimal(item.GetProperty("sz"));
                long ts = OkxPublicRestClient.ParseLong(item.GetProperty("ts"));
                BinanceAggregateTradeEvent evt = new(symbol, ts, tradeId, px, sz, tradeId, tradeId, ts, isBuyerMaker, streamName);
                UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(ts));
                marketEvents.Add(new BinanceStreamEnvelope(sessionId, sequence++, evt, receivedAt, receivedAt, exchangeTime, json));
            }
        }
        else if (StringComparer.Ordinal.Equals(channel, "books"))
        {
            OkxLocalOrderBook book = localBook ?? new OkxLocalOrderBook();
            foreach (JsonElement item in data.EnumerateArray())
            {
                BinanceOrderBookState? state = book.Apply(symbol, generation, action, item, receivedAt, ref sequence);
                if (state is not null)
                {
                    bookStates.Add(state);
                }
            }
        }
        else if (StringComparer.Ordinal.Equals(channel, "liquidation-orders"))
        {
            if (liquidationEvents is null)
            {
                return;
            }
            string streamName = BinanceSubscription.Liquidation(symbol).StreamName;
            foreach (JsonElement item in data.EnumerateArray())
            {
                string? itemInstId = item.TryGetProperty("instId", out JsonElement instEl)
                    ? instEl.GetString() : null;
                if (!StringComparer.OrdinalIgnoreCase.Equals(itemInstId, expectedInstId)
                    || !item.TryGetProperty("details", out JsonElement details)
                    || details.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (JsonElement detail in details.EnumerateArray())
                {
                    decimal bkPx = OkxPublicRestClient.ParseDecimal(detail.GetProperty("bkPx"));
                    decimal sz = OkxPublicRestClient.ParseDecimal(detail.GetProperty("sz"));
                    long ts = OkxPublicRestClient.ParseLong(detail.GetProperty("ts"));
                    if (bkPx <= 0m || sz <= 0m)
                    {
                        continue;
                    }
                    string sideText = detail.TryGetProperty("side", out JsonElement sideEl)
                        ? sideEl.GetString() ?? string.Empty : string.Empty;
                    TradeSide side = StringComparer.OrdinalIgnoreCase.Equals(sideText, "buy")
                        ? TradeSide.Buy
                        : StringComparer.OrdinalIgnoreCase.Equals(sideText, "sell")
                            ? TradeSide.Sell
                            : throw new InvalidDataException($"Unsupported OKX liquidation side '{sideText}'.");
                    BinanceLiquidationEvent evt = new(
                        symbol, ts, orderId: null, side, sz, bkPx, bkPx, sz, sz,
                        "FILLED", ts, streamName);
                    UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(ts));
                    liquidationEvents.Add(new BinanceStreamEnvelope(
                        sessionId, sequence++, evt, receivedAt, receivedAt, exchangeTime, json));
                }
            }
        }
        else if (StringComparer.Ordinal.Equals(channel, "books5"))
        {
            foreach (JsonElement item in data.EnumerateArray())
            {
                long ts = OkxPublicRestClient.ParseLong(item.GetProperty("ts"));
                long seqId = item.TryGetProperty("seqId", out JsonElement seqEl) && seqEl.ValueKind != JsonValueKind.Null
                    ? OkxPublicRestClient.ParseLong(seqEl)
                    : ts;
                BinanceDepthLevel[] bids = OkxPublicRestClient.ParseBookLevels(item.GetProperty("bids"));
                BinanceDepthLevel[] asks = OkxPublicRestClient.ParseBookLevels(item.GetProperty("asks"));
                if (bids.Length == 0 || asks.Length == 0)
                {
                    continue;
                }
                UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(ts));
                bookStates.Add(new BinanceOrderBookState(
                    symbol, BinanceOrderBookStateKind.Ready, seqId, seqId,
                    bids, asks, generation, sequence++,
                    lastEventTimeMilliseconds: ts, lastTransactionTimeMilliseconds: ts,
                    lastReceiveTime: receivedAt, lastAvailabilityTime: receivedAt, lastExchangeTime: exchangeTime,
                    snapshotReceiveTime: receivedAt, snapshotAvailabilityTime: receivedAt,
                    snapshotEventTimeMilliseconds: ts, snapshotTransactionTimeMilliseconds: ts));
            }
        }
    }

    private static Task SendTextAsync(ClientWebSocket ws, string text, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        receiveCts.CancelAfter(timeout);
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream memory = new();
        while (true)
        {
            WebSocketReceiveResult result = await ws.ReceiveAsync(buffer, receiveCts.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            memory.Write(buffer, 0, result.Count);
            if (memory.Length > 1024 * 1024)
            {
                throw new InvalidDataException("OKX WebSocket message exceeded 1 MiB limit.");
            }
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
            }
        }
    }
}

/// <summary>Maintains an in-memory OKX v5 <c>books</c> order book from snapshot + incremental updates.</summary>
public sealed class OkxLocalOrderBook
{
    public const int MaxPublishedLevels = 20;

    private readonly SortedDictionary<decimal, decimal> _bids =
        new(Comparer<decimal>.Create(static (left, right) => right.CompareTo(left)));
    private readonly SortedDictionary<decimal, decimal> _asks = [];
    private bool _initialized;
    private long _lastSeqId;
    private long _snapshotSeqId;
    private long _snapshotEventTimeMs;
    private UtcTimestamp? _snapshotReceiveTime;

    public bool NeedsResync { get; private set; }

    public BinanceOrderBookState? Apply(string symbol, long generation, string? action, JsonElement item,
        UtcTimestamp receivedAt, ref long sequence)
    {
        long ts = OkxPublicRestClient.ParseLong(item.GetProperty("ts"));
        long parsedSeqId = 0;
        bool hasSeqId = item.TryGetProperty("seqId", out JsonElement seqEl)
            && TryParseLong(seqEl, out parsedSeqId);
        long parsedPrevSeqId = 0;
        bool hasPrevSeqId = item.TryGetProperty("prevSeqId", out JsonElement prevSeqEl)
            && TryParseLong(prevSeqEl, out parsedPrevSeqId);
        BinanceDepthLevel[] bids = OkxPublicRestClient.ParseBookLevels(item.GetProperty("bids"));
        BinanceDepthLevel[] asks = OkxPublicRestClient.ParseBookLevels(item.GetProperty("asks"));
        UtcTimestamp exchangeTime = new(DateTimeOffset.FromUnixTimeMilliseconds(ts));

        if (StringComparer.Ordinal.Equals(action, "snapshot"))
        {
            if (!hasSeqId)
            {
                return ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
            }
            long snapshotSeqId = parsedSeqId;
            _bids.Clear();
            _asks.Clear();
            NeedsResync = false;
            ApplyLevels(_bids, bids);
            ApplyLevels(_asks, asks);
            _initialized = true;
            _lastSeqId = snapshotSeqId;
            _snapshotSeqId = snapshotSeqId;
            _snapshotEventTimeMs = ts;
            _snapshotReceiveTime = receivedAt;
            return BuildState(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }

        if (!StringComparer.Ordinal.Equals(action, "update") || !_initialized)
        {
            return null;
        }

        if (!hasSeqId || !hasPrevSeqId)
        {
            return ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }

        long seqId = parsedSeqId;
        long prevSeqId = parsedPrevSeqId;
        if (prevSeqId == seqId && seqId == _lastSeqId)
        {
            return bids.Length == 0 && asks.Length == 0
                ? null
                : ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }
        if (prevSeqId != _lastSeqId || seqId <= _lastSeqId)
        {
            return ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }

        ApplyLevels(_bids, bids);
        ApplyLevels(_asks, asks);
        _lastSeqId = seqId;
        return BuildState(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
    }

    private BinanceOrderBookState BuildState(string symbol, long generation, long ts, UtcTimestamp exchangeTime,
        UtcTimestamp receivedAt, ref long sequence)
    {
        if (_bids.Count == 0 || _asks.Count == 0)
        {
            return ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }
        BinanceDepthLevel[] topBids = TakeTop(_bids, MaxPublishedLevels);
        BinanceDepthLevel[] topAsks = TakeTop(_asks, MaxPublishedLevels);
        if (topBids.Length == 0 || topAsks.Length == 0 || topBids[0].Price >= topAsks[0].Price)
        {
            return ResetToRecovering(symbol, generation, ts, exchangeTime, receivedAt, ref sequence);
        }
        return new BinanceOrderBookState(
            symbol, BinanceOrderBookStateKind.Ready, _lastSeqId, _snapshotSeqId,
            topBids, topAsks, generation, sequence++,
            lastEventTimeMilliseconds: ts, lastTransactionTimeMilliseconds: ts,
            lastReceiveTime: receivedAt, lastAvailabilityTime: receivedAt, lastExchangeTime: exchangeTime,
            snapshotReceiveTime: _snapshotReceiveTime, snapshotAvailabilityTime: _snapshotReceiveTime,
            snapshotEventTimeMilliseconds: _snapshotEventTimeMs, snapshotTransactionTimeMilliseconds: _snapshotEventTimeMs);
    }

    private BinanceOrderBookState ResetToRecovering(string symbol, long generation, long ts, UtcTimestamp exchangeTime,
        UtcTimestamp receivedAt, ref long sequence)
    {
        _bids.Clear();
        _asks.Clear();
        _initialized = false;
        NeedsResync = true;
        return new BinanceOrderBookState(
            symbol, BinanceOrderBookStateKind.Recovering, _lastSeqId, _snapshotSeqId,
            [], [], generation, sequence++,
            lastEventTimeMilliseconds: ts, lastTransactionTimeMilliseconds: ts,
            lastReceiveTime: receivedAt, lastAvailabilityTime: receivedAt, lastExchangeTime: exchangeTime,
            snapshotReceiveTime: _snapshotReceiveTime, snapshotAvailabilityTime: _snapshotReceiveTime,
            snapshotEventTimeMilliseconds: _snapshotEventTimeMs, snapshotTransactionTimeMilliseconds: _snapshotEventTimeMs);
    }

    private static bool TryParseLong(JsonElement element, out long value)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt64(out value);
        }
        if (element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text)
        {
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        value = 0;
        return false;
    }

    private static void ApplyLevels(SortedDictionary<decimal, decimal> side, BinanceDepthLevel[] updates)
    {
        foreach (BinanceDepthLevel level in updates)
        {
            if (level.Quantity == 0m)
            {
                side.Remove(level.Price);
            }
            else
            {
                side[level.Price] = level.Quantity;
            }
        }
    }

    private static BinanceDepthLevel[] TakeTop(SortedDictionary<decimal, decimal> side, int maxLevels)
    {
        int count = Math.Min(side.Count, maxLevels);
        BinanceDepthLevel[] result = new BinanceDepthLevel[count];
        int index = 0;
        foreach (KeyValuePair<decimal, decimal> pair in side)
        {
            if (index >= count)
            {
                break;
            }
            result[index++] = new BinanceDepthLevel(pair.Key, pair.Value);
        }
        return result;
    }
}
