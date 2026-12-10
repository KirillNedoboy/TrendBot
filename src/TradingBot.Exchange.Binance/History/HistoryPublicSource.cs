using TradingBot.Core.History;

namespace TradingBot.Exchange.Binance.History;

public sealed record HistoryTransportOptions(int PageBars, int MaximumResponseBytes, int MaximumMessageBytes,
    TimeSpan RequestTimeout, TimeSpan MinimumRequestInterval, TimeSpan MaximumClockSkew)
{
    public void Validate()
    {
        if (PageBars is < 1 or > 499 || MaximumResponseBytes is < 1024 or > 4 * 1024 * 1024
            || MaximumMessageBytes is < 1024 or > 65536 || RequestTimeout <= TimeSpan.Zero
            || RequestTimeout > TimeSpan.FromSeconds(30) || MinimumRequestInterval < TimeSpan.Zero
            || MaximumClockSkew < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(PageBars));
    }
}

public sealed record HistoryMarketUpdate(HistoryBarRevision Revision, bool IsClosed,
    DateTimeOffset ExchangeAt, DateTimeOffset ReceivedAt);

public sealed record HistoryRestIssue(DateTimeOffset OpenUtc, string Code, string? RawRow);
public sealed record HistoryRestPage(IReadOnlyList<HistoryBarRevision> Bars, string ArtifactId,
    DateTimeOffset RetrievedAt, IReadOnlyList<HistoryRestIssue> Issues, int? PayloadBytes = null);

public interface IHistoryKlineSession : IDisposable
{
    Task<HistoryMarketUpdate?> ReceiveAsync(CancellationToken cancellationToken);
}

public interface IHistoryPublicSource
{
    Task<HistoryRestPage> GetClosedAsync(MarketSeriesKey series, HistoryTimeRange range,
        CancellationToken cancellationToken);
    Task<IHistoryKlineSession> ConnectAsync(MarketSeriesKey series, CancellationToken cancellationToken);
}

public sealed class HistorySourceException : IOException
{
    public int? HttpStatus { get; }
    public DateTimeOffset? RetryAt { get; }
    public bool Transient { get; }

    public HistorySourceException(int? httpStatus, DateTimeOffset? retryAt, bool transient)
        : base(httpStatus is { } status ? $"Public History source HTTP {status}." : "Public History transport unavailable.")
    {
        HttpStatus = httpStatus; RetryAt = retryAt; Transient = transient;
    }
}
