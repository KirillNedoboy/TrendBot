using System.Net.WebSockets;

namespace TradingBot.App;

/// <summary>Dormant adapter for the single proposed S1 public-data scope. No caller currently constructs
/// this adapter. The platform validates TLS certificates and hostname; TLS trust is not exchange data
/// authentication and does not prove region, egress cost, capacity, or the provider's future routing.</summary>
internal sealed class SignalOkxS1PublicWebSocketTransport : SignalOkxS1CaptureSession.Transport
{
    internal const string Instrument = "BTC-USDT-SWAP";
    internal const string Channel = "candle1H";
    internal static readonly Uri Endpoint = new("wss://ws.okx.com:8443/ws/v5/business");
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _invoker = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });

    private int _connectStarted;
    private int _subscribeStarted;
    private int _subscribed;
    private int _disposed;

    internal SignalOkxS1PublicWebSocketTransport()
    {
        // Smoke does not schedule keepalives, subscriptions, or reconnects in the background.
        _socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
    }

    internal override async ValueTask ConnectAsync(CancellationToken cancellationToken)
    {
        CheckActive(cancellationToken);
        if (Interlocked.Exchange(ref _connectStarted, 1) != 0)
            throw new InvalidOperationException("S1 permits only one connection attempt.");
        try { await _socket.ConnectAsync(Endpoint, _invoker, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            throw MapTransportFailure("connect", cancellationToken);
        }
    }

    internal override async ValueTask SubscribeAsync(string instrument, string channel, CancellationToken cancellationToken)
    {
        CheckActive(cancellationToken);
        if (!string.Equals(instrument, Instrument, StringComparison.Ordinal) ||
            !string.Equals(channel, Channel, StringComparison.Ordinal))
            throw new ArgumentException("Subscription is outside the isolated S1 scope.", nameof(instrument));
        if (_socket.State != WebSocketState.Open || Interlocked.Exchange(ref _subscribeStarted, 1) != 0)
            throw new InvalidOperationException("Subscription requires an open connection and is not retried.");

        try
        {
            await _socket.SendAsync(
                """{"op":"subscribe","args":[{"channel":"candle1H","instId":"BTC-USDT-SWAP"}]}"""u8.ToArray().AsMemory(),
                WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            throw MapTransportFailure("subscribe", cancellationToken);
        }
        Volatile.Write(ref _subscribed, 1);
    }

    internal override async ValueTask<SignalOkxS1CaptureSession.ReadResult> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken)
    {
        CheckActive(cancellationToken);
        if (buffer.Length is <= 0 or > SignalOkxS1ResourceBounds.MaximumFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(buffer));
        if (Volatile.Read(ref _subscribed) == 0)
            throw new InvalidOperationException("Receive requires a sent subscription.");
        // Write directly into the session's pre-budgeted slice; the adapter never appends read fragments.
        ValueWebSocketReceiveResult fragment;
        try { fragment = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            throw MapTransportFailure("receive", cancellationToken);
        }
        return fragment.MessageType switch
        {
            WebSocketMessageType.Close => new(0, true, true),
            WebSocketMessageType.Text => new(fragment.Count, fragment.EndOfMessage, false),
            _ => throw new IOException("S1 rejected non-text WebSocket data.")
        };
    }

    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;
        // Abort local I/O without waiting for a peer close handshake.
        try { _socket.Abort(); }
        finally
        {
            _socket.Dispose();
            _invoker.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    internal static bool IsTransportFailure(Exception ex) =>
        ex is WebSocketException or HttpRequestException or IOException or System.Security.Authentication.AuthenticationException;

    internal static IOException MapTransportFailure(string phase, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Keep diagnostic messages stable; external transport exception text may contain sensitive details.
        return new IOException($"S1 WebSocket {phase} failed.");
    }

    private void CheckActive(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
