using TradingBot.Core.History;

namespace TradingBot.Exchange.Binance.History;

/// <summary>Observed native exchange candle for a chart. Not a canonical History revision or derived-parent proof.</summary>
public sealed record HistoryDisplayBar(MarketSeriesKey Series, HistoryRawInterval RawInterval, HistoryBarValues Values,
    bool IsClosed, DateTimeOffset? ExchangeAt, DateTimeOffset ReceivedAt, string ArtifactId, string PayloadHash)
{
    public DateTimeOffset OpenUtc => RawInterval.OpenUtc;
    public DateTimeOffset EndExclusiveUtc => RawInterval.EndExclusiveUtc;
}

public sealed record HistoryDisplayPage(IReadOnlyList<HistoryDisplayBar> Bars, string ArtifactId,
    DateTimeOffset RetrievedAt, IReadOnlyList<HistoryRestIssue> Issues, int? PayloadBytes = null);

public interface IHistoryDisplaySession : IDisposable
{
    Task<HistoryDisplayBar?> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>Read-only display boundary, separate from the canonical 1h/1d acquisition contract.</summary>
public interface IHistoryDisplaySource
{
    Task<HistoryDisplayPage> GetDisplayClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken);
    Task<IHistoryDisplaySession> ConnectDisplayAsync(MarketSeriesKey series, CancellationToken cancellationToken);
}
