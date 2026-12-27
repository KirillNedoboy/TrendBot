using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance;
using TradingBot.Exchange.Binance.History;
using Xunit;

namespace TradingBot.Exchange.Binance.Tests;

public sealed class HistoryPublicSourceTests
{
    private static readonly DateTimeOffset Origin = new(2024, 3, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryTransportOptions Options = new(24, 32768, 4096, TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData(HistoryMarketProduct.Spot, "data-api.binance.vision", "data-stream.binance.vision")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "fapi.binance.com", "fstream.binance.com")]
    public async Task MarketDisplaySelectsItsOwnPublicEndpoints(HistoryMarketProduct product, string rest, string ws)
    {
        MarketSeriesKey series = Market(product);
        var range = new HistoryTimeRange(Origin, Origin.AddHours(1));
        var grant = new HistoryTimeRange(range.StartUtc, range.EndExclusiveUtc.AddHours(1));
        Handler handler = new(() => new(HttpStatusCode.OK) { Content = new StringContent("[" + Row(range) + "]") });
        Socket socket = new([]);
        using BinanceHistoryPublicSource source = new(Policy(series, grant), Options, handler,
            new DelegateBinanceWebSocketTransportFactory(() => socket), new Clock(range.EndExclusiveUtc));
        var page = await source.GetDisplayClosedAsync(series, range, TestContext.Current.CancellationToken);
        using var session = await source.ConnectDisplayAsync(series, TestContext.Current.CancellationToken);
        Assert.Equal(rest, Assert.Single(handler.Requests).Host);
        Assert.Equal(ws, socket.Uri!.Host);
        Assert.Equal(product, Assert.Single(page.Bars).Series.Product);
    }

    [Fact]
    public async Task RefusedFuturesDisplayDoesNotFallBackToSpot()
    {
        MarketSeriesKey series = Market(HistoryMarketProduct.UsdMPerpetual);
        var range = new HistoryTimeRange(Origin, Origin.AddHours(1));
        Handler handler = new(() => new((HttpStatusCode)451));
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler, clock: new Clock(range.EndExclusiveUtc));
        var error = await Assert.ThrowsAsync<HistorySourceException>(() => source.GetDisplayClosedAsync(series, range,
            TestContext.Current.CancellationToken));
        Assert.False(error.Transient);
        Assert.Equal("fapi.binance.com", Assert.Single(handler.Requests).Host);
    }


    [Theory]
    [InlineData(HistoryMarketProduct.Spot, "1h", "api.binance.com", "/api/v3/klines")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1h", "fapi.binance.com", "/fapi/v1/klines")]
    [InlineData(HistoryMarketProduct.Spot, "1d", "api.binance.com", "/api/v3/klines")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1d", "fapi.binance.com", "/fapi/v1/klines")]
    public async Task RestKeepsProductRawBoundariesAndAllExactFields(HistoryMarketProduct product, string interval, string host, string path)
    {
        MarketSeriesKey series = Market(product, interval);
        HistoryTimeRange range = new(Origin, series.Interval.EndExclusive(Origin));
        Handler handler = new(() => new(HttpStatusCode.OK) { Content = new StringContent("[" + Row(range) + "]") });
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler, clock: new Clock(range.EndExclusiveUtc.AddSeconds(1)));
        HistoryRestPage page = await source.GetClosedAsync(series, range, TestContext.Current.CancellationToken);
        HistoryBarRevision bar = Assert.Single(page.Bars);
        Assert.Equal(Encoding.UTF8.GetByteCount("[" + Row(range) + "]"), page.PayloadBytes);
        Assert.Equal(host, Assert.Single(handler.Requests).Host); Assert.Equal(path, handler.Requests[0].AbsolutePath);
        Assert.Contains("endTime=" + (range.EndExclusiveUtc.ToUnixTimeMilliseconds() - 1).ToString(CultureInfo.InvariantCulture), handler.Requests[0].Query, StringComparison.Ordinal);
        Assert.Equal(100.00000001m, bar.Values.Open); Assert.Equal(120m, bar.Values.High); Assert.Equal(90m, bar.Values.Low);
        Assert.Equal(105.25m, bar.Values.Close); Assert.Equal(2.12345678m, bar.Values.Volume);
        Assert.Equal(212.34567890123456m, bar.Values.QuoteVolume); Assert.Equal(7, bar.Values.TradeCount);
        Assert.Equal(1.12345678m, bar.Values.TakerBuyBaseVolume); Assert.Equal(110.12345678m, bar.Values.TakerBuyQuoteVolume);
        Assert.Equal(range.EndExclusiveUtc, bar.EndExclusiveUtc); Assert.Equal(HistoryTimestampUnit.Milliseconds, bar.Sources[0].RawInterval.Unit);
        Assert.Equal(HistorySourceKind.Rest, bar.Sources[0].Kind);
    }

    [Fact]
    public async Task MalformedNativeClockAndMissingRowsKeepValidRowsAndExactSourceEvidence()
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(3));
        string invalid = Row(new(Origin.AddHours(1), Origin.AddHours(2))).Replace(
            (Origin.AddHours(2).ToUnixTimeMilliseconds() - 1).ToString(CultureInfo.InvariantCulture),
            Origin.AddHours(1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        string body = "[" + Row(new(Origin, Origin.AddHours(1))) + "," + invalid + "]";
        Handler handler = new(() => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler, clock: new Clock(range.EndExclusiveUtc));
        HistoryRestPage page = await source.GetClosedAsync(series, range, TestContext.Current.CancellationToken);
        Assert.Equal(Origin, Assert.Single(page.Bars).Key.OpenUtc);
        Assert.Equal(2, page.Issues.Count);
        Assert.Equal(invalid, page.Issues[0].RawRow); Assert.Equal("invalid-native-close-clock", page.Issues[0].Code);
        Assert.Equal(Origin.AddHours(2), page.Issues[1].OpenUtc); Assert.Null(page.Issues[1].RawRow);
        Assert.Contains("#sha256=", page.ArtifactId, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(418)]
    [InlineData(451)]
    [InlineData(503)]
    public async Task RefusalsDoNotRetryOrFollowAnAlternateEndpoint(int status)
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(1));
        DateTimeOffset now = range.EndExclusiveUtc;
        Handler handler = new(() =>
        {
            HttpResponseMessage response = new((HttpStatusCode)status);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(20)); return response;
        });
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler, clock: new Clock(now));
        HistorySourceException failure = await Assert.ThrowsAsync<HistorySourceException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        Assert.Equal(status, failure.HttpStatus); Assert.Single(handler.Requests);
        Assert.Equal(now.AddSeconds(20), failure.RetryAt); Assert.Equal(status >= 500, failure.Transient);
    }

    [Theory]
    [InlineData("lossy")]
    [InlineData("duplicate")]
    [InlineData("oversize")]
    [InlineData("future")]
    [InlineData("clock")]
    public async Task InvalidRowsAndResourcesNeverReturnAcceptedHistory(string defect)
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(1));
        string row = Row(range);
        string body = defect switch
        {
            "lossy" => "[" + row.Replace("100.00000001", "100.000000000000000000000000001", StringComparison.Ordinal) + "]",
            "duplicate" => "[" + row + "," + row + "]",
            "oversize" => new string(' ', 40000),
            _ => "[" + row + "]"
        };
        Handler handler = new(() =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StringContent(body) };
            if (defect == "clock") response.Headers.Date = Origin.AddDays(10); return response;
        });
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler,
            clock: new Clock(defect == "future" ? Origin.AddMinutes(59) : range.EndExclusiveUtc));
        if (defect == "future")
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        Assert.Equal(defect == "future" ? 0 : 1, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HistoryMarketProduct.Spot, "stream.binance.com", "/ws/btcusdt@kline_1h")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "fstream.binance.com", "/market/ws/btcusdt@kline_1h")]
    public async Task WsFragmentsPreserveClosedFormingAndExchangeReceiveClocks(HistoryMarketProduct product, string host, string path)
    {
        MarketSeriesKey series = Market(product); HistoryTimeRange range = new(Origin, Origin.AddHours(3));
        Clock clock = new(Origin.AddHours(1));
        byte[] closed = Encoding.UTF8.GetBytes(Ws(Origin, true));
        byte[] forming = Encoding.UTF8.GetBytes(Ws(Origin.AddHours(1), false));
        Socket socket = new([new(WebSocketMessageType.Text, closed.AsMemory(0, 20), false),
            new(WebSocketMessageType.Text, closed.AsMemory(20), true), new(WebSocketMessageType.Text, forming, true)]);
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options,
            new Handler(() => throw new InvalidOperationException()), new DelegateBinanceWebSocketTransportFactory(() => socket), clock);
        using IHistoryKlineSession session = await source.ConnectAsync(series, TestContext.Current.CancellationToken);
        Assert.Equal(host, socket.Uri!.Host); Assert.Equal(path, socket.Uri.AbsolutePath);
        HistoryMarketUpdate first = (await session.ReceiveAsync(TestContext.Current.CancellationToken))!;
        Assert.True(first.IsClosed); Assert.Equal(Origin.AddHours(1), first.ExchangeAt);
        Assert.Equal(clock.Now, first.ReceivedAt); Assert.Equal(HistorySourceKind.WebSocket, first.Revision.Sources[0].Kind);
        Assert.Contains("/E-ms=", first.Revision.Sources[0].ArtifactId, StringComparison.Ordinal);
        HistoryMarketUpdate second = (await session.ReceiveAsync(TestContext.Current.CancellationToken))!;
        Assert.False(second.IsClosed); Assert.Equal(Origin.AddHours(1), second.Revision.Key.OpenUtc);
    }

    [Theory]
    [InlineData("symbol")]
    [InlineData("interval")]
    [InlineData("premature")]
    [InlineData("bytes")]
    public async Task WsRejectsBadIdentityPrematureCloseAndOversizedMessages(string defect)
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(3));
        string message = defect switch
        {
            "symbol" => Ws(Origin, true).Replace("BTCUSDT", "ETHUSDT", StringComparison.Ordinal),
            "interval" => Ws(Origin, true).Replace("1h", "1d", StringComparison.Ordinal),
            "premature" => Ws(Origin.AddHours(1), true),
            _ => new string('x', 5000)
        };
        Socket socket = new([new(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(message), true)]);
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options,
            new Handler(() => throw new InvalidOperationException()), new DelegateBinanceWebSocketTransportFactory(() => socket), new Clock(Origin.AddHours(1)));
        using IHistoryKlineSession session = await source.ConnectAsync(series, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReceiveAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeniedHistoricalAndLiveRangesAreRejectedBeforeAnyTransport()
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(1));
        Handler handler = new(() => throw new InvalidOperationException());
        int sockets = 0;
        using BinanceHistoryPublicSource source = new(new([], []), Options, handler,
            new DelegateBinanceWebSocketTransportFactory(() => { sockets++; throw new InvalidOperationException(); }), new Clock(Origin.AddHours(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ConnectAsync(series, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests); Assert.Equal(0, sockets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterDateOrDeltaEstablishesCooldownBeforeAnotherRequest(bool absolute)
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(1));
        DateTimeOffset now = range.EndExclusiveUtc;
        Handler handler = new(() =>
        {
            HttpResponseMessage response = new((HttpStatusCode)429);
            response.Headers.RetryAfter = absolute ? new(now.AddMinutes(2)) : new(TimeSpan.FromMinutes(2));
            return response;
        });
        using BinanceHistoryPublicSource source = new(Policy(series, range), Options, handler, clock: new Clock(now));
        HistorySourceException failure = await Assert.ThrowsAsync<HistorySourceException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        Assert.Equal(now.AddMinutes(2), failure.RetryAt);
        using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetClosedAsync(series, range, stop.Token));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RequestDeadlineIsTransientButExternalCancellationDoesNotRetry()
    {
        MarketSeriesKey series = Market(); HistoryTimeRange range = new(Origin, Origin.AddHours(1));
        HangingHandler handler = new();
        using BinanceHistoryPublicSource source = new(Policy(series, range),
            Options with { RequestTimeout = TimeSpan.FromMilliseconds(20) }, handler, clock: new Clock(range.EndExclusiveUtc));
        HistorySourceException failure = await Assert.ThrowsAsync<HistorySourceException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
        Assert.True(failure.Transient); Assert.Equal(1, handler.Requests);
        using CancellationTokenSource stop = new(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetClosedAsync(series, range, stop.Token));
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(HistoryMarketProduct.Spot, "1h")]
    [InlineData(HistoryMarketProduct.Spot, "4h")]
    [InlineData(HistoryMarketProduct.Spot, "1d")]
    [InlineData(HistoryMarketProduct.Spot, "1w")]
    [InlineData(HistoryMarketProduct.Spot, "1M")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1h")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "4h")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1d")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1w")]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, "1M")]
    public async Task DisplaySupportsAllChartTimeframesWithoutWideningCanonicalAcquisition(HistoryMarketProduct product, string interval)
    {
        BarInterval timeframe = new(interval);
        MarketSeriesKey series = new("BINANCE", product, "BTCUSDT", timeframe,
            interval is "1h" or "1d" ? HistorySeriesKind.Native : HistorySeriesKind.Derived, BarInterval.CalendarVersion);
        DateTimeOffset open = timeframe.Floor(Origin), end = timeframe.EndExclusive(open), now = end.AddSeconds(1);
        HistoryTimeRange range = new(open, end);
        Handler handler = new(() => new(HttpStatusCode.OK) { Content = new StringContent("[" + Row(range) + "]") });
        Socket socket = new([new(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(Ws(end, false, interval, now)), true)]);
        using BinanceHistoryPublicSource source = new(Policy(series, new(open, timeframe.EndExclusive(end))), Options, handler,
            new DelegateBinanceWebSocketTransportFactory(() => socket), new Clock(now));
        HistoryDisplayPage page = await source.GetDisplayClosedAsync(series, range, TestContext.Current.CancellationToken);
        HistoryDisplayBar closed = Assert.Single(page.Bars);
        Assert.Equal(range.EndExclusiveUtc, closed.EndExclusiveUtc); Assert.Null(closed.ExchangeAt);
        Assert.Equal(100.00000001m, closed.Values.Open); Assert.Equal(212.34567890123456m, closed.Values.QuoteVolume);
        Assert.Equal(64, closed.PayloadHash.Length);
        using IHistoryDisplaySession session = await source.ConnectDisplayAsync(series, TestContext.Current.CancellationToken);
        HistoryDisplayBar forming = (await session.ReceiveAsync(TestContext.Current.CancellationToken))!;
        Assert.False(forming.IsClosed); Assert.Equal(series, forming.Series);
        Assert.Equal(end, forming.OpenUtc); Assert.Equal(timeframe.EndExclusive(end), forming.EndExclusiveUtc);
        Assert.Equal(now, forming.ExchangeAt); Assert.Equal(105.25m, forming.Values.Close);
        Assert.EndsWith("@kline_" + interval, socket.Uri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(product == HistoryMarketProduct.Spot ? "data-stream.binance.vision" : "fstream.binance.com", socket.Uri.Host);
        if (series.SeriesKind == HistorySeriesKind.Derived)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => source.GetClosedAsync(series, range, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => source.ConnectAsync(series, TestContext.Current.CancellationToken));
            Assert.Single(handler.Requests);
        }
    }

    [Theory]
    [InlineData(451, false)]
    [InlineData(403, false)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    public async Task DisplayHandshakePreservesRefusalAndRetryAfterWithoutTryingAnotherEndpoint(int status, bool transient)
    {
        MarketSeriesKey series = Market();
        Socket socket = new([]) { FailureStatus = status, FailureRetryAfter = "120" };
        DateTimeOffset now = Origin.AddMinutes(1);
        using BinanceHistoryPublicSource source = new(Policy(series, new(Origin, Origin.AddHours(1))), Options,
            new Handler(() => throw new InvalidOperationException()), new DelegateBinanceWebSocketTransportFactory(() => socket), new Clock(now));
        HistorySourceException failure = await Assert.ThrowsAsync<HistorySourceException>(() => source.ConnectDisplayAsync(series, TestContext.Current.CancellationToken));
        Assert.Equal(status, failure.HttpStatus); Assert.Equal(transient, failure.Transient);
        Assert.Equal(now.AddSeconds(120), failure.RetryAt); Assert.True(socket.Disposed);
        Assert.Equal("data-stream.binance.vision", socket.Uri!.Host);
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The request must be cancelled.");
        }
    }

    private static MarketSeriesKey Market(HistoryMarketProduct product = HistoryMarketProduct.Spot, string interval = "1h") =>
        new("BINANCE", product, "BTCUSDT", new(interval), HistorySeriesKind.Native, BarInterval.CalendarVersion);
    private static HistoryAccessPolicy Policy(MarketSeriesKey series, HistoryTimeRange range) => new([new(series, range)], []);
    private static string Row(HistoryTimeRange range) => JsonSerializer.Serialize(new object[]
    {
        range.StartUtc.ToUnixTimeMilliseconds(), "100.00000001", "120", "90", "105.25", "2.12345678",
        range.EndExclusiveUtc.ToUnixTimeMilliseconds() - 1, "212.34567890123456", 7, "1.12345678", "110.12345678", "0"
    });
    private static string Ws(DateTimeOffset open, bool closed, string interval = "1h", DateTimeOffset? exchange = null) => JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
    {
        ["e"] = "kline",
        ["E"] = (exchange ?? Origin.AddHours(1)).ToUnixTimeMilliseconds(),
        ["s"] = "BTCUSDT",
        ["k"] = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["t"] = open.ToUnixTimeMilliseconds(),
            ["T"] = new BarInterval(interval).EndExclusive(open).ToUnixTimeMilliseconds() - 1,
            ["s"] = "BTCUSDT",
            ["i"] = interval,
            ["o"] = "100",
            ["h"] = "120",
            ["l"] = "90",
            ["c"] = "105.25",
            ["v"] = "2",
            ["q"] = "210",
            ["n"] = 7,
            ["V"] = "1",
            ["Q"] = "105",
            ["B"] = "0",
            ["x"] = closed
        }
    });
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!); return Task.FromResult(response());
        }
    }
    private sealed class Socket(IEnumerable<BinanceWebSocketReceiveResult> frames) : IBinanceWebSocketTransport, IBinanceWebSocketHandshakeStatus
    {
        private readonly Queue<BinanceWebSocketReceiveResult> queue = new(frames);
        internal Uri? Uri { get; private set; }
        internal int? FailureStatus { get; init; }
        internal string? FailureRetryAfter { get; init; }
        internal bool Disposed { get; private set; }
        public int? HttpStatus => FailureStatus;
        public string? RetryAfter => FailureRetryAfter;
        public WebSocketState State => WebSocketState.Open;
        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            Uri = uri;
            if (FailureStatus is not null) throw new WebSocketException(WebSocketError.Faulted);
            return Task.CompletedTask;
        }
        public Task<BinanceWebSocketReceiveResult> ReceiveAsync(CancellationToken cancellationToken) => Task.FromResult(queue.Dequeue());
        public Task SendAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public void Abort() { }
        public void Dispose() => Disposed = true;
    }
}
