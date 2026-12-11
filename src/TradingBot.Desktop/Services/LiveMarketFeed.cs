using System.Net.WebSockets;
using TradingBot.Desktop.Models;
using TradingBot.Exchange.Binance;

namespace TradingBot.Desktop.Services;

public interface ILiveMarketFeed : IAsyncDisposable
{
    Task RunAsync(CancellationToken cancellationToken);
    LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now);
    void RequestReconnect();
}

/// <summary>One public display connection; never opens runtime stores or evaluates a strategy.</summary>
public sealed class LiveMarketFeed : ILiveMarketFeed
{
    public static TimeSpan StaleAfter { get; } = TimeSpan.FromSeconds(5);
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly string[] Timeframes = ["30m", "1h", "4h", "1d"];
    private readonly object _gate = new();
    private readonly Func<BinanceMarketWebSocketClient> _createClient;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<(string Symbol, string Timeframe), LiveMarketView> _streams = [];
    private sealed record Ticker(decimal Price, DateTimeOffset EventAt, DateTimeOffset ReceivedAt, long Generation, long Revision);
    private readonly Dictionary<string, Ticker> _tickers = new(StringComparer.Ordinal);
    private CancellationTokenSource? _attempt;
    private Task? _run;
    private LiveConnectionState _state = LiveConnectionState.NotStarted;
    private string? _reason;
    private long _revision, _stateRevision, _generation;
    private int _reconnects;

    public LiveMarketFeed(Func<BinanceMarketWebSocketClient>? createClient = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _createClient = createClient ?? (() => new(new ClientWebSocketTransportFactory(), new BinanceWebSocketOptions
        {
            AutoReconnect = false,
            ReceiveTimeout = TimeSpan.FromSeconds(10),
            StaleAfter = StaleAfter,
            DeduplicationCapacity = 256
        }, _clock));
    }

    public Task RunAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_run is not null) throw new InvalidOperationException("The display feed already has an owner.");
            return _run = RunCoreAsync(cancellationToken);
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        CancellationToken token = lifetime.Token;
        BinanceSubscription[] subscriptions = Symbols.SelectMany(symbol => Timeframes.Select(tf => BinanceSubscription.Kline(symbol, tf)))
            .Concat(Symbols.Select(BinanceSubscription.Ticker)).ToArray();
        TimeSpan backoff = TimeSpan.FromSeconds(1);
        try
        {
            while (!token.IsCancellationRequested)
            {
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (_gate)
                {
                    _attempt = attempt;
                    _generation++;
                    if (_generation > 1) _reconnects++;
                    Transition(_generation == 1 ? LiveConnectionState.Connecting : LiveConnectionState.Reconnecting, null);
                }
                bool received = false;
                try
                {
                    using BinanceMarketWebSocketClient client = _createClient();
                    client.Diagnostic += Diagnose;
                    await foreach (BinanceStreamEnvelope envelope in client.ReadAsync(subscriptions, attempt.Token).ConfigureAwait(false))
                    {
                        if (envelope.Payload is BinanceKlineEvent kline
                            && Symbols.Contains(kline.Symbol, StringComparer.Ordinal) && Timeframes.Contains(kline.Kline.Timeframe, StringComparer.Ordinal))
                            Accept(envelope, kline);
                        else if (envelope.Payload is BinanceTickerEvent ticker && Symbols.Contains(ticker.Symbol, StringComparer.Ordinal))
                            Accept(envelope, ticker);
                        else continue;
                        received = true;
                    }
                    lock (_gate)
                    {
                        if (_state == LiveConnectionState.Blocked) break;
                        Transition(LiveConnectionState.Reconnecting, _reason ?? "stream-ended");
                    }
                    if (received) backoff = TimeSpan.FromSeconds(1);
                    await Task.Delay(backoff, _clock, attempt.Token).ConfigureAwait(false);
                    backoff = TimeSpan.FromSeconds(Math.Min(15, backoff.TotalSeconds * 2));
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        if (_state == LiveConnectionState.Blocked) break;
                    }
                }
                finally { lock (_gate) { if (ReferenceEquals(_attempt, attempt)) _attempt = null; } }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or WebSocketException or InvalidDataException)
        {
            lock (_gate) Transition(LiveConnectionState.Faulted, exception.GetType().Name);
        }
        finally
        {
            lock (_gate)
                if (_state is not (LiveConnectionState.Blocked or LiveConnectionState.Faulted)) Transition(LiveConnectionState.Stopped, null);
        }
    }

    private void Accept(BinanceStreamEnvelope envelope, BinanceKlineEvent item)
    {
        BinanceKline k = item.Kline;
        LiveCandle candle = new(item.Symbol, k.Timeframe,
            DateTimeOffset.FromUnixTimeMilliseconds(k.OpenTimeMilliseconds),
            DateTimeOffset.FromUnixTimeMilliseconds(checked(k.CloseTimeMilliseconds + 1)),
            k.Open, k.High, k.Low, k.Close, k.Volume, k.IsClosed,
            item.EventTime.Value, envelope.ReceiveTime.Value, _generation);
        lock (_gate)
        {
            var key = (item.Symbol, k.Timeframe);
            _streams.TryGetValue(key, out LiveMarketView? previous);
            LiveCandle? same = previous?.Candles.FirstOrDefault(c => c.OpenAt == candle.OpenAt);
            if (same is not null && (candle.EventAt < same.EventAt || same.IsClosed && !candle.IsClosed)) return;
            LiveCandle[] candles = (previous?.Candles ?? []).Where(c => c.OpenAt != candle.OpenAt)
                .Append(candle).OrderBy(static c => c.OpenAt).TakeLast(4).ToArray();
            _tickers.TryGetValue(item.Symbol, out Ticker? ticker);
            Transition(LiveConnectionState.Connected, null);
            _streams[key] = new(item.Symbol, k.Timeframe, _state, candles, ticker?.Price,
                ticker?.EventAt, ticker?.ReceivedAt, ++_revision, _reconnects, null)
            {
                CandleRevision = (previous?.CandleRevision ?? 0) + 1
            };
        }
    }

    private void Accept(BinanceStreamEnvelope envelope, BinanceTickerEvent item)
    {
        DateTimeOffset eventAt = DateTimeOffset.FromUnixTimeMilliseconds(item.EventTimeMilliseconds);
        lock (_gate)
        {
            Transition(LiveConnectionState.Connected, null);
            _tickers[item.Symbol] = new(item.LastPrice, eventAt, envelope.ReceiveTime.Value, _generation, ++_revision);
        }
    }


    private void Diagnose(BinanceStreamDiagnostic diagnostic)
    {
        lock (_gate)
        {
            if (diagnostic.Kind == BinanceStreamDiagnosticKind.Disconnect)
            {
                // The existing adapter reports handshake failures through diagnostics, not exceptions.
                bool blocked = diagnostic.Message.Contains("451", StringComparison.Ordinal);
                Transition(blocked ? LiveConnectionState.Blocked : LiveConnectionState.Reconnecting,
                    blocked ? "http-451-no-retry" : "transport-disconnected");
                if (blocked) _attempt?.Cancel();
            }
            else if (diagnostic.Kind == BinanceStreamDiagnosticKind.Stale)
            {
                _reason = "receive-timeout-or-old-event";
                _stateRevision = ++_revision;
            }
        }
    }

    public LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now)
    {
        lock (_gate)
        {
            LiveMarketView frame = _streams.GetValueOrDefault((symbol, timeframe)) ?? LiveMarketView.Empty(symbol, timeframe);
            _tickers.TryGetValue(symbol, out Ticker? ticker);
            DataFreshness tickerFreshness = ticker is null ? DataFreshness.Unknown
                : _state == LiveConnectionState.Connected && ticker.Generation == _generation
                    && ticker.ReceivedAt <= now && ticker.EventAt <= now
                    && now - ticker.ReceivedAt <= StaleAfter && now - ticker.EventAt <= StaleAfter
                    ? DataFreshness.Fresh : DataFreshness.Stale;
            LiveCandle? closed = frame.Candles.LastOrDefault(static candle => candle.IsClosed);
            LiveCandle? latestKline = frame.Candles.Count == 0 ? null : frame.Candles[^1];
            bool klineFresh = latestKline is { } recent && _state == LiveConnectionState.Connected
                && recent.Generation == _generation && recent.EventAt <= now && recent.ReceivedAt <= now
                && now - recent.EventAt <= StaleAfter && now - recent.ReceivedAt <= StaleAfter;
            bool gapFree = true;
            for (int index = 1; index < frame.Candles.Count; index++)
                if (frame.Candles[index].OpenAt - frame.Candles[index - 1].OpenAt != frame.Interval)
                    gapFree = false;
            long intervalMilliseconds = (long)frame.Interval.TotalMilliseconds;
            long expectedCloseMilliseconds = now.ToUnixTimeMilliseconds() / intervalMilliseconds * intervalMilliseconds;
            DataFreshness closedFreshness = closed is null ? DataFreshness.Unknown
                : klineFresh && gapFree && closed.ClosedAt.ToUnixTimeMilliseconds() == expectedCloseMilliseconds
                    && closed.EventAt <= now && closed.ReceivedAt <= now ? DataFreshness.Fresh : DataFreshness.Stale;
            return frame with
            {
                State = _state,
                Price = ticker?.Price,
                EventAt = ticker?.EventAt,
                ReceivedAt = ticker?.ReceivedAt,
                Revision = Math.Max(Math.Max(frame.Revision, ticker?.Revision ?? 0), _stateRevision),
                Reconnects = _reconnects,
                Reason = _reason,
                TickerFreshness = tickerFreshness,
                ClosedCandleFreshness = closedFreshness
            };
        }
    }

    public void RequestReconnect()
    {
        lock (_gate)
        {
            if (_state == LiveConnectionState.Blocked) return;
            Transition(LiveConnectionState.Reconnecting, "operator-display-reconnect");
            _attempt?.Cancel();
        }
    }

    private void Transition(LiveConnectionState state, string? reason)
    {
        if (_state == state && _reason == reason) return;
        _state = state; _reason = reason; _stateRevision = ++_revision;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (_run is not null) await _run.ConfigureAwait(false);
        _shutdown.Dispose();
        GC.SuppressFinalize(this);
    }
}
