using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Controls;

internal readonly record struct ChartViewport(int StartIndex, int VisibleCount);

internal readonly record struct ChartPriceRange(decimal MinPrice, decimal MaxPrice);

internal static class TradingViewChartLayout
{
    public const int MinVisibleBars = 20;
    public const int MaxVisibleBars = 600;
    public const int DefaultOverviewBars = 100;
    public const int DefaultFocusBars = 85;
    public const int RightPaddingBars = 10;

    public static (double X1, double X2)? ComputeOverlaySpan(
        double xStart,
        double? rawXEnd,
        double plotWidth,
        double minVisibleWidth = 12.0)
    {
        double actualEnd = rawXEnd ?? plotWidth;
        if (xStart > plotWidth || actualEnd < 0)
        {
            return null;
        }

        double x1 = Math.Max(0, xStart);
        double x2 = rawXEnd.HasValue
            ? Math.Min(plotWidth, Math.Max(x1 + minVisibleWidth, actualEnd))
            : plotWidth;
        if (x2 <= 0 || x1 >= plotWidth)
        {
            return null;
        }

        return (x1, x2);
    }

    public static DateTimeOffset TimeAtSlot(IReadOnlyList<ChartCandle> candles, int slotIndex)
    {
        if (candles.Count == 0) return DateTimeOffset.UtcNow;
        if (slotIndex < 0) return candles[0].OpenUtc;
        if (slotIndex < candles.Count) return candles[slotIndex].OpenUtc;

        TimeSpan step = candles.Count > 1
            ? candles[^1].OpenUtc - candles[^2].OpenUtc
            : TimeSpan.FromHours(1);
        if (step <= TimeSpan.Zero) step = TimeSpan.FromHours(1);
        return candles[^1].OpenUtc + TimeSpan.FromTicks(step.Ticks * (slotIndex - (candles.Count - 1)));
    }

    public static bool HasMovedStop(ChartSignalOverlay overlay)
    {
        if (overlay.CurrentStop is { } cur && overlay.InitialStop is { } init && cur != init)
        {
            return true;
        }

        return overlay.StopSteps.Any(s => overlay.InitialStop is null || s.Price != overlay.InitialStop);
    }

    public static double[] LayoutPriceBadges(
        IReadOnlyList<double> desiredY,
        double plotHeight,
        double badgeHeight = 17.0,
        double minGap = 1.0)
    {
        int count = desiredY.Count;
        if (count == 0) return [];

        double spacing = badgeHeight + minGap;
        double minY = badgeHeight / 2.0;
        double maxY = Math.Max(minY, plotHeight - badgeHeight / 2.0);

        double BlockTop((int Start, int End, double Sum) block)
        {
            int size = block.End - block.Start + 1;
            double span = (size - 1) * spacing;
            double center = block.Sum / size;
            double top = center - span / 2.0;
            return Math.Clamp(top, minY, Math.Max(minY, maxY - span));
        }

        List<(int Start, int End, double Sum)> blocks = new(count);
        for (int i = 0; i < count; i++)
        {
            blocks.Add((i, i, Math.Clamp(desiredY[i], minY, maxY)));
            while (blocks.Count >= 2)
            {
                var curr = blocks[^1];
                var prev = blocks[^2];
                int prevSize = prev.End - prev.Start + 1;
                if (BlockTop(prev) + prevSize * spacing > BlockTop(curr) + 1e-9)
                {
                    blocks[^2] = (prev.Start, curr.End, prev.Sum + curr.Sum);
                    blocks.RemoveAt(blocks.Count - 1);
                }
                else
                {
                    break;
                }
            }
        }

        double[] result = new double[count];
        foreach (var block in blocks)
        {
            double top = BlockTop(block);
            for (int idx = block.Start; idx <= block.End; idx++)
            {
                result[idx] = Math.Clamp(top + (idx - block.Start) * spacing, minY, maxY);
            }
        }

        return result;
    }

    public static ChartViewport AutoFit(int candleCount, int? focusIndex, int? exitIndex = null)
    {
        if (candleCount <= 0) return new(0, 0);
        int totalSlots = candleCount + RightPaddingBars;
        if (candleCount <= MinVisibleBars) return new(0, Math.Min(DefaultOverviewBars, totalSlots));

        if (focusIndex is not { } focus)
        {
            int count = Math.Min(DefaultOverviewBars, totalSlots);
            return new(Math.Max(0, totalSlots - count), count);
        }

        int clampedFocus = Math.Clamp(focus, 0, candleCount - 1);
        int desired = DefaultFocusBars;
        if (exitIndex is { } exit && exit > clampedFocus)
        {
            int span = exit - clampedFocus;
            desired = Math.Clamp((int)Math.Ceiling(span * 1.9), DefaultFocusBars, Math.Min(MaxVisibleBars, totalSlots));
        }

        int visible = Math.Min(desired, totalSlots);
        int leftContext = Math.Max(8, (int)(visible * 0.34));
        int start = clampedFocus - leftContext;
        int maxStart = Math.Max(0, totalSlots - visible);
        if (start > maxStart) start = maxStart;
        if (start < 0) start = 0;
        return new(start, visible);
    }

    public static ChartViewport Zoom(ChartViewport current, int candleCount, double anchorFraction, double wheelDeltaY)
    {
        if (candleCount <= 0) return new(0, 0);
        int totalSlots = candleCount + RightPaddingBars;
        if (totalSlots <= MinVisibleBars) return new(0, totalSlots);

        int maxBars = Math.Min(MaxVisibleBars, totalSlots);
        double factor = wheelDeltaY > 0 ? 0.85 : 1.18;
        int nextCount = Math.Clamp((int)Math.Round(current.VisibleCount * factor), MinVisibleBars, maxBars);
        if (nextCount == current.VisibleCount) return current;

        double anchor = Math.Clamp(anchorFraction, 0.0, 1.0);
        double anchorIndex = current.StartIndex + anchor * current.VisibleCount;
        int nextStart = (int)Math.Round(anchorIndex - anchor * nextCount);
        nextStart = Math.Clamp(nextStart, 0, Math.Max(0, totalSlots - nextCount));
        return new(nextStart, nextCount);
    }

    public static ChartViewport Pan(ChartViewport current, int candleCount, int deltaBars)
    {
        if (candleCount <= 0) return new(0, 0);
        int totalSlots = candleCount + RightPaddingBars;
        int visible = Math.Clamp(current.VisibleCount, 1, totalSlots);
        int maxStart = Math.Max(0, totalSlots - visible);
        int nextStart = Math.Clamp(current.StartIndex + deltaBars, 0, maxStart);
        return new(nextStart, visible);
    }

    public static int? FindBarIndex(IReadOnlyList<ChartCandle> candles, DateTimeOffset? targetUtc)
    {
        if (candles.Count == 0 || targetUtc is not { } target) return null;
        for (int i = 0; i < candles.Count; i++)
        {
            if (target >= candles[i].OpenUtc && target <= candles[i].CloseUtc) return i;
        }

        int best = 0;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < candles.Count; i++)
        {
            long diff = Math.Abs((candles[i].OpenUtc - target).Ticks);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = i;
            }
        }

        return best;
    }

    public static ChartPriceRange ComputePriceRange(
        IReadOnlyList<ChartCandle> candles,
        ChartViewport viewport,
        ChartSignalOverlay? overlay)
    {
        decimal min = decimal.MaxValue;
        decimal max = decimal.MinValue;
        int end = Math.Min(candles.Count, viewport.StartIndex + viewport.VisibleCount);
        for (int i = Math.Max(0, viewport.StartIndex); i < end; i++)
        {
            ChartCandle c = candles[i];
            if (c.Low < min) min = c.Low;
            if (c.High > max) max = c.High;
        }

        if (overlay is not null)
        {
            Include(overlay.EntryPrice);
            Include(overlay.SignalReferencePrice);
            Include(overlay.InitialStop);
            Include(overlay.CurrentStop);
            Include(overlay.Tp1);
            Include(overlay.Tp2);
            Include(overlay.ExitPrice);
            foreach (ChartStopStep step in overlay.StopSteps)
            {
                Include(step.Price);
            }
        }

        if (min == decimal.MaxValue || max == decimal.MinValue)
        {
            return new(0m, 1m);
        }

        decimal span = max - min;
        if (span <= 0m)
        {
            span = Math.Abs(max) > 0m ? Math.Abs(max) * 0.02m : 1m;
        }

        // Top 10% headroom; bottom 22% room so volume bars sit cleanly beneath price action.
        return new(min - span * 0.22m, max + span * 0.10m);

        void Include(decimal? price)
        {
            if (price is not { } p || p <= 0m) return;
            if (p < min) min = p;
            if (p > max) max = p;
        }
    }

    public static string FormatPrice(decimal price)
    {
        decimal abs = Math.Abs(price);
        string format = abs >= 1000m ? "F1"
            : abs >= 10m ? "F2"
            : abs >= 1m ? "F3"
            : abs >= 0.1m ? "F4"
            : "F5";
        return price.ToString(format, CultureInfo.InvariantCulture);
    }

    public static decimal NiceStep(decimal range, int targetTicks)
    {
        if (range <= 0m || targetTicks <= 0) return 1m;
        double raw = (double)range / targetTicks;
        double magnitude = Math.Pow(10.0, Math.Floor(Math.Log10(raw)));
        double residual = raw / magnitude;
        double nice = residual <= 1.5 ? 1.0
            : residual <= 3.0 ? 2.0
            : residual <= 7.0 ? 5.0
            : 10.0;
        return (decimal)(nice * magnitude);
    }
}

/// <summary>
/// Lightweight native Avalonia candlestick chart inspired by TradingView dark theme.
/// Renders strictly read-only committed candles, volume, Entry/SL/TP/Trailing/Exit overlays,
/// Risk/Reward zones, crosshair, zoom, and pan without WebView2 or external chart libraries.
/// </summary>
public sealed class TradingViewCandleChart : Control
{
    public static readonly StyledProperty<SignalChartSnapshot?> SnapshotProperty =
        AvaloniaProperty.Register<TradingViewCandleChart, SignalChartSnapshot?>(nameof(Snapshot));

    public static readonly StyledProperty<bool> ShowZonesProperty =
        AvaloniaProperty.Register<TradingViewCandleChart, bool>(nameof(ShowZones), true);

    public static readonly StyledProperty<int> ResetRevisionProperty =
        AvaloniaProperty.Register<TradingViewCandleChart, int>(nameof(ResetRevision));

    private const double PriceAxisWidth = 88.0;
    private const double TimeAxisHeight = 24.0;
    private const double TopHudPadding = 8.0;

    private static readonly SolidColorBrush BgBrush = new(Color.Parse("#131722"));
    private static readonly SolidColorBrush AxisSepBrush = new(Color.Parse("#2A2E39"));
    private static readonly SolidColorBrush GridBrush = new(Color.Parse("#1E222D"));
    private static readonly SolidColorBrush AxisTextBrush = new(Color.Parse("#848E9C"));
    private static readonly SolidColorBrush HudTextBrush = new(Color.Parse("#D1D4DC"));
    private static readonly SolidColorBrush HudMutedBrush = new(Color.Parse("#8B949E"));
    private static readonly SolidColorBrush BullBrush = new(Color.Parse("#26A69A"));
    private static readonly SolidColorBrush BearBrush = new(Color.Parse("#EF5350"));
    private static readonly SolidColorBrush BullVolBrush = new(Color.FromArgb(0x45, 0x26, 0xA6, 0x9A));
    private static readonly SolidColorBrush BearVolBrush = new(Color.FromArgb(0x45, 0xEF, 0x53, 0x50));
    private static readonly SolidColorBrush EntryBrush = new(Color.Parse("#2962FF"));
    private static readonly SolidColorBrush TrailBrush = new(Color.Parse("#FF9800"));
    private static readonly SolidColorBrush Tp2Brush = new(Color.Parse("#00E676"));
    private static readonly SolidColorBrush RiskZoneBrush = new(Color.FromArgb(0x28, 0xEF, 0x53, 0x50));
    private static readonly SolidColorBrush RewardZoneBrush = new(Color.FromArgb(0x24, 0x26, 0xA6, 0x9A));
    private static readonly SolidColorBrush CrosshairBrush = new(Color.Parse("#758696"));
    private static readonly SolidColorBrush CrosshairBadgeBg = new(Color.Parse("#363A45"));
    private static readonly SolidColorBrush WhiteTextBrush = new(Color.Parse("#FFFFFF"));
    private static readonly SolidColorBrush HudBgBrush = new(Color.FromArgb(0xCC, 0x13, 0x17, 0x22));

    private static readonly Pen AxisSepPen = new(AxisSepBrush, 1.0);
    private static readonly Pen GridPen = new(GridBrush, 1.0);
    private static readonly Pen BullWickPen = new(BullBrush, 1.0);
    private static readonly Pen BearWickPen = new(BearBrush, 1.0);
    private static readonly Pen EntryPen = new(EntryBrush, 1.5);
    private static readonly Pen SlPen = new(BearBrush, 1.25, new DashStyle([5, 3], 0));
    private static readonly Pen TrailPen = new(TrailBrush, 1.5);
    private static readonly Pen Tp1Pen = new(BullBrush, 1.4);
    private static readonly Pen Tp2Pen = new(Tp2Brush, 1.2, new DashStyle([2, 3], 0));
    private static readonly Pen TradeConnectorPen = new(HudMutedBrush, 1.1, new DashStyle([3, 3], 0));
    private static readonly Pen CrosshairPen = new(CrosshairBrush, 1.0, new DashStyle([4, 4], 0));

    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface MonoTypeface = new("Consolas");

    private ChartViewport _viewport;
    private string _viewKey = string.Empty;
    private int _lastCandleCount;
    private Point? _pointer;
    private bool _dragging;
    private double _dragStartX;
    private ChartViewport _dragStartViewport;

    static TradingViewCandleChart()
    {
        AffectsRender<TradingViewCandleChart>(SnapshotProperty, ShowZonesProperty);
    }

    public TradingViewCandleChart()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Cross);
    }

    public SignalChartSnapshot? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public bool ShowZones
    {
        get => GetValue(ShowZonesProperty);
        set => SetValue(ShowZonesProperty, value);
    }

    public int ResetRevision
    {
        get => GetValue(ResetRevisionProperty);
        set => SetValue(ResetRevisionProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SnapshotProperty)
        {
            SyncViewport(forceReset: false);
            InvalidateVisual();
        }
        else if (change.Property == ResetRevisionProperty)
        {
            SyncViewport(forceReset: true);
            InvalidateVisual();
        }
    }

    private void SyncViewport(bool forceReset)
    {
        SignalChartSnapshot? snap = Snapshot;
        if (snap is null || snap.Candles.Count == 0)
        {
            _viewport = new(0, 0);
            _viewKey = string.Empty;
            _lastCandleCount = 0;
            return;
        }

        string nextKey = $"{snap.Symbol}|{snap.Timeframe}|{snap.ActiveOverlay?.SignalId}|{snap.FocusUtc?.UtcTicks}";
        if (forceReset || !StringComparer.Ordinal.Equals(_viewKey, nextKey) || _viewport.VisibleCount <= 0)
        {
            int? focusIdx = TradingViewChartLayout.FindBarIndex(snap.Candles, snap.FocusUtc);
            int? exitIdx = snap.ActiveOverlay?.ExitUtc is { } exitUtc
                ? TradingViewChartLayout.FindBarIndex(snap.Candles, exitUtc)
                : null;
            _viewport = TradingViewChartLayout.AutoFit(snap.Candles.Count, focusIdx, exitIdx);
            _viewKey = nextKey;
            _lastCandleCount = snap.Candles.Count;
            return;
        }

        if (snap.Candles.Count > _lastCandleCount)
        {
            bool wasAtRightEdge = _viewport.StartIndex + _viewport.VisibleCount >= _lastCandleCount + TradingViewChartLayout.RightPaddingBars - 1;
            int delta = snap.Candles.Count - _lastCandleCount;
            _lastCandleCount = snap.Candles.Count;
            if (wasAtRightEdge)
            {
                _viewport = TradingViewChartLayout.Pan(_viewport, snap.Candles.Count, delta);
            }
        }
        else if (snap.Candles.Count < _lastCandleCount)
        {
            _viewport = TradingViewChartLayout.AutoFit(snap.Candles.Count,
                TradingViewChartLayout.FindBarIndex(snap.Candles, snap.FocusUtc));
            _lastCandleCount = snap.Candles.Count;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point pos = e.GetPosition(this);
        _pointer = pos;
        SignalChartSnapshot? snap = Snapshot;
        if (_dragging && snap is { Candles.Count: > 0 })
        {
            double plotWidth = Math.Max(1.0, Bounds.Width - PriceAxisWidth);
            double pitch = plotWidth / Math.Max(1, _viewport.VisibleCount);
            int deltaBars = (int)Math.Round((_dragStartX - pos.X) / pitch);
            _viewport = TradingViewChartLayout.Pan(_dragStartViewport, snap.Candles.Count, deltaBars);
        }

        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        if (!_dragging) InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPoint point = e.GetCurrentPoint(this);
        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed)
        {
            SyncViewport(forceReset: true);
            InvalidateVisual();
            return;
        }

        if (point.Properties.IsLeftButtonPressed && Snapshot is { Candles.Count: > 0 })
        {
            _dragging = true;
            _dragStartX = point.Position.X;
            _dragStartViewport = _viewport;
            e.Pointer.Capture(this);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        SignalChartSnapshot? snap = Snapshot;
        if (snap is null || snap.Candles.Count == 0) return;
        double plotWidth = Math.Max(1.0, Bounds.Width - PriceAxisWidth);
        double anchor = Math.Clamp(e.GetPosition(this).X / plotWidth, 0.0, 1.0);
        _viewport = TradingViewChartLayout.Zoom(_viewport, snap.Candles.Count, anchor, e.Delta.Y);
        InvalidateVisual();
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width < 40 || height < 40) return;

        Rect full = new(0, 0, width, height);
        context.FillRectangle(BgBrush, full);

        SignalChartSnapshot? snap = Snapshot;
        if (snap is null || snap.Candles.Count == 0 || _viewport.VisibleCount <= 0)
        {
            string message = snap?.EmptyMessage ?? "Нет данных для отображения.";
            FormattedText empty = MakeText(message, 13, HudMutedBrush, UiTypeface);
            context.DrawText(empty, new Point((width - empty.Width) / 2.0, (height - empty.Height) / 2.0));
            return;
        }

        double plotWidth = Math.Max(10.0, width - PriceAxisWidth);
        double plotHeight = Math.Max(10.0, height - TimeAxisHeight);
        Rect plotRect = new(0, 0, plotWidth, plotHeight);

        int start = Math.Clamp(_viewport.StartIndex, 0, snap.Candles.Count - 1);
        int visible = Math.Max(1, _viewport.VisibleCount);
        int endIndex = Math.Min(snap.Candles.Count, start + visible);
        double pitch = plotWidth / visible;
        double bodyWidth = Math.Clamp(pitch * 0.68, 1.0, 18.0);

        ChartPriceRange range = TradingViewChartLayout.ComputePriceRange(snap.Candles, new(start, visible), snap.ActiveOverlay);
        decimal priceSpan = range.MaxPrice - range.MinPrice;
        if (priceSpan <= 0m) priceSpan = 1m;

        double PriceToY(decimal price) =>
            plotHeight - (double)((price - range.MinPrice) / priceSpan) * plotHeight;

        decimal YToPrice(double y) =>
            range.MinPrice + (decimal)((plotHeight - y) / plotHeight) * priceSpan;

        double IndexToX(int index) => (index - start + 0.5) * pitch;

        // 1. Grid + axes
        DrawGrid(context, snap.Candles, start, visible, plotWidth, plotHeight, range, priceSpan, PriceToY, IndexToX);

        List<PriceBadge> badges = [];

        using (context.PushClip(plotRect))
        {
            // 2. Active signal zones behind candles
            if (snap.ActiveOverlay is { } zoneOverlay && ShowZones)
            {
                DrawZones(context, snap.Candles, zoneOverlay, plotWidth, PriceToY, IndexToX);
            }

            // 3. Volume histogram (bottom 15% of plot)
            DrawVolume(context, snap.Candles, start, visible, plotHeight, pitch, bodyWidth, IndexToX);

            // 4. Candlesticks
            DrawCandles(context, snap.Candles, start, visible, bodyWidth, PriceToY, IndexToX);

            // 5. Market overview signal markers
            if (snap.Markers.Count > 0 && snap.ActiveOverlay is null)
            {
                DrawOverviewMarkers(context, snap.Candles, snap.Markers, start, visible, PriceToY, IndexToX);
            }

            // 6. Active signal overlays (lines, trailing SL, markers, exit pill)
            if (snap.ActiveOverlay is { } overlay)
            {
                DrawActiveOverlay(context, snap.Candles, overlay, plotWidth, PriceToY, IndexToX, badges);
            }

            // 7. Last close subtle dashed line + badge
            ChartCandle lastCandle = snap.Candles[^1];
            double lastY = PriceToY(lastCandle.Close);
            if (lastY >= 0 && lastY <= plotHeight)
            {
                SolidColorBrush lastColor = lastCandle.Close >= lastCandle.Open ? BullBrush : BearBrush;
                badges.Add(new PriceBadge(lastY, TradingViewChartLayout.FormatPrice(lastCandle.Close), lastColor, Priority: 0));
                context.DrawLine(new Pen(lastColor, 0.8, new DashStyle([2, 3], 0)), new Point(0, lastY), new Point(plotWidth, lastY));
            }
        }

        // 8. Axis separator lines
        context.DrawLine(AxisSepPen, new Point(plotWidth, 0), new Point(plotWidth, height));
        context.DrawLine(AxisSepPen, new Point(0, plotHeight), new Point(width, plotHeight));

        // 9. Right-axis colored badges (with vertical overlap prevention)
        DrawPriceBadges(context, badges, plotWidth, plotHeight);

        // 10. Hover crosshair & HUD
        int hudIndex = snap.Candles.Count - 1;
        if (_pointer is { } ptr && ptr.X >= 0 && ptr.X <= plotWidth && ptr.Y >= 0 && ptr.Y <= plotHeight)
        {
            int rawIndex = start + (int)(ptr.X / pitch);
            int hovered = Math.Clamp(rawIndex, start, Math.Max(start, endIndex - 1));
            hudIndex = rawIndex >= endIndex ? snap.Candles.Count - 1 : hovered;
            double crossX = rawIndex >= endIndex ? ptr.X : IndexToX(hovered);
            context.DrawLine(CrosshairPen, new Point(crossX, 0), new Point(crossX, plotHeight));
            context.DrawLine(CrosshairPen, new Point(0, ptr.Y), new Point(plotWidth, ptr.Y));

            decimal hoverPrice = YToPrice(ptr.Y);
            DrawSingleAxisBadge(context, plotWidth + 1, ptr.Y, PriceAxisWidth - 2,
                TradingViewChartLayout.FormatPrice(hoverPrice), CrosshairBadgeBg, WhiteTextBrush, plotHeight);

            string timeLabel = TradingViewChartLayout.TimeAtSlot(snap.Candles, rawIndex).ToUniversalTime()
                .ToString(snap.Timeframe == "1d" ? "dd.MM.yyyy" : "dd.MM HH:mm", CultureInfo.InvariantCulture);
            FormattedText timeFt = MakeText(timeLabel, 10.5, WhiteTextBrush, MonoTypeface);
            double tx = Math.Clamp(crossX - (timeFt.Width + 10) / 2.0, 2, plotWidth - timeFt.Width - 12);
            context.FillRectangle(CrosshairBadgeBg, new Rect(tx, plotHeight + 2, timeFt.Width + 10, TimeAxisHeight - 4), 2);
            context.DrawText(timeFt, new Point(tx + 5, plotHeight + (TimeAxisHeight - timeFt.Height) / 2.0));
        }

        DrawHud(context, snap, snap.Candles[hudIndex], plotWidth);
    }

    private static void DrawGrid(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        int start,
        int visible,
        double plotWidth,
        double plotHeight,
        ChartPriceRange range,
        decimal priceSpan,
        Func<decimal, double> priceToY,
        Func<int, double> indexToX)
    {
        decimal step = TradingViewChartLayout.NiceStep(priceSpan, 6);
        decimal firstTick = Math.Ceiling(range.MinPrice / step) * step;
        for (decimal p = firstTick; p <= range.MaxPrice; p += step)
        {
            double y = priceToY(p);
            if (y < 6 || y > plotHeight - 6) continue;
            context.DrawLine(GridPen, new Point(0, y), new Point(plotWidth, y));
            FormattedText ft = MakeText(TradingViewChartLayout.FormatPrice(p), 10.5, AxisTextBrush, MonoTypeface);
            context.DrawText(ft, new Point(plotWidth + 6, y - ft.Height / 2.0));
        }

        int endIndex = Math.Min(candles.Count, start + visible);
        int desiredTimeTicks = Math.Clamp((int)(plotWidth / 120.0), 3, 10);
        int barStep = Math.Max(1, visible / desiredTimeTicks);
        bool daily = endIndex - start > 1 && candles[Math.Min(start + 1, candles.Count - 1)].OpenUtc - candles[start].OpenUtc >= TimeSpan.FromHours(20);
        string fmt = daily ? "dd.MM" : "dd.MM HH:mm";
        for (int i = start; i < endIndex; i += barStep)
        {
            double x = indexToX(i);
            context.DrawLine(GridPen, new Point(x, 0), new Point(x, plotHeight));
            FormattedText ft = MakeText(candles[i].OpenUtc.ToUniversalTime().ToString(fmt, CultureInfo.InvariantCulture), 10.5, AxisTextBrush, MonoTypeface);
            double lx = x - ft.Width / 2.0;
            if (lx >= 2 && lx + ft.Width <= plotWidth - 2)
            {
                context.DrawText(ft, new Point(lx, plotHeight + (TimeAxisHeight - ft.Height) / 2.0));
            }
        }
    }

    private static void DrawVolume(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        int start,
        int visible,
        double plotHeight,
        double pitch,
        double bodyWidth,
        Func<int, double> indexToX)
    {
        int endIndex = Math.Min(candles.Count, start + visible);
        decimal maxVol = 0m;
        for (int i = start; i < endIndex; i++)
        {
            if (candles[i].Volume > maxVol) maxVol = candles[i].Volume;
        }

        if (maxVol <= 0m) return;
        double maxBarHeight = plotHeight * 0.15;
        double volWidth = Math.Max(1.0, Math.Min(bodyWidth, pitch * 0.72));
        for (int i = start; i < endIndex; i++)
        {
            ChartCandle c = candles[i];
            double h = (double)(c.Volume / maxVol) * maxBarHeight;
            if (h <= 0.5) continue;
            double x = indexToX(i) - volWidth / 2.0;
            context.FillRectangle(c.Close >= c.Open ? BullVolBrush : BearVolBrush, new Rect(x, plotHeight - h, volWidth, h));
        }
    }

    private static void DrawCandles(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        int start,
        int visible,
        double bodyWidth,
        Func<decimal, double> priceToY,
        Func<int, double> indexToX)
    {
        int endIndex = Math.Min(candles.Count, start + visible);
        for (int i = start; i < endIndex; i++)
        {
            ChartCandle c = candles[i];
            bool bull = c.Close >= c.Open;
            double x = indexToX(i);
            double highY = priceToY(c.High);
            double lowY = priceToY(c.Low);
            double openY = priceToY(c.Open);
            double closeY = priceToY(c.Close);

            context.DrawLine(bull ? BullWickPen : BearWickPen, new Point(x, highY), new Point(x, lowY));
            double top = Math.Min(openY, closeY);
            double bodyH = Math.Max(1.0, Math.Abs(closeY - openY));
            context.FillRectangle(bull ? BullBrush : BearBrush, new Rect(x - bodyWidth / 2.0, top, bodyWidth, bodyH));
        }
    }

    private static void DrawZones(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        ChartSignalOverlay overlay,
        double plotWidth,
        Func<decimal, double> priceToY,
        Func<int, double> indexToX)
    {
        decimal? anchorPrice = overlay.EntryPrice ?? overlay.SignalReferencePrice;
        if (anchorPrice is not { } entry) return;
        int? startIdx = TradingViewChartLayout.FindBarIndex(candles, overlay.EntryUtc ?? overlay.DecisionUtc);
        if (startIdx is null) return;
        int? endIdx = overlay.ExitUtc is { } exitUtc ? TradingViewChartLayout.FindBarIndex(candles, exitUtc) : null;
        double xStart = indexToX(startIdx.Value);
        double? rawXEnd = endIdx is { } ex ? indexToX(ex) : null;
        if (TradingViewChartLayout.ComputeOverlaySpan(xStart, rawXEnd, plotWidth) is not { } span) return;
        double x1 = span.X1;
        double x2 = span.X2;
        double entryY = priceToY(entry);

        if (overlay.InitialStop is { } sl)
        {
            double slY = priceToY(sl);
            context.FillRectangle(RiskZoneBrush, new Rect(x1, Math.Min(entryY, slY), x2 - x1, Math.Max(1.0, Math.Abs(slY - entryY))));
        }

        if (overlay.Tp1 is { } tp1)
        {
            double tpY = priceToY(tp1);
            context.FillRectangle(RewardZoneBrush, new Rect(x1, Math.Min(entryY, tpY), x2 - x1, Math.Max(1.0, Math.Abs(tpY - entryY))));
        }
    }

    private static void DrawOverviewMarkers(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        IReadOnlyList<ChartMarker> markers,
        int start,
        int visible,
        Func<decimal, double> priceToY,
        Func<int, double> indexToX)
    {
        int end = Math.Min(candles.Count, start + visible);
        HashSet<(int Bar, bool IsLong)> drawn = [];
        foreach (ChartMarker marker in markers)
        {
            int? idx = TradingViewChartLayout.FindBarIndex(candles, marker.AtUtc);
            if (idx is not { } i || i < start || i >= end || !drawn.Add((i, marker.IsLong))) continue;
            ChartCandle c = candles[i];
            double x = indexToX(i);
            double y = marker.IsLong ? priceToY(c.Low) + 10 : priceToY(c.High) - 10;
            DrawTriangle(context, x, y, marker.IsLong, marker.IsLong ? BullBrush : BearBrush, 4.5);
        }
    }

    private static void DrawActiveOverlay(
        DrawingContext context,
        IReadOnlyList<ChartCandle> candles,
        ChartSignalOverlay overlay,
        double plotWidth,
        Func<decimal, double> priceToY,
        Func<int, double> indexToX,
        List<PriceBadge> badges)
    {
        int? anchorIdx = TradingViewChartLayout.FindBarIndex(candles, overlay.EntryUtc ?? overlay.DecisionUtc);
        if (anchorIdx is null) return;
        int? exitIdx = overlay.ExitUtc is { } exitUtc ? TradingViewChartLayout.FindBarIndex(candles, exitUtc) : null;

        double xStart = indexToX(anchorIdx.Value);
        double? rawXEnd = exitIdx is { } ex ? indexToX(ex) : null;
        if (TradingViewChartLayout.ComputeOverlaySpan(xStart, rawXEnd, plotWidth, 18.0) is not { } span) return;
        double xLineStart = span.X1;
        double xEnd = span.X2;
        bool isLong = overlay.Side.Equals("Long", StringComparison.OrdinalIgnoreCase);

        // Entry level
        if (overlay.EntryPrice is { } entry)
        {
            double y = priceToY(entry);
            context.DrawLine(EntryPen, new Point(xLineStart, y), new Point(xEnd, y));
            badges.Add(new PriceBadge(y, $"Entry {TradingViewChartLayout.FormatPrice(entry)}", EntryBrush, Priority: 3));
            if (xStart >= 0 && xStart <= plotWidth)
            {
                DrawTriangle(context, xStart, isLong ? y + 10 : y - 10, isLong, EntryBrush, 6.0);
            }
        }
        else if (overlay.SignalReferencePrice is { } sigRef)
        {
            double y = priceToY(sigRef);
            context.DrawLine(EntryPen, new Point(xLineStart, y), new Point(xEnd, y));
            badges.Add(new PriceBadge(y, $"Ref {TradingViewChartLayout.FormatPrice(sigRef)}", EntryBrush, Priority: 3));
            if (xStart >= 0 && xStart <= plotWidth)
            {
                DrawTriangle(context, xStart, isLong ? y + 10 : y - 10, isLong, EntryBrush, 5.5);
            }
        }

        // Initial SL
        if (overlay.InitialStop is { } sl)
        {
            double y = priceToY(sl);
            context.DrawLine(SlPen, new Point(xLineStart, y), new Point(xEnd, y));
            badges.Add(new PriceBadge(y, $"SL {TradingViewChartLayout.FormatPrice(sl)}", BearBrush, Priority: 2));
        }

        // Trailing SL step path (only when stop actually moved away from Initial SL)
        if (TradingViewChartLayout.HasMovedStop(overlay))
        {
            List<ChartStopStep> ordered = overlay.StopSteps
                .OrderBy(static s => s.AtUtc)
                .ToList();
            if (ordered.Count > 0)
            {
                double? prevX = null;
                double? prevY = null;
                foreach (ChartStopStep step in ordered)
                {
                    int? sIdx = TradingViewChartLayout.FindBarIndex(candles, step.AtUtc);
                    if (sIdx is null) continue;
                    double sx = Math.Max(xLineStart, indexToX(sIdx.Value));
                    double sy = priceToY(step.Price);
                    if (prevX is { } px && prevY is { } py)
                    {
                        context.DrawLine(TrailPen, new Point(px, py), new Point(sx, py));
                        context.DrawLine(TrailPen, new Point(sx, py), new Point(sx, sy));
                    }

                    prevX = sx;
                    prevY = sy;
                }

                if (prevX is { } lastX && prevY is { } lastY && lastX < xEnd)
                {
                    context.DrawLine(TrailPen, new Point(lastX, lastY), new Point(xEnd, lastY));
                }
            }

            if (overlay.CurrentStop is { } latestSl)
            {
                double cy = priceToY(latestSl);
                badges.Add(new PriceBadge(cy, $"CurSL {TradingViewChartLayout.FormatPrice(latestSl)}", TrailBrush, Priority: 2));
            }
        }

        // TP1 / TP2
        if (overlay.Tp1 is { } tp1)
        {
            double y = priceToY(tp1);
            context.DrawLine(Tp1Pen, new Point(xLineStart, y), new Point(xEnd, y));
            string label = overlay.Tp2.HasValue ? $"TP1 {TradingViewChartLayout.FormatPrice(tp1)}" : $"TP {TradingViewChartLayout.FormatPrice(tp1)}";
            badges.Add(new PriceBadge(y, label, BullBrush, Priority: 2));
        }

        if (overlay.Tp2 is { } tp2)
        {
            double y = priceToY(tp2);
            context.DrawLine(Tp2Pen, new Point(xLineStart, y), new Point(xEnd, y));
            badges.Add(new PriceBadge(y, $"TP2 {TradingViewChartLayout.FormatPrice(tp2)}", Tp2Brush, Priority: 1));
        }

        // Exit marker & trade connector
        if (exitIdx is { } exIdx && overlay.ExitPrice is { } exitPrice)
        {
            double exX = indexToX(exIdx);
            double exY = priceToY(exitPrice);
            if (overlay.EntryPrice is { } en)
            {
                context.DrawLine(TradeConnectorPen, new Point(xStart, priceToY(en)), new Point(exX, exY));
            }

            if (exX >= 0 && exX <= plotWidth)
            {
                SolidColorBrush exitBrush = overlay.NetPercent is >= 0m ? BullBrush : BearBrush;
                context.DrawEllipse(exitBrush, new Pen(WhiteTextBrush, 1.2), new Point(exX, exY), 4.8, 4.8);
                string pct = overlay.NetPercent is { } net
                    ? $" {(net >= 0m ? "+" : "")}{net.ToString("0.00", CultureInfo.InvariantCulture)}%"
                    : string.Empty;
                string exitText = $"Exit{pct}";
                FormattedText ft = MakeText(exitText, 10.5, WhiteTextBrush, MonoTypeface);
                double pillX = Math.Clamp(exX + 8, 4, Math.Max(4, plotWidth - ft.Width - 16));
                double pillY = Math.Max(TopHudPadding + 36, exY - (ft.Height + 6) / 2.0);
                context.FillRectangle(exitBrush, new Rect(pillX, pillY, ft.Width + 10, ft.Height + 4), 3);
                context.DrawText(ft, new Point(pillX + 5, pillY + 2));
                string exitFormatted = TradingViewChartLayout.FormatPrice(exitPrice);
                int matchIdx = -1;
                string? mergedLabel = null;
                string[] levelPrefixes = ["SL ", "CurSL ", "TP ", "TP1 ", "TP2 "];
                for (int bi = 0; bi < badges.Count; bi++)
                {
                    string existing = badges[bi].Text;
                    foreach (string prefix in levelPrefixes)
                    {
                        if (string.Equals(existing, prefix + exitFormatted, StringComparison.Ordinal))
                        {
                            matchIdx = bi;
                            mergedLabel = $"{prefix.TrimEnd()}·Exit {exitFormatted}";
                            break;
                        }
                    }

                    if (matchIdx >= 0) break;
                }

                if (matchIdx >= 0 && mergedLabel is not null)
                {
                    badges[matchIdx] = badges[matchIdx] with { Text = mergedLabel };
                }
                else
                {
                    badges.Add(new PriceBadge(exY, $"Exit {exitFormatted}", exitBrush, Priority: 1));
                }
            }
        }
    }

    private static void DrawTriangle(DrawingContext context, double x, double y, bool up, IBrush brush, double size)
    {
        StreamGeometry geometry = new();
        using (StreamGeometryContext gc = geometry.Open())
        {
            if (up)
            {
                gc.BeginFigure(new Point(x, y - size), true);
                gc.LineTo(new Point(x - size * 0.85, y + size * 0.7));
                gc.LineTo(new Point(x + size * 0.85, y + size * 0.7));
            }
            else
            {
                gc.BeginFigure(new Point(x, y + size), true);
                gc.LineTo(new Point(x - size * 0.85, y - size * 0.7));
                gc.LineTo(new Point(x + size * 0.85, y - size * 0.7));
            }

            gc.EndFigure(true);
        }

        context.DrawGeometry(brush, null, geometry);
    }

    private static void DrawPriceBadges(DrawingContext context, List<PriceBadge> badges, double plotWidth, double plotHeight)
    {
        if (badges.Count == 0) return;
        const double badgeHeight = 17.0;
        List<PriceBadge> sorted = badges
            .OrderBy(static b => b.Y)
            .ThenByDescending(static b => b.Priority)
            .ToList();

        double[] placedY = TradingViewChartLayout.LayoutPriceBadges(
            sorted.Select(static b => b.Y).ToArray(),
            plotHeight,
            badgeHeight,
            1.0);

        for (int i = 0; i < sorted.Count; i++)
        {
            PriceBadge badge = sorted[i];
            DrawSingleAxisBadge(context, plotWidth + 1, placedY[i], PriceAxisWidth - 2, badge.Text, badge.Background, WhiteTextBrush, plotHeight);
        }
    }

    private static void DrawSingleAxisBadge(
        DrawingContext context,
        double x,
        double centerY,
        double width,
        string text,
        IBrush bg,
        IBrush fg,
        double plotHeight)
    {
        const double height = 17.0;
        double top = Math.Clamp(centerY - height / 2.0, 0, Math.Max(0, plotHeight - height));
        context.FillRectangle(bg, new Rect(x, top, width, height), 2);
        FormattedText ft = MakeText(text, 9.8, fg, MonoTypeface);
        context.DrawText(ft, new Point(x + 4, top + (height - ft.Height) / 2.0));
    }

    private static void DrawHud(DrawingContext context, SignalChartSnapshot snap, ChartCandle candle, double plotWidth)
    {
        decimal changePct = candle.Open > 0m ? (candle.Close - candle.Open) / candle.Open * 100m : 0m;
        string sign = changePct >= 0m ? "+" : string.Empty;
        string line1 = string.Create(CultureInfo.InvariantCulture,
            $"{snap.Symbol} · {snap.Timeframe} · O {TradingViewChartLayout.FormatPrice(candle.Open)}  H {TradingViewChartLayout.FormatPrice(candle.High)}  L {TradingViewChartLayout.FormatPrice(candle.Low)}  C {TradingViewChartLayout.FormatPrice(candle.Close)} ({sign}{changePct:F2}%)  V {candle.Volume:0.##}");
        SolidColorBrush line1Color = candle.Close >= candle.Open ? BullBrush : BearBrush;
        FormattedText ft1 = MakeText(line1, 11.2, line1Color, MonoTypeface);

        double boxWidth = Math.Min(plotWidth - 16, ft1.Width + 14);
        string? line2 = null;
        if (snap.ActiveOverlay is { } ov)
        {
            string entryText = FormatPriceOrDash(ov.EntryPrice ?? ov.SignalReferencePrice);
            string slText = FormatPriceOrDash(ov.InitialStop);
            string tpText = FormatPriceOrDash(ov.Tp1);
            line2 = $"{ov.Side.ToUpperInvariant()} · {ov.PolicyLabel} · Entry {entryText} · SL {slText} · TP {tpText} · {ov.State}";
        }

        FormattedText? ft2 = line2 is null ? null : MakeText(line2, 10.6, HudTextBrush, UiTypeface);
        if (ft2 is not null) boxWidth = Math.Min(plotWidth - 16, Math.Max(boxWidth, ft2.Width + 14));
        double boxHeight = ft2 is null ? ft1.Height + 8 : ft1.Height + ft2.Height + 11;

        context.FillRectangle(HudBgBrush, new Rect(8, TopHudPadding, Math.Max(60, boxWidth), boxHeight), 4);
        context.DrawText(ft1, new Point(14, TopHudPadding + 4));
        if (ft2 is not null)
        {
            context.DrawText(ft2, new Point(14, TopHudPadding + ft1.Height + 7));
        }
    }

    private static string FormatPriceOrDash(decimal? value) =>
        value is { } v ? TradingViewChartLayout.FormatPrice(v) : "—";

    private static FormattedText MakeText(string text, double size, IBrush brush, Typeface typeface) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush);

    private readonly record struct PriceBadge(double Y, string Text, IBrush Background, int Priority);
}
