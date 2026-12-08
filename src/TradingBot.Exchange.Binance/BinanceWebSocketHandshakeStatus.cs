namespace TradingBot.Exchange.Binance;

/// <summary>Sanitized handshake metadata. Does not expose response bodies, cookies or arbitrary headers.</summary>
public interface IBinanceWebSocketHandshakeStatus
{
    int? HttpStatus { get; }
    string? RetryAfter { get; }
}
