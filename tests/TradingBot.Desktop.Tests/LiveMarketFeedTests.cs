using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Exchange.Binance;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class LiveMarketFeedTests
{
    private static readonly DateTimeOffset Now = DesktopFixtures.Origin.AddMinutes(5);

    [Fact]
    public async Task ChartlessFeedSubscribesOnlyTwentyTickersAndKeepsNoCandleBuffers()
    {
        using DisplayTransport transport = new();
        await using LiveMarketFeed feed = CreateFeed(transport);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        IReadOnlyList<string> symbols = FourHourUniverse.AllSymbols;
        for (int i = 0; i < symbols.Count; i++) await transport.PushAsync(Ticker(symbols[i], 101m + i));
        using var subscription = JsonDocument.Parse(Assert.Single(transport.Subscriptions));
        var streams = subscription.RootElement.GetProperty("params").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(20, streams.Length);
        Assert.All(streams, stream => Assert.EndsWith("@ticker", stream));
        Assert.DoesNotContain(streams, stream => stream!.Contains("kline", StringComparison.Ordinal));
        for (int i = 0; i < symbols.Count; i++)
            foreach (string timeframe in new[] { "30m", "1h", "4h", "1d" })
            {
                var view = feed.Read(symbols[i], timeframe, Now);
                Assert.Equal(101m + i, view.Price);
                Assert.Empty(view.Candles);
                Assert.Equal(DataFreshness.Unknown, view.ClosedCandleFreshness);
            }
        Assert.Null(feed.Read("PEPEUSDT", "1h", Now).Price);
    }

    [Fact]
    public async Task TickerFreshnessRejectsStaleAndFutureWithoutInventingClosedCandleEvidence()
    {
        using DisplayTransport transport = new();
        TestClock clock = new(Now);
        await using LiveMarketFeed feed = new(() => Client(transport, clock), clock);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await transport.PushAsync(Ticker("BTCUSDT", 102m));
        Assert.Equal(DataFreshness.Fresh, feed.Read("BTCUSDT", "1h", clock.GetUtcNow()).TickerFreshness);
        clock.Advance(LiveMarketFeed.StaleAfter + TimeSpan.FromMilliseconds(1));
        Assert.Equal(DataFreshness.Stale, feed.Read("BTCUSDT", "1h", clock.GetUtcNow()).TickerFreshness);
        await transport.PushAsync(Ticker("BTCUSDT", 103m, clock.GetUtcNow().AddSeconds(1)));
        var future = feed.Read("BTCUSDT", "1h", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Stale, future.TickerFreshness);
        Assert.Equal(DataFreshness.Unknown, future.ClosedCandleFreshness);
        Assert.Empty(future.Candles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NetworkCloseAndExplicitReconnectResubscribeAndResume(bool manual)
    {
        using DisplayTransport first = new();
        using DisplayTransport second = new();
        Queue<DisplayTransport> transports = new([first, second]);
        await using LiveMarketFeed feed = new(() => Client(transports.Dequeue()), new TestClock(Now));
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await first.PushAsync(Ticker("BTCUSDT", 101m));
        if (manual) feed.RequestReconnect(); else first.ClosePeer();
        await second.Connected.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.Equal(DataFreshness.Stale, feed.Read("BTCUSDT", "30m", Now).TickerFreshness);
        await second.PushAsync(Ticker("BTCUSDT", 107m));
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(LiveConnectionState.Connected, value.State);
        Assert.Equal(107m, value.Price);
        Assert.Equal(DataFreshness.Fresh, value.TickerFreshness);
        Assert.Equal(DataFreshness.Unknown, value.ClosedCandleFreshness);
        Assert.Empty(value.Candles);
        Assert.Equal(1, value.Reconnects);
        Assert.DoesNotContain("kline", Assert.Single(second.Subscriptions), StringComparison.Ordinal);
        Assert.Contains("btcusdt@ticker", Assert.Single(second.Subscriptions));
    }

    [Fact]
    public async Task Http451BlocksWithoutRetryOrOperatorBypass()
    {
        using DisplayTransport transport = new(handshakeFailure: true);
        int attempts = 0;
        await using LiveMarketFeed feed = new(() => { attempts++; return Client(transport); }, new TestClock(Now));
        await feed.RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        feed.RequestReconnect();
        Assert.Equal(1, attempts);
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(LiveConnectionState.Blocked, value.State);
        Assert.Equal("http-451-no-retry", value.Reason);
        Assert.Null(value.Price);
    }

    [Fact]
    public async Task Substring451InTransientDisconnectDoesNotPermanentlyBlockFeed()
    {
        using DisplayTransport first = new(handshakeMessage: "Handshake timed out after 4510ms.");
        using DisplayTransport second = new();
        Queue<DisplayTransport> transports = new([first, second]);
        await using LiveMarketFeed feed = new(() => Client(transports.Dequeue()), new TestClock(Now));
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await second.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await second.PushAsync(Ticker("BTCUSDT", 109m));
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(LiveConnectionState.Connected, value.State);
        Assert.Equal(109m, value.Price);
        Assert.Equal(1, value.Reconnects);
    }

    private static LiveMarketFeed CreateFeed(DisplayTransport transport) => new(() => Client(transport), new TestClock(Now));
    private static BinanceMarketWebSocketClient Client(DisplayTransport transport, TimeProvider? clock = null) => new(transport,
        new BinanceWebSocketOptions
        {
            AutoReconnect = false,
            ReceiveTimeout = Timeout.InfiniteTimeSpan,
            HeartbeatInterval = Timeout.InfiniteTimeSpan,
            SessionLifetime = Timeout.InfiniteTimeSpan
        }, clock ?? new TestClock(Now));

    private static string Ticker(string symbol, decimal price, DateTimeOffset? eventAt = null) => JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
    {
        ["e"] = "24hrTicker",
        ["E"] = (eventAt ?? Now).ToUnixTimeMilliseconds(),
        ["s"] = symbol,
        ["p"] = "0",
        ["P"] = "0",
        ["w"] = price.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["x"] = "100",
        ["c"] = price.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Q"] = "1",
        ["b"] = price.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["B"] = "1",
        ["a"] = price.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["A"] = "1",
        ["o"] = "100",
        ["h"] = (price + 1m).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["l"] = "90",
        ["v"] = "10",
        ["q"] = "1000",
        ["O"] = Now.ToUnixTimeMilliseconds() - 86_400_000,
        ["C"] = Now.ToUnixTimeMilliseconds(),
        ["F"] = 1,
        ["L"] = 2,
        ["n"] = 2
    });

    private sealed class DisplayTransport(bool handshakeFailure = false, string? handshakeMessage = null) : IBinanceWebSocketTransport
    {
        private readonly Channel<(BinanceWebSocketReceiveResult Frame, TaskCompletionSource? Consumed)> _frames = Channel.CreateUnbounded<(BinanceWebSocketReceiveResult, TaskCompletionSource?)>();
        private TaskCompletionSource? _previous;
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Subscriptions { get; } = [];
        public WebSocketState State { get; private set; }
        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (handshakeFailure) throw new WebSocketException("Public handshake returned HTTP 451.");
            if (handshakeMessage is not null) throw new WebSocketException(handshakeMessage);
            State = WebSocketState.Open; Connected.TrySetResult(); return Task.CompletedTask;
        }
        public Task SendAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        { Subscriptions.Add(Encoding.UTF8.GetString(payload.Span)); return Task.CompletedTask; }
        public async Task<BinanceWebSocketReceiveResult> ReceiveAsync(CancellationToken cancellationToken)
        {
            _previous?.TrySetResult();
            var next = await _frames.Reader.ReadAsync(cancellationToken);
            _previous = next.Consumed;
            return next.Frame;
        }
        public async Task PushAsync(string json)
        {
            TaskCompletionSource consumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(_frames.Writer.TryWrite((new(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(json), true), consumed)));
            await consumed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
        public void ClosePeer() => _frames.Writer.TryWrite((new(WebSocketMessageType.Close, [], true), null));
        public Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken) { State = WebSocketState.Closed; return Task.CompletedTask; }
        public void Abort() => State = WebSocketState.Aborted;
        public void Dispose() => State = WebSocketState.Closed;
    }
}
