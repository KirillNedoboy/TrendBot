using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ScottPlot;
using ScottPlot.Avalonia;
using ScottPlot.MultiplotLayouts;
using ScottPlot.Plottables;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop.Charts;

/// <summary>Presentation only: UTC coordinates, exact cursor values and bounded immutable bars.</summary>
public sealed class HistoryChartControl : UserControl, IDisposable
{
    private readonly AvaPlot view = new() { Menu = null };
    private readonly Plot[] plots;
    private readonly TextBlock empty = new()
    {
        Text = "Unknown — нет доступных свечей на выбранном causal cut",
        Foreground = Avalonia.Media.Brush.Parse("#97A2B1"),
        FontSize = 15,
        IsHitTestVisible = false,
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
    };
    private Crosshair cursor;
    private HistoryReadBar[] bars = [];
    private MarketSeriesKey? series;
    private bool logarithmic;
    private double navigationLeft;
    private bool disposed;
    public event Action<string>? CursorChanged;
    public event Action? OlderRequested;

    public HistoryChartControl()
    {
        plots = [view.Plot, new()];
        Multiplot multi = new(plots[0]); multi.AddPlot(plots[1]);
        CustomGrid grid = new();
        grid.Set(plots[0], new GridCell(0, 0, 5, 1, rowSpan: 4));
        grid.Set(plots[1], new GridCell(4, 0, 5, 1));
        multi.Layout = grid; multi.SharedAxes.ShareX(plots); view.Multiplot = multi;
        foreach (Plot plot in plots)
        {
            plot.FigureBackground.Color = Color.FromHex("#10161D"); plot.DataBackground.Color = Color.FromHex("#10161D");
            plot.Axes.Color(Color.FromHex("#9BA8B8")); plot.Grid.MajorLineColor = Color.FromHex("#25303B");
            plot.Axes.DateTimeTicksBottom();
        }
        plots[0].Axes.Bottom.TickLabelStyle.IsVisible = false;
        cursor = plots[0].Add.Crosshair(0, 0); cursor.IsVisible = false;
        Avalonia.Controls.Grid container = new(); container.Children.Add(view); container.Children.Add(empty); Content = container;
        view.PointerMoved += OnPointerMoved;
        view.PointerExited += (_, _) => { cursor.IsVisible = false; view.Refresh(); };
        view.AddHandler(PointerPressedEvent, (_, _) => navigationLeft = plots[0].Axes.GetLimits().Left,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(CheckOlder), RoutingStrategies.Bubble, handledEventsToo: true);
        view.AddHandler(PointerWheelChangedEvent, (_, _) =>
        { navigationLeft = plots[0].Axes.GetLimits().Left; Dispatcher.UIThread.Post(CheckOlder); }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public void Show(HistoryReadBar[] data, MarketSeriesKey selected, DateTimeOffset cut, bool log, bool reset,
        IReadOnlyList<HistoryCoverageIssue> gaps, HistoryTimeRange? range)
    {
        if (disposed) return;
        AxisLimits previous = plots[0].Axes.GetLimits();
        bool same = series == selected && logarithmic == log;
        bars = data; series = selected; logarithmic = log;
        foreach (Plot plot in plots) plot.Clear();
        cursor = plots[0].Add.Crosshair(0, 0);
        cursor.IsVisible = false;
        empty.IsVisible = bars.Length == 0;
        plots[0].Title($"{selected.Instrument} · {selected.Product} · {selected.Interval.Code} · {(log ? "log10(price)" : "linear price")} · AsOf {cut:yyyy-MM-dd HH:mm} UTC");
        plots[1].Title("VOLUME · base asset · gaps are empty UTC intervals");
        CursorChanged?.Invoke($"{selected.Instrument} · {selected.Product} · {selected.Interval.Code} · AsOf {cut:yyyy-MM-dd HH:mm} UTC · наведите курсор для точных OHLCV");
        if (bars.Length == 0) { view.Refresh(); return; }
        double Price(decimal value) => log ? Math.Log10((double)value) : (double)value;
        OHLC[] values = bars.Select(b => new OHLC(Price(b.Values.Open), Price(b.Values.High), Price(b.Values.Low), Price(b.Values.Close),
            b.OpenUtc.UtcDateTime, b.EndExclusiveUtc - b.OpenUtc)).ToArray();
        CandlestickPlot candles = plots[0].Add.Candlestick(values);
        candles.RisingColor = Color.FromHex("#64B49B"); candles.FallingColor = Color.FromHex("#DC7B83");
        plots[1].Add.Bars(bars.Select(b => new ScottPlot.Bar
        {
            Position = b.OpenUtc.UtcDateTime.ToOADate(),
            Value = (double)b.Values.Volume,
            Size = (b.EndExclusiveUtc - b.OpenUtc).TotalDays * .8,
            FillColor = Color.FromHex(b.Values.Close >= b.Values.Open ? "#64B49B" : "#DC7B83"),
            LineWidth = 0
        }).ToList());
        foreach (HistoryCoverageIssue gap in gaps)
            plots[0].Add.HorizontalSpan(gap.Range.StartUtc.UtcDateTime.ToOADate(), gap.Range.EndExclusiveUtc.UtcDateTime.ToOADate()).FillColor
                = Color.FromHex("#DC7B83").WithAlpha(.12);
        foreach (Plot plot in plots) { plot.Axes.AutoScale(); plot.Axes.Title.Label.FontSize = 11; }
        double left = same && !reset ? previous.Left : (range?.StartUtc ?? bars[0].OpenUtc).UtcDateTime.ToOADate();
        double right = same && !reset ? previous.Right : (range?.EndExclusiveUtc ?? bars[^1].EndExclusiveUtc).UtcDateTime.ToOADate()
            + Math.Max((bars[^1].EndExclusiveUtc - bars[^1].OpenUtc).TotalDays * 5, (cut - bars[0].OpenUtc).TotalDays * .04);
        foreach (Plot plot in plots) plot.Axes.SetLimitsX(left, right);
        view.Refresh();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs args)
    {
        if (bars.Length == 0) return;
        Avalonia.Point point = args.GetPosition(view);
        Coordinates at = plots[0].GetCoordinates(new Pixel((float)point.X, (float)point.Y));
        DateTimeOffset time = new(DateTime.FromOADate(at.X), TimeSpan.Zero);
        HistoryReadBar? bar = bars.FirstOrDefault(b => b.OpenUtc <= time && b.EndExclusiveUtc > time);
        if (bar is null) { cursor.IsVisible = false; view.Refresh(); CursorChanged?.Invoke($"{time:yyyy-MM-dd HH:mm} UTC · Gap / future / вне загруженного окна"); return; }
        cursor.X = at.X; cursor.Y = at.Y; cursor.IsVisible = true; view.Refresh();
        CursorChanged?.Invoke($"{bar.OpenUtc:yyyy-MM-dd HH:mm} UTC   O {bar.Values.Open}   H {bar.Values.High}   L {bar.Values.Low}   C {bar.Values.Close}   V {bar.Values.Volume}\n"
            + $"Quote {bar.Values.QuoteVolume} · trades {bar.Values.TradeCount} · taker {bar.Values.TakerBuyBaseVolume} / {bar.Values.TakerBuyQuoteVolume} · {bar.RevisionHash[..12]}");
    }
    private void CheckOlder()
    {
        if (bars.Length == 0) return;
        double left = plots[0].Axes.GetLimits().Left;
        if (left < navigationLeft && left <= bars[0].OpenUtc.UtcDateTime.ToOADate()) OlderRequested?.Invoke();
    }
    public void Dispose() { if (disposed) return; disposed = true; foreach (Plot plot in plots) plot.Dispose(); GC.SuppressFinalize(this); }
}
