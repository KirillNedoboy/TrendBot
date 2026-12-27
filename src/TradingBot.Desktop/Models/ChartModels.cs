namespace TradingBot.Desktop.Models;

public sealed record ChartCandle(
    DateTimeOffset OpenUtc,
    DateTimeOffset CloseUtc,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume);

public sealed record ChartStopStep(DateTimeOffset AtUtc, decimal Price);

public sealed record ChartSignalOverlay(
    string SignalId,
    string Symbol,
    string Timeframe,
    string Headline,
    string Side,
    string State,
    DateTimeOffset DecisionUtc,
    DateTimeOffset? EntryUtc,
    decimal? EntryPrice,
    decimal? SignalReferencePrice,
    decimal? InitialStop,
    decimal? CurrentStop,
    decimal? Tp1,
    decimal? Tp2,
    DateTimeOffset? ExitUtc,
    decimal? ExitPrice,
    decimal? NetPercent,
    string PolicyLabel,
    string StatusText,
    IReadOnlyList<ChartStopStep> StopSteps);

public sealed record ChartMarker(DateTimeOffset AtUtc, decimal Price, bool IsLong, string Label);

public sealed record SignalChartSnapshot(
    string Symbol,
    string Timeframe,
    string Subtitle,
    IReadOnlyList<ChartCandle> Candles,
    ChartSignalOverlay? ActiveOverlay,
    IReadOnlyList<ChartMarker> Markers,
    DateTimeOffset? FocusUtc,
    string? EmptyMessage = null)
{
    public static SignalChartSnapshot Empty(string message) =>
        new(string.Empty, string.Empty, string.Empty, [], null, [], null, message);
}
