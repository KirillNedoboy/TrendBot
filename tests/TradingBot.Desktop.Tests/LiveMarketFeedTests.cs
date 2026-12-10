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
    public async Task IntrabarUpdatesReplaceTheFormingCandleWithoutCreatingPriceTickerOrCoreBars()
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
        Assert.Equal(103m, current.Close);
        Assert.Null(second.Price);
        Assert.Equal(100m, current.Open);
        Assert.Equal(104m, current.High);
        Assert.True(second.Revision > first.Revision);
        Assert.Equal(LiveConnectionState.Connected, second.State);
        Assert.Equal(2, second.CandleRevision);
        Assert.Null(first.Price);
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
                Assert.Equal(101m + index++, Assert.Single(value.Candles).Close);
                Assert.Null(value.Price);
                Assert.Equal(symbol, Assert.Single(value.Candles).Symbol);
                Assert.Equal(timeframe, value.Timeframe);
            }
        await transport.PushAsync(Kline("BTCUSDT", "15m", 999m, 20));
        Assert.Equal(101m, Assert.Single(feed.Read("BTCUSDT", "30m", Now).Candles).Close);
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
        Assert.Null(value.Price);
        Assert.Equal(104m, Assert.Single(value.Candles).Close);
        Assert.True(Assert.Single(value.Candles).IsClosed);
    }

    [Fact]
    public async Task TickerAndClosedCandleFreshnessAreIndependentOfTransport()
    {
        using DisplayTransport transport = new();
        TestClock clock = new(Now);
        await using LiveMarketFeed feed = new(() => Client(transport, clock), clock);
        _ = feed.RunAsync(TestContext.Current.CancellationToken);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 101m, 1, closed: true, openAt: DesktopFixtures.Origin.AddMinutes(-30)));
        await transport.PushAsync(Ticker("BTCUSDT", 102m));
        LiveMarketView initial = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(LiveConnectionState.Connected, initial.State);
        Assert.Equal(DataFreshness.Fresh, initial.TickerFreshness);
        Assert.Equal(DataFreshness.Fresh, initial.ClosedCandleFreshness);
        Assert.Equal(102m, initial.Price);

        clock.Advance(LiveMarketFeed.StaleAfter + TimeSpan.FromMilliseconds(1));
        await transport.PushAsync(Kline("BTCUSDT", "30m", 103m, 2, openAt: DesktopFixtures.Origin, eventAt: clock.GetUtcNow()));
        LiveMarketView staleTicker = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(LiveConnectionState.Connected, staleTicker.State);
        Assert.Equal(DataFreshness.Stale, staleTicker.TickerFreshness);
        Assert.Equal(DataFreshness.Fresh, staleTicker.ClosedCandleFreshness);
        Assert.Equal(102m, staleTicker.Price);

        clock.Advance(LiveMarketFeed.StaleAfter + TimeSpan.FromMilliseconds(1));
        await transport.PushAsync(Ticker("BTCUSDT", 104m, clock.GetUtcNow()));
        LiveMarketView staleCandles = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Fresh, staleCandles.TickerFreshness);
        Assert.Equal(DataFreshness.Stale, staleCandles.ClosedCandleFreshness);
        Assert.Equal(104m, staleCandles.Price);

        await transport.PushAsync(Kline("BTCUSDT", "30m", 105m, 3, openAt: DesktopFixtures.Origin, eventAt: clock.GetUtcNow()));
        LiveMarketView recovered = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Fresh, recovered.TickerFreshness);
        Assert.Equal(DataFreshness.Fresh, recovered.ClosedCandleFreshness);
        Assert.Equal(DataFreshness.Unknown, feed.Read("ETHUSDT", "1h", clock.GetUtcNow()).TickerFreshness);
        await transport.PushAsync(Kline("BTCUSDT", "30m", 99m, 4, closed: true,
            openAt: DesktopFixtures.Origin.AddMinutes(-90), eventAt: clock.GetUtcNow()));
        LiveMarketView withGap = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Fresh, withGap.TickerFreshness);
        Assert.Equal(DataFreshness.Stale, withGap.ClosedCandleFreshness);


        clock.Advance(LiveMarketFeed.StaleAfter + TimeSpan.FromMilliseconds(1));
        LiveMarketView stale = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Stale, stale.TickerFreshness);
        Assert.Equal(DataFreshness.Stale, stale.ClosedCandleFreshness);
        await transport.PushAsync(Ticker("BTCUSDT", 106m, clock.GetUtcNow().AddSeconds(1)));
        LiveMarketView futureTicker = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(LiveConnectionState.Connected, futureTicker.State);
        Assert.Equal(DataFreshness.Stale, futureTicker.TickerFreshness);

        await transport.PushAsync(Kline("BTCUSDT", "30m", 107m, 5, openAt: DesktopFixtures.Origin,
            eventAt: clock.GetUtcNow().AddSeconds(1)));
        LiveMarketView futureKline = feed.Read("BTCUSDT", "30m", clock.GetUtcNow());
        Assert.Equal(DataFreshness.Stale, futureKline.ClosedCandleFreshness);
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
        await first.PushAsync(Kline("BTCUSDT", "30m", 100m, 1, closed: true, openAt: DesktopFixtures.Origin.AddMinutes(-30)));
        await first.PushAsync(Kline("BTCUSDT", "30m", 101m, 2, openAt: DesktopFixtures.Origin));
        if (manual) feed.RequestReconnect(); else first.ClosePeer();
        await second.Connected.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        await second.PushAsync(Kline("BTCUSDT", "30m", 107m, 3, openAt: DesktopFixtures.Origin));
        LiveMarketView value = feed.Read("BTCUSDT", "30m", Now);
        Assert.Equal(LiveConnectionState.Connected, value.State);
        Assert.Equal(107m, value.Candles[^1].Close);
        Assert.Equal(DataFreshness.Stale, value.TickerFreshness);
        Assert.Equal(DataFreshness.Fresh, value.ClosedCandleFreshness);
        Assert.Equal(2, value.Candles[^1].Generation);
        Assert.Equal(2, value.Candles.Count);
        Assert.Equal(1, value.Reconnects);
        Assert.Contains("btcusdt@kline_30m", Assert.Single(second.Subscriptions));
        Assert.Contains("xrpusdt@kline_1h", Assert.Single(second.Subscriptions));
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

    private static LiveMarketFeed CreateFeed(DisplayTransport transport) => new(() => Client(transport), new TestClock(Now));
    private static BinanceMarketWebSocketClient Client(DisplayTransport transport, TimeProvider? clock = null) => new(transport,
        new BinanceWebSocketOptions
        {
            AutoReconnect = false,
            ReceiveTimeout = Timeout.InfiniteTimeSpan,
            HeartbeatInterval = Timeout.InfiniteTimeSpan,
            SessionLifetime = Timeout.InfiniteTimeSpan
        }, clock ?? new TestClock(Now));

    private static string Kline(string symbol, string timeframe, decimal close, int update, bool closed = false,
        DateTimeOffset? openAt = null, DateTimeOffset? eventAt = null)
    {
        DateTimeOffset open = openAt ?? DesktopFixtures.Origin;
        long duration = timeframe switch { "30m" => 1_800_000, "1h" => 3_600_000, _ => 900_000 };
        Dictionary<string, object> kline = new(StringComparer.Ordinal)
        {
            ["t"] = open.ToUnixTimeMilliseconds(),
            ["T"] = open.ToUnixTimeMilliseconds() + duration - 1,
            ["i"] = timeframe,
            ["o"] = "100",
            ["h"] = (close + 1m).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["l"] = "90",
            ["c"] = close.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["v"] = "10",
            ["q"] = "1000",
            ["n"] = 5,
            ["V"] = "5",
            ["Q"] = "500",
            ["B"] = "0",
            ["x"] = closed
        };
        return JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["e"] = "kline",
            ["E"] = (eventAt ?? Now.AddMilliseconds(-100 + update)).ToUnixTimeMilliseconds(),
            ["s"] = symbol,
            ["k"] = kline
        });
    }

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
