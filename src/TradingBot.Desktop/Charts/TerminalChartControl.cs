using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ScottPlot.Avalonia;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop.Charts;

public sealed class TerminalChartControl : UserControl, IDisposable
{
    public static readonly StyledProperty<DesktopFrame?> FrameProperty = AvaloniaProperty.Register<TerminalChartControl, DesktopFrame?>(nameof(Frame));
    public static readonly StyledProperty<IReadOnlyList<LayerOption>?> LayersProperty = AvaloniaProperty.Register<TerminalChartControl, IReadOnlyList<LayerOption>?>(nameof(Layers));
    public static readonly StyledProperty<string?> FocusedSignalIdProperty = AvaloniaProperty.Register<TerminalChartControl, string?>(nameof(FocusedSignalId));
    public static readonly StyledProperty<int> RevisionProperty = AvaloniaProperty.Register<TerminalChartControl, int>(nameof(Revision));
    public static readonly StyledProperty<int> FitRevisionProperty = AvaloniaProperty.Register<TerminalChartControl, int>(nameof(FitRevision));
    public static readonly StyledProperty<bool> FollowLatestProperty = AvaloniaProperty.Register<TerminalChartControl, bool>(nameof(FollowLatest), true);
    public static readonly StyledProperty<LiveMarketView?> LiveViewProperty = AvaloniaProperty.Register<TerminalChartControl, LiveMarketView?>(nameof(LiveView));
    private readonly AvaPlot _plot = new() { Menu = null };
    private readonly TerminalChartDocument _document;
    private readonly TextBlock _empty;
    private DesktopFrame? _renderedFrame;
    private LiveMarketView? _renderedLiveView;
    private bool _queued;
    private bool _fullUpdate;
    private bool _disposed;
    private int _lastFit;
    private double _navigationStartLeft;

    static TerminalChartControl()
    {
        FrameProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate());
        LiveViewProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate(full: false));
        LayersProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate());
        FocusedSignalIdProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate());
        RevisionProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate());
        FitRevisionProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate());
        FollowLatestProperty.Changed.AddClassHandler<TerminalChartControl>((c, _) => c.QueueUpdate(full: false));
    }

    public TerminalChartControl()
    {
        _document = new(_plot.Plot);
        _plot.Multiplot = _document.Multiplot;
        _empty = new TextBlock
        {
            Text = "Нет сохранённых свечей для выбранного потока\nUnknown — фиктивные данные не используются",
            Foreground = Brush.Parse("#97A2B1"), FontSize = 15, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, IsHitTestVisible = false
        };
        Grid grid = new();
        grid.Children.Add(_plot);
        grid.Children.Add(_empty);
        Content = grid;
        _plot.PointerMoved += OnPointerMoved;
        _plot.PointerExited += (_, _) => { _document.HideCrosshair(); _plot.Refresh(); };
        _plot.AddHandler(PointerWheelChangedEvent, (_, _) =>
        {
            double left = _document.Plots[0].Axes.GetLimits().Left;
            SetCurrentValue(FollowLatestProperty, false);
            Dispatcher.UIThread.Post(() => RequestOlderIfNeeded(left));
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _plot.AddHandler(PointerPressedEvent, (_, _) =>
        {
            _navigationStartLeft = _document.Plots[0].Axes.GetLimits().Left;
            SetCurrentValue(FollowLatestProperty, false);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _plot.AddHandler(PointerReleasedEvent, (_, _) =>
            Dispatcher.UIThread.Post(() => RequestOlderIfNeeded(_navigationStartLeft)), RoutingStrategies.Bubble, handledEventsToo: true);
        DetachedFromVisualTree += (_, _) => Dispose();
    }

    public event Action<string>? CursorChanged;
    public event Action? OlderHistoryRequested;
    public DesktopFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public LiveMarketView? LiveView { get => GetValue(LiveViewProperty); set => SetValue(LiveViewProperty, value); }
    public IReadOnlyList<LayerOption>? Layers { get => GetValue(LayersProperty); set => SetValue(LayersProperty, value); }
    public string? FocusedSignalId { get => GetValue(FocusedSignalIdProperty); set => SetValue(FocusedSignalIdProperty, value); }
    public int Revision { get => GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }
    public int FitRevision { get => GetValue(FitRevisionProperty); set => SetValue(FitRevisionProperty, value); }
    public bool FollowLatest { get => GetValue(FollowLatestProperty); set => SetValue(FollowLatestProperty, value); }

    private void QueueUpdate(bool full = true)
    {
        _fullUpdate |= full;
        if (_queued || _disposed) return;
        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queued = false;
            if (_disposed) return;
            if (_fullUpdate)
            {
                _fullUpdate = false;
                HashSet<string> layers = Layers?.Where(static l => l.Enabled).Select(static l => l.Key).ToHashSet(StringComparer.Ordinal) ?? [];
                _document.Update(Frame, layers, FocusedSignalId, FollowLatest || FitRevision != _lastFit);
                _renderedFrame = Frame;
                _lastFit = FitRevision;
            }
            _document.UpdateLive(LiveView, FollowLatest);
            _renderedLiveView = LiveView;
            _empty.IsVisible = _document.CandleCount == 0 && _document.LiveCandleCount == 0;
            _plot.Refresh();
        }, DispatcherPriority.Background);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(Frame, _renderedFrame) || !ReferenceEquals(LiveView, _renderedLiveView)) return;
        Point point = e.GetPosition(_plot);
        string? text = _document.MoveCrosshair(new ScottPlot.Pixel((float)point.X, (float)point.Y));
        if (text is null) return;
        CursorChanged?.Invoke(text);
        _plot.Refresh();
    }

    private void RequestOlderIfNeeded(double previousLeft)
    {
        if (_disposed || Frame is not { Candles.Count: > 0, History.CanLoadOlder: true } frame) return;
        double left = _document.Plots[0].Axes.GetLimits().Left;
        double interval = frame.Selection.Interval.TotalDays;
        if (left < previousLeft - interval / 4 && left < frame.Candles[0].ClosedAt.UtcDateTime.ToOADate() + interval * 2)
            OlderHistoryRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _document.Dispose();
        GC.SuppressFinalize(this);
    }
}
