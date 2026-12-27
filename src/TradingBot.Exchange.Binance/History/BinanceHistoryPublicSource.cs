using System.Buffers;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core.History;

namespace TradingBot.Exchange.Binance.History;

/// <summary>Isolated public History transport. Never constructs a signal feed or private client.</summary>
public sealed class BinanceHistoryPublicSource : IHistoryPublicSource, IHistoryDisplaySource, IDisposable
{
    private readonly HttpClient http;
    private readonly HistoryTransportOptions options;
    private readonly HistoryAccessPolicy policy;
    private readonly IBinanceWebSocketTransportFactory sockets;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private DateTimeOffset nextRequest;

    public BinanceHistoryPublicSource(HistoryAccessPolicy policy, HistoryTransportOptions options,
        HttpMessageHandler? handler = null, IBinanceWebSocketTransportFactory? sockets = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(policy); ArgumentNullException.ThrowIfNull(options);
        options.Validate(); this.policy = policy; this.options = options;
        this.clock = clock ?? TimeProvider.System;
        this.sockets = sockets ?? new ClientWebSocketTransportFactory();
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<HistoryRestPage> GetClosedAsync(MarketSeriesKey series,
        HistoryTimeRange range, CancellationToken cancellationToken)
    {
        RequireSeries(series);
        HistoryDisplayPage page = await ReadClosedAsync(series, range, cancellationToken).ConfigureAwait(false);
        return new(page.Bars.Select(b => ToRevision(b, HistorySourceKind.Rest)).ToArray(), page.ArtifactId, page.RetrievedAt, page.Issues, page.PayloadBytes);
    }

    public async Task<HistoryDisplayPage> GetDisplayClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken)
    {
        try { return await ReadClosedAsync(series, range, cancellationToken, publicDisplay: true).ConfigureAwait(false); }
        catch (HistorySourceException error) when (error.HttpStatus is 429 or 418)
        { throw new HistorySourceException(error.HttpStatus, error.RetryAt, true); }
    }

    private async Task<HistoryDisplayPage> ReadClosedAsync(MarketSeriesKey series, HistoryTimeRange range,
        CancellationToken cancellationToken, bool publicDisplay = false)
    {
        RequireDisplaySeries(series); policy.RequireAllowed(series, range);
        long expected = series.Interval.CountBars(range);
        if (expected > options.PageBars) throw new ArgumentOutOfRangeException(nameof(range));
        if (range.EndExclusiveUtc > clock.GetUtcNow()) throw new InvalidOperationException("REST range is not closed yet.");
        // The read-only Spot chart uses Binance's documented market-data-only host, not trading or account access.
        string endpoint = series.Product != HistoryMarketProduct.Spot ? "https://fapi.binance.com/fapi/v1/klines"
            : publicDisplay ? "https://data-api.binance.vision/api/v3/klines" : "https://api.binance.com/api/v3/klines";
        string query = string.Create(CultureInfo.InvariantCulture,
            $"?symbol={Uri.EscapeDataString(series.Instrument)}&interval={series.Interval.Code}&startTime={range.StartUtc.ToUnixTimeMilliseconds()}&endTime={range.EndExclusiveUtc.ToUnixTimeMilliseconds() - 1}&limit={expected}");
        await requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TimeSpan wait = nextRequest - clock.GetUtcNow();
            if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, cancellationToken).ConfigureAwait(false);
            nextRequest = clock.GetUtcNow() + options.MinimumRequestInterval;
            using CancellationTokenSource deadline = new(options.RequestTimeout, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            using HttpRequestMessage request = new(HttpMethod.Get, endpoint + query);
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                DateTimeOffset? retry = response.Headers.RetryAfter?.Date;
                if (response.Headers.RetryAfter?.Delta is { } delta) retry = clock.GetUtcNow() + delta;
                if (status is 429 or 418)
                {
                    retry = retry is { } value && value > clock.GetUtcNow() ? value : clock.GetUtcNow().AddMinutes(5);
                    if (retry > nextRequest) nextRequest = retry.Value;
                }
                throw new HistorySourceException(status, retry, status == 408 || status >= 500);
            }
            if (response.Headers.Date is { } serverAt && (serverAt - clock.GetUtcNow()).Duration() > options.MaximumClockSkew)
                throw new InvalidDataException("Public History source clock exceeds the explicit skew budget.");
            using Stream stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            ArrayBufferWriter<byte> bytes = new();
            while (true)
            {
                Memory<byte> buffer = bytes.GetMemory(Math.Min(8192, options.MaximumResponseBytes + 1 - bytes.WrittenCount));
                int read = await stream.ReadAsync(buffer[..Math.Min(buffer.Length, options.MaximumResponseBytes + 1 - bytes.WrittenCount)], linked.Token).ConfigureAwait(false);
                if (read == 0) break;
                bytes.Advance(read);
                if (bytes.WrittenCount > options.MaximumResponseBytes) throw new InvalidDataException("REST response byte budget exceeded.");
            }
            DateTimeOffset receivedAt = clock.GetUtcNow();
            string payloadHash = Convert.ToHexStringLower(SHA256.HashData(bytes.WrittenSpan));
            string artifact = endpoint + query + "#sha256=" + payloadHash;
            using JsonDocument document = JsonDocument.Parse(bytes.WrittenMemory);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > expected)
                throw new InvalidDataException("Unexpected History kline response shape/row count.");
            List<HistoryDisplayBar> bars = [];
            List<HistoryRestIssue> issues = [];
            HashSet<DateTimeOffset> identities = [];
            DateTimeOffset? previous = null;
            foreach (JsonElement row in document.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 12)
                    throw new InvalidDataException("History kline needs twelve fields.");
                BinanceKline kline = new(row[0].GetInt64(), Number(row[1]), Number(row[2]), Number(row[3]), Number(row[4]),
                    Number(row[5]), row[6].GetInt64(), Number(row[7]), row[8].GetInt64(), Number(row[9]), Number(row[10]),
                    row[11].GetString() ?? throw new JsonException("Missing Binance unused field."), series.Interval.Code, true);
                DateTimeOffset open = DateTimeOffset.FromUnixTimeMilliseconds(kline.OpenTimeMilliseconds);
                series.Interval.RequireBoundary(open);
                DateTimeOffset end = series.Interval.EndExclusive(open);
                if (!range.Contains(open) || end > range.EndExclusiveUtc || end > receivedAt || previous >= open)
                    throw new InvalidDataException("REST kline escapes range, clock or ascending unique order.");
                previous = open; identities.Add(open);
                if (kline.CloseTimeMilliseconds != end.ToUnixTimeMilliseconds() - 1)
                {
                    issues.Add(new(open, "invalid-native-close-clock", row.GetRawText()));
                    continue;
                }
                bars.Add(ToDisplay(series, kline, artifact, payloadHash, receivedAt, null));
            }
            for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = series.Interval.EndExclusive(open))
                if (!identities.Contains(open)) issues.Add(new(open, "source-returned-no-row", null));
            return new(bars, artifact, receivedAt, issues, bytes.WrittenCount);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HistorySourceException(null, null, true);
        }
        catch (HttpRequestException)
        {
            throw new HistorySourceException(null, null, true);
        }
        finally { requestGate.Release(); }
    }

    public async Task<IHistoryKlineSession> ConnectAsync(MarketSeriesKey series, CancellationToken cancellationToken)
    {
        RequireSeries(series);
        return await ConnectCoreAsync(series, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IHistoryDisplaySession> ConnectDisplayAsync(MarketSeriesKey series, CancellationToken cancellationToken)
    {
        RequireDisplaySeries(series);
        try { return await ConnectCoreAsync(series, cancellationToken, publicDisplay: true).ConfigureAwait(false); }
        catch (HistorySourceException error) when (error.HttpStatus is 429 or 418)
        { throw new HistorySourceException(error.HttpStatus, error.RetryAt, true); }
    }

    private async Task<Session> ConnectCoreAsync(MarketSeriesKey series, CancellationToken cancellationToken,
        bool publicDisplay = false)
    {
        // The entire current forming interval must be explicitly granted, including its future close.
        DateTimeOffset open = series.Interval.Floor(clock.GetUtcNow());
        policy.RequireAllowed(series, new(open, series.Interval.EndExclusive(open)));
        string prefix = series.Product != HistoryMarketProduct.Spot ? "wss://fstream.binance.com/market/ws/"
            : publicDisplay ? "wss://data-stream.binance.vision/ws/" : "wss://stream.binance.com:9443/ws/";
        Uri uri = new(prefix + series.Instrument.ToLowerInvariant() + "@kline_" + series.Interval.Code);
        IBinanceWebSocketTransport transport = sockets.Create();
        try
        {
            using CancellationTokenSource deadline = new(options.RequestTimeout, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            await transport.ConnectAsync(uri, linked.Token).ConfigureAwait(false);
            return new Session(transport, series, options, policy, clock);
        }
        catch (Exception) when (transport is IBinanceWebSocketHandshakeStatus { HttpStatus: >= 300 })
        {
            var failure = (IBinanceWebSocketHandshakeStatus)transport;
            int status = failure.HttpStatus!.Value;
            string? retryAfter = failure.RetryAfter;
            transport.Dispose();
            DateTimeOffset now = clock.GetUtcNow();
            DateTimeOffset? retry = long.TryParse(retryAfter, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
                && seconds >= 0 && seconds <= (DateTimeOffset.MaxValue - now).TotalSeconds
                ? now.AddSeconds(seconds)
                : DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at) ? at : null;
            if (status is 429 or 418 && retry is null) retry = now.AddMinutes(5);
            throw new HistorySourceException(status, retry, status == 408 || status >= 500);
        }
        catch { transport.Dispose(); throw; }
    }

    public static void RequireSeries(MarketSeriesKey series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Venue != "BINANCE" || series.SeriesKind != HistorySeriesKind.Native
            || series.Interval.Code is not ("1h" or "1d"))
            throw new ArgumentException("Public History supports native Binance 1h/1d series only.", nameof(series));
    }

    public static void RequireDisplaySeries(MarketSeriesKey series)
    {
        ArgumentNullException.ThrowIfNull(series);
        bool native = series.Interval.Code is "1h" or "1d";
        if (series.Venue != "BINANCE" || series.Interval.Code is not ("1h" or "4h" or "1d" or "1w" or "1M")
            || series.SeriesKind != (native ? HistorySeriesKind.Native : HistorySeriesKind.Derived))
            throw new ArgumentException("Unsupported Binance chart display selection.", nameof(series));
    }

    private static HistoryBarRevision ToRevision(HistoryDisplayBar bar, HistorySourceKind kind)
    {
        HistorySourceReceipt source = new(kind, bar.ArtifactId, bar.RawInterval, bar.ReceivedAt, bar.ReceivedAt, bar.EndExclusiveUtc,
            kind == HistorySourceKind.Rest ? "rest-retrieved-modeled-close-v1" : "ws-received-exchange-E-ms-in-artifact-v1");
        return new(new(bar.Series, bar.OpenUtc), bar.Values, new([source]), null);
    }

    private static HistoryDisplayBar ToDisplay(MarketSeriesKey series, BinanceKline value, string artifact, string payloadHash,
        DateTimeOffset received, DateTimeOffset? exchange)
    {
        HistoryRawInterval raw = new(value.OpenTimeMilliseconds, value.CloseTimeMilliseconds, HistoryTimestampUnit.Milliseconds);
        series.Interval.RequireBoundary(raw.OpenUtc);
        if (raw.EndExclusiveUtc != series.Interval.EndExclusive(raw.OpenUtc)) throw new InvalidDataException("Display candle close boundary mismatch.");
        return new(series, raw, new(value.Open, value.High, value.Low, value.Close, value.Volume, value.QuoteAssetVolume,
            value.TradeCount, value.TakerBuyBaseVolume, value.TakerBuyQuoteVolume), value.IsClosed, exchange, received, artifact, payloadHash);
    }

    private static decimal Number(JsonElement element)
    {
        string text = element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
        // Parsing decimal may round. Verify exact numeric value using the existing lossless archive rule.
        decimal value = decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        string normalized = text.TrimStart('+');
        if (normalized.Contains('.', StringComparison.Ordinal)) normalized = normalized.TrimEnd('0').TrimEnd('.');
        if (normalized == "-0") normalized = "0";
        if (!string.Equals(value.ToString("0.############################", CultureInfo.InvariantCulture), normalized, StringComparison.Ordinal))
            throw new InvalidDataException("Lossy History decimal.");
        return value;
    }

    private sealed class Session(IBinanceWebSocketTransport transport, MarketSeriesKey series, HistoryTransportOptions options,
        HistoryAccessPolicy policy, TimeProvider clock) : IHistoryKlineSession, IHistoryDisplaySession
    {
        private readonly string sessionId = Guid.NewGuid().ToString("N");
        public async Task<HistoryMarketUpdate?> ReceiveAsync(CancellationToken cancellationToken)
        {
            HistoryDisplayBar? bar = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return bar is null ? null : new(ToRevision(bar, HistorySourceKind.WebSocket), bar.IsClosed, bar.ExchangeAt!.Value, bar.ReceivedAt);
        }

        Task<HistoryDisplayBar?> IHistoryDisplaySession.ReceiveAsync(CancellationToken token) => ReadAsync(token);

        private async Task<HistoryDisplayBar?> ReadAsync(CancellationToken cancellationToken)
        {
            ArrayBufferWriter<byte> bytes = new();
            using CancellationTokenSource deadline = new(options.RequestTimeout, clock);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            while (true)
            {
                BinanceWebSocketReceiveResult frame = await transport.ReceiveAsync(linked.Token).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return null;
                if (frame.MessageType != WebSocketMessageType.Text || frame.Payload.Length + bytes.WrittenCount > options.MaximumMessageBytes)
                    throw new InvalidDataException("WS type/message byte budget exceeded.");
                bytes.Write(frame.Payload);
                if (frame.EndOfMessage) break;
            }
            DateTimeOffset received = clock.GetUtcNow();
            using JsonDocument document = JsonDocument.Parse(bytes.WrittenMemory);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("data", out JsonElement data)) root = data;
            if (root.GetProperty("e").GetString() == "serverShutdown") return null;
            if (root.GetProperty("e").GetString() != "kline" || root.GetProperty("s").GetString() != series.Instrument)
                throw new InvalidDataException("Unexpected History WS event/symbol.");
            JsonElement k = root.GetProperty("k");
            if (k.GetProperty("s").GetString() != series.Instrument || k.GetProperty("i").GetString() != series.Interval.Code)
                throw new InvalidDataException("Unexpected History WS kline identity.");
            DateTimeOffset exchange = DateTimeOffset.FromUnixTimeMilliseconds(root.GetProperty("E").GetInt64());
            if (exchange > received + options.MaximumClockSkew) throw new InvalidDataException("Future WS exchange clock.");
            bool closed = k.GetProperty("x").GetBoolean();
            BinanceKline value = new(k.GetProperty("t").GetInt64(), Number(k.GetProperty("o")), Number(k.GetProperty("h")),
                Number(k.GetProperty("l")), Number(k.GetProperty("c")), Number(k.GetProperty("v")), k.GetProperty("T").GetInt64(),
                Number(k.GetProperty("q")), k.GetProperty("n").GetInt64(), Number(k.GetProperty("V")), Number(k.GetProperty("Q")),
                k.GetProperty("B").GetRawText(), series.Interval.Code, closed);
            string payloadHash = Convert.ToHexStringLower(SHA256.HashData(bytes.WrittenSpan));
            string artifact = "binance-public-ws-v1/" + sessionId + "/E-ms=" + root.GetProperty("E").GetRawText() + "/sha256=" + payloadHash;
            HistoryDisplayBar bar = ToDisplay(series, value, artifact, payloadHash, received, exchange);
            policy.RequireAllowed(series, new(bar.OpenUtc, bar.EndExclusiveUtc));
            if (closed && (bar.EndExclusiveUtc > received || bar.EndExclusiveUtc > exchange))
                throw new InvalidDataException("WS closed flag precedes the close boundary.");
            return bar;
        }
        public void Dispose() => transport.Dispose();
    }

    public void Dispose() { http.Dispose(); requestGate.Dispose(); }
}
