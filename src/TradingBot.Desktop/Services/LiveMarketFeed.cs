using System.Net.WebSockets;
using System.Text.RegularExpressions;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Exchange.Binance;

namespace TradingBot.Desktop.Services;

public interface ILiveMarketFeed : IAsyncDisposable
{
    Task RunAsync(CancellationToken cancellationToken);
    LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now);
    void RequestReconnect();
}

/// <summary>One public ticker connection. No chart klines, candle buffers, runtime stores or strategy evaluation.</summary>
public sealed class LiveMarketFeed : ILiveMarketFeed
{
    public static TimeSpan StaleAfter { get; } = TimeSpan.FromSeconds(5);
    private static IReadOnlyList<string> Symbols => FourHourUniverse.AllSymbols;
    private readonly object _gate = new();
    private readonly Func<BinanceMarketWebSocketClient> _createClient;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _shutdown = new();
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
        BinanceSubscription[] subscriptions = Symbols.Select(BinanceSubscription.Ticker).ToArray();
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
                        if (envelope.Payload is BinanceTickerEvent ticker && Symbols.Contains(ticker.Symbol, StringComparer.Ordinal))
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
                catch (Exception exception) when (exception is IOException or WebSocketException or InvalidDataException)
                {
                    lock (_gate)
                    {
                        if (_state == LiveConnectionState.Blocked) break;
                        Transition(LiveConnectionState.Reconnecting, exception.GetType().Name);
                    }
                    if (received) backoff = TimeSpan.FromSeconds(1);
                    try { await Task.Delay(backoff, _clock, attempt.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                    {
                        lock (_gate) { if (_state == LiveConnectionState.Blocked) break; }
                        if (token.IsCancellationRequested) break;
                        continue;
                    }
                    backoff = TimeSpan.FromSeconds(Math.Min(15, backoff.TotalSeconds * 2));
                }
                finally { lock (_gate) { if (ReferenceEquals(_attempt, attempt)) _attempt = null; } }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
                if (_state is not (LiveConnectionState.Blocked or LiveConnectionState.Faulted)) Transition(LiveConnectionState.Stopped, null);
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
                bool blocked = IsHttp451(diagnostic.Message);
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
            _tickers.TryGetValue(symbol, out Ticker? ticker);
            DataFreshness tickerFreshness = ticker is null ? DataFreshness.Unknown
                : _state == LiveConnectionState.Connected && ticker.Generation == _generation
                    && ticker.ReceivedAt <= now && ticker.EventAt <= now
                    && now - ticker.ReceivedAt <= StaleAfter && now - ticker.EventAt <= StaleAfter
                    ? DataFreshness.Fresh : DataFreshness.Stale;
            return LiveMarketView.Empty(symbol, timeframe) with
            {
                State = _state,
                Price = ticker?.Price,
                EventAt = ticker?.EventAt,
                ReceivedAt = ticker?.ReceivedAt,
                Revision = Math.Max(ticker?.Revision ?? 0, _stateRevision),
                Reconnects = _reconnects,
                Reason = _reason,
                TickerFreshness = tickerFreshness,
                ClosedCandleFreshness = DataFreshness.Unknown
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

    private static readonly Regex Http451Pattern = new(
        @"\bHTTP\s*451\b|\bstatus\s+code\s+'?451'?\b|\(451\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool IsHttp451(string message) =>
        !string.IsNullOrEmpty(message) && Http451Pattern.IsMatch(message);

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
