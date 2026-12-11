namespace TradingBot.Desktop.Models;

public enum LiveConnectionState { NotStarted, Connecting, Connected, Reconnecting, Stale, Blocked, Stopped, Faulted }
public enum DataFreshness { Unknown, Fresh, Stale }

// Deliberately not a Core Bar: a display update has no authority to enter signal analytics.
public sealed record LiveCandle(string Symbol, string Timeframe, DateTimeOffset OpenAt, DateTimeOffset ClosedAt,
    decimal Open, decimal High, decimal Low, decimal Close, decimal Volume, bool IsClosed,
    DateTimeOffset EventAt, DateTimeOffset ReceivedAt, long Generation);

public sealed record LiveMarketView(string Symbol, string Timeframe, LiveConnectionState State,
    IReadOnlyList<LiveCandle> Candles, decimal? Price, DateTimeOffset? EventAt,
    DateTimeOffset? ReceivedAt, long Revision, int Reconnects, string? Reason)
{
    public long CandleRevision { get; init; }
    public DataFreshness TickerFreshness { get; init; }
    public DataFreshness ClosedCandleFreshness { get; init; }
    public bool IsFresh => TickerFreshness == DataFreshness.Fresh;
    public TimeSpan Interval => Timeframe switch
    {
        "30m" => TimeSpan.FromMinutes(30),
        "1h" => TimeSpan.FromHours(1),
        "4h" => TimeSpan.FromHours(4),
        "1d" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };
    public static LiveMarketView Empty(string symbol, string timeframe) =>
        new(symbol, timeframe, LiveConnectionState.NotStarted, [], null, null, null, 0, 0, null);
}
