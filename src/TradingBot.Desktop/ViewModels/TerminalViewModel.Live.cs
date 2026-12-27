using System.Globalization;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    private readonly ILiveMarketFeed _liveFeed;
    private Task? _marketMonitoring, _liveMonitoring;
    private LiveMarketView _liveView = LiveMarketView.Empty("BTCUSDT", "30m");
    public LiveMarketView LiveView => _liveView;
    public AsyncCommand ReconnectCommand { get; }
    private string? _journalVenue = DesktopMarket.Venue;
    internal string? JournalVenue => IsLocalFourHour ? DesktopMarket.OkxVenue : _journalVenue;
    internal bool AllowsBinanceChartLive => !_attachReadOnly && JournalVenue == DesktopMarket.Venue;
    public string ConnectionText => IsLocalFourHour ? $"OKX USDT-SWAP · {SelectedSymbol}/4h · локальный журнал"
        : _attachReadOnly && CurrentFrame?.ClosedCandleVenue == DesktopMarket.OkxVenue
            ? $"OKX USDT-SWAP · {SelectedSymbol}/{SelectedTimeframe} · локальный журнал"
        : _attachReadOnly ? "Локальный журнал · биржевые котировки отключены"
        : JournalVenue == DesktopMarket.OkxVenue ? $"OKX USDT-SWAP · {SelectedSymbol}/{SelectedTimeframe} · закрытые свечи"
        : JournalVenue is null ? "Рынок локального процесса не подтверждён"
        : $"Binance public WS: {LiveView.State} · {LiveView.Symbol}/{LiveView.Timeframe} · reconnects {LiveView.Reconnects}";
    private decimal? JournalClosePrice => CurrentFrame is { FourHour: { } series, FourHourCut: { } cut }
        ? series.Candles.LastOrDefault(c => c.CloseUtc <= cut && c.AvailableUtc <= cut)?.Close : CurrentFrame?.LastCandle?.Close;
    public string LatestPrice => DisplayText.Number(IsLocalFourHour || _attachReadOnly ? JournalClosePrice : LiveView.Price);
    public string PriceStateText => IsLocalFourHour || _attachReadOnly ? JournalClosePrice is null ? "НЕТ ДАННЫХ" : "ЗАКРЫТИЕ"
        : LiveView.TickerFreshness switch
        {
            DataFreshness.Fresh => "LIVE",
            DataFreshness.Stale => "STALE",
            _ => "PRICE UNKNOWN"
        };
    public string PriceStateBrush => LiveView.TickerFreshness switch
    {
        DataFreshness.Fresh => "#7FC4A8",
        DataFreshness.Stale => "#E2BD7B",
        _ => "#8F9DAD"
    };
    public string LiveTimingText => LiveView.ReceivedAt is { } received && LiveView.EventAt is { } exchange
        ? FormattableString.Invariant($"Exchange {Clock(exchange)} UTC · receive {Clock(received)} · age {(_clock.GetUtcNow() - received).TotalSeconds:0.0}s · lag {(received - exchange).TotalMilliseconds:0}ms")
        : "Live exchange/receive/update time: Unknown";

    private async Task MonitorLiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _dispatch(ApplyLiveView).ConfigureAwait(false);
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(250), _clock);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await _dispatch(ApplyLiveView).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void ApplyLiveView()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        string? confirmedVenue = _attachReadOnly ? null : _history.ConfiguredVenue(Selection);
        bool venueChanged = _journalVenue != confirmedVenue;
        _journalVenue = confirmedVenue;
        // Both chart renderers consume LiveView. Keep the independent Binance watchlist out of OKX candles.
        bool allowLive = AllowsBinanceChartLive;
        LiveMarketView next = !allowLive ? LiveMarketView.Empty(SelectedSymbol, SelectedTimeframe)
            : _liveFeed.Read(SelectedSymbol, SelectedTimeframe, now);
        if (Set(ref _liveView, next, nameof(LiveView)) || venueChanged)
        {
            Raise(nameof(ConnectionText)); Raise(nameof(LatestPrice)); Raise(nameof(PriceStateText)); Raise(nameof(PriceStateBrush));
            Raise(nameof(CompactIntegrityText)); Raise(nameof(IntegrityBadges)); Raise(nameof(TechnicalDiagnosticsText)); Raise(nameof(HistoryReadiness));
            Raise(nameof(SignalReadiness)); ReconnectCommand.Notify();
        }
        if (venueChanged) ChartRevision++;
        Raise(nameof(LiveTimingText)); Raise(nameof(TechnicalDiagnosticsText));
        foreach (InstrumentItem item in Instruments)
        {
            LiveMarketView live = _attachReadOnly ? LiveMarketView.Empty(item.Symbol, SelectedTimeframe)
                : allowLive && item.Symbol == SelectedSymbol
                ? next : _liveFeed.Read(item.Symbol, SelectedTimeframe, now);
            item.Price = DisplayText.Number(live.Price);
            item.UpdatedAt = live.ReceivedAt is { } at
                ? $"Binance USD-M · {Freshness(live.TickerFreshness)} {Clock(at)} UTC"
                : _attachReadOnly ? "Котировки отключены" : $"нет Binance USD-M live-данных · {live.State}";
            item.FreshnessBrush = live.ReceivedAt is null ? "#8F9DAD"
                : live.TickerFreshness switch
                {
                    DataFreshness.Fresh => "#7FC4A8",
                    DataFreshness.Stale => "#D3AA68",
                    _ => "#8F9DAD"
                };
        }
    }

    private static string Clock(DateTimeOffset value) => value.ToUniversalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
}
