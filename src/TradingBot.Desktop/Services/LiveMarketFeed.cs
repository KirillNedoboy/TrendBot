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
    private static readonly string[] Timeframes = ["30m", "1h"];
    private readonly object _gate = new();
    private readonly Func<BinanceMarketWebSocketClient> _createClient;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<(string Symbol, string Timeframe), LiveMarketView> _streams = [];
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
            AutoReconnect = false, ReceiveTimeout = TimeSpan.FromSeconds(10), StaleAfter = StaleAfter,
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
        BinanceSubscription[] subscriptions = Symbols.SelectMany(symbol => Timeframes.Select(tf => BinanceSubscription.Kline(symbol, tf))).ToArray();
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
                        if (envelope.Payload is not BinanceKlineEvent kline
                            || !Symbols.Contains(kline.Symbol, StringComparer.Ordinal) || !Timeframes.Contains(kline.Kline.Timeframe, StringComparer.Ordinal)) continue;
                        Accept(envelope, kline);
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
            LiveCandle latest = candles[^1];
            Transition(LiveConnectionState.Connected, null);
            _streams[key] = new(item.Symbol, k.Timeframe, _state, candles, latest.Close,
                latest.EventAt, latest.ReceivedAt, ++_revision, _reconnects, null);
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
                Transition(LiveConnectionState.Stale, "receive-timeout-or-old-event");
        }
    }

    public LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now)
    {
        lock (_gate)
        {
            LiveMarketView frame = _streams.GetValueOrDefault((symbol, timeframe)) ?? LiveMarketView.Empty(symbol, timeframe);
            LiveConnectionState state = _state;
            if (state == LiveConnectionState.Connected)
            {
                if (frame.Candles.Count == 0 || frame.Candles[^1].Generation != _generation) state = LiveConnectionState.Connecting;
                else if (now - frame.ReceivedAt > StaleAfter || now - frame.EventAt > StaleAfter) state = LiveConnectionState.Stale;
            }
            return frame with { State = state, Revision = Math.Max(frame.Revision, _stateRevision), Reconnects = _reconnects, Reason = _reason };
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
