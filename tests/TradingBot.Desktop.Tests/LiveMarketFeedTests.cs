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
    public async Task IntrabarUpdatesReplaceTheFormingCandleAndDoNotBecomeCoreBars()
    {
        using DisplayTransport transport = new();
        await using LiveMarketFeed feed = CreateFeed(transport);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 101m, 1));
        LiveMarketView first = feed.Read("BTCUSDT", "30m", Now);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 103m, 2));
        LiveMarketView second = feed.Read("BTCUSDT", "30m", Now);
        LiveCandle current = Assert.Single(second.Candles);
        Assert.False(current.IsClosed);
        Assert.Equal(103m, second.Price);
        Assert.Equal(100m, current.Open);
        Assert.Equal(104m, current.High);
        Assert.True(second.Revision > first.Revision);
        Assert.Equal(LiveConnectionState.Connected, second.State);
        Assert.Equal(101m, first.Price);
    }

    [Fact]
    public async Task SymbolsAndTimeframesCannotOverwriteEachOther()
    {
        using DisplayTransport transport = new();
        await using LiveMarketFeed feed = CreateFeed(transport);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        string[] symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
        int index = 0;
        foreach (string symbol in symbols)
            foreach (string timeframe in new[] { "30m", "1h" })
                await transport.PushAsync(Kline(symbol, timeframe, 101m + index, ++index));
        index = 0;
        foreach (string symbol in symbols)
            foreach (string timeframe in new[] { "30m", "1h" })
            {
                LiveMarketView value = feed.Read(symbol, timeframe, Now);
                Assert.Equal(101m + index++, value.Price);
                Assert.Equal(symbol, Assert.Single(value.Candles).Symbol);
                Assert.Equal(timeframe, value.Timeframe);
            }
        await transport.PushAsync(Kline("BTCUSDT", "15m", 999m, 20));
        Assert.Equal(101m, feed.Read("BTCUSDT", "30m", Now).Price);
    }

    [Fact]
    public async Task LateOrOpenReplaysCannotRegressAClosedDisplayCandle()
    {
        using DisplayTransport transport = new();
        await using LiveMarketFeed feed = CreateFeed(transport);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 104m, 20, closed: true));
        await transport.PushAsync(Kline("BTCUSDT", "30m", 99m, 10));
        await transport.PushAsync(Kline("BTCUSDT", "30m", 98m, 30));
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(104m, value.Price);
        Assert.True(Assert.Single(value.Candles).IsClosed);
    }

    [Fact]
    public async Task AHealthySocketCannotMakeSilentOrOldExchangeDataFresh()
    {
        using DisplayTransport transport = new();
        await using LiveMarketFeed feed = CreateFeed(transport);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 101m, 1));
        LiveMarketView stale = feed.Read("BTCUSDT", "30m", Now + LiveMarketFeed.StaleAfter + TimeSpan.FromMilliseconds(1));
        Assert.Equal(LiveConnectionState.Stale, stale.State);
        Assert.Equal(101m, stale.Price);
        Assert.Equal(LiveConnectionState.Connecting, feed.Read("ETHUSDT", "1h", Now).State);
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
        await first.PushAsync(Kline("BTCUSDT", "30m", 101m, 1));
        if (manual) feed.RequestReconnect(); else first.ClosePeer();
        await second.Connected.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        await second.PushAsync(Kline("BTCUSDT", "30m", 107m, 2));
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(LiveConnectionState.Connected, value.State);
        Assert.Equal(107m, value.Price);
        Assert.Equal(2, Assert.Single(value.Candles).Generation);
        Assert.Equal(1, value.Reconnects);
        Assert.Contains("btcusdt@kline_30m", Assert.Single(second.Subscriptions));
        Assert.Contains("xrpusdt@kline_1h", Assert.Single(second.Subscriptions));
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

    private static LiveMarketFeed CreateFeed(DisplayTransport transport) => new(() => Client(transport), new TestClock(Now));
    private static BinanceMarketWebSocketClient Client(DisplayTransport transport) => new(transport,
        new BinanceWebSocketOptions { AutoReconnect = false, ReceiveTimeout = Timeout.InfiniteTimeSpan,
            HeartbeatInterval = Timeout.InfiniteTimeSpan, SessionLifetime = Timeout.InfiniteTimeSpan }, new TestClock(Now));

    private static string Kline(string symbol, string timeframe, decimal close, int update, bool closed = false)
    {
        long duration = timeframe switch { "30m" => 1_800_000, "1h" => 3_600_000, _ => 900_000 };
        Dictionary<string, object> kline = new(StringComparer.Ordinal)
        {
            ["t"] = DesktopFixtures.Origin.ToUnixTimeMilliseconds(),
            ["T"] = DesktopFixtures.Origin.ToUnixTimeMilliseconds() + duration - 1,
            ["i"] = timeframe, ["o"] = "100", ["h"] = (close + 1m).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["l"] = "90", ["c"] = close.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["v"] = "10", ["q"] = "1000", ["n"] = 5, ["V"] = "5", ["Q"] = "500", ["B"] = "0", ["x"] = closed
        };
        return JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["e"] = "kline", ["E"] = Now.ToUnixTimeMilliseconds() - 100 + update, ["s"] = symbol, ["k"] = kline
        });
    }

    private sealed class DisplayTransport(bool handshakeFailure = false) : IBinanceWebSocketTransport
    {
        private readonly Channel<(BinanceWebSocketReceiveResult Frame, TaskCompletionSource? Consumed)> _frames = Channel.CreateUnbounded<(BinanceWebSocketReceiveResult, TaskCompletionSource?)>();
        private TaskCompletionSource? _previous;
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Subscriptions { get; } = [];
        public WebSocketState State { get; private set; }
        public Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (handshakeFailure) throw new WebSocketException("Public handshake returned HTTP 451.");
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
