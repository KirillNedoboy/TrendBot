using ScottPlot;
using ScottPlot.MultiplotLayouts;
using ScottPlot.Plottables;
using TradingBot.Core;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Charts;

public sealed partial class TerminalChartDocument : IDisposable
{
    private static readonly Color Background = Color.FromHex("#10161D");
    private static readonly Color Text = Color.FromHex("#9BA8B8");
    private static readonly Color Green = Color.FromHex("#64B49B");
    private static readonly Color Red = Color.FromHex("#DC7B83");
    private static readonly Color Amber = Color.FromHex("#D3AA68");
    private static readonly Color Blue = Color.FromHex("#8AA9CC");
    private Crosshair[] _crosshairs = [];
    private double[] _times = [];
    private DesktopFrame? _frame;

    public TerminalChartDocument(Plot? pricePlot = null)
    {
        Plots = [pricePlot ?? new Plot(), new(), new(), new(), new()];
        Multiplot = new(Plots[0]);
        foreach (Plot plot in Plots.Skip(1)) Multiplot.AddPlot(plot);
        CustomGrid layout = new();
        layout.Set(Plots[0], new GridCell(0, 0, 9, 1, rowSpan: 5));
        for (int i = 1; i < Plots.Length; i++) layout.Set(Plots[i], new GridCell(4 + i, 0, 9, 1));
        Multiplot.Layout = layout;
        Multiplot.SharedAxes.ShareX(Plots);
        for (int i = 0; i < Plots.Length; i++) Style(Plots[i], last: i == Plots.Length - 1);
        Plots[0].Legend.IsVisible = false;
        Plots[1].Legend.IsVisible = false;
    }

    public Plot[] Plots { get; }
    public Multiplot Multiplot { get; }
    public int CandleCount => _frame?.Candles.Count ?? 0;

    public void Update(DesktopFrame? frame, IReadOnlySet<string> layers, string? signalId, bool resetView)
    {
        ArgumentNullException.ThrowIfNull(layers);
        AxisLimits previous = Plots[0].Axes.GetLimits();
        bool sameSelection = _frame?.Selection == frame?.Selection;
        _frame = frame;
        _liveView = null;
        _liveCandles = [];
        _livePlottables.Clear();
        LastLivePrice = null;
        foreach (Plot plot in Plots) plot.Clear();
        if (frame is null || frame.Candles.Count == 0) { _crosshairs = []; _times = []; return; }
        _times = frame.Candles.Select(static c => c.ClosedAt.UtcDateTime.ToOADate()).ToArray();
        OHLC[] prices = frame.Candles.Select(c => new OHLC((double)c.Open, (double)c.High, (double)c.Low,
            (double)c.Close, c.ClosedAt.UtcDateTime, frame.Selection.Interval)).ToArray();
        CandlestickPlot candles = Plots[0].Add.Candlestick(prices);
        candles.RisingColor = Green;
        candles.FallingColor = Red;
        if (layers.Contains("donchian")) AddDonchian(frame);
        if (layers.Contains("structure")) AddZones(frame, higher: false);
        if (layers.Contains("htf")) AddZones(frame, higher: true);
        if (layers.Contains("kemad")) AddKemad(frame);
        if (layers.Contains("pivot")) AddPivot(frame);
        if (layers.Contains("levels")) AddSignalLevels(frame, signalId);
        if (layers.Contains("events")) AddEvents(frame, signalId);
        AddIndicatorPanels(frame);
        foreach (Plot plot in Plots) plot.Axes.AutoScale();
        double left = _times[0] - frame.Selection.Interval.TotalDays;
        double right = _times[^1] + frame.Selection.Interval.TotalDays * 2;
        if (!resetView && sameSelection && double.IsFinite(previous.Left) && double.IsFinite(previous.Right) && previous.Right > previous.Left)
        {
            left = previous.Left;
            right = previous.Right;
        }
        foreach (Plot plot in Plots) plot.Axes.SetLimitsX(left, right);
        CreateCrosshairs(_times[^1]);
    }

    private void AddDonchian(DesktopFrame frame)
    {
        (int Period, Color Color)[] channels = [(13, Text.WithAlpha(.65)), (21, Green.WithAlpha(.65)), (55, Blue), (89, Amber.WithAlpha(.7))];
        foreach (var channel in channels)
        {
            AddSeries(Plots[0], frame, p => p.Donchian.FirstOrDefault(c => c.Period == channel.Period)?.Upper, $"Donchian {channel.Period} upper", channel.Color);
            AddSeries(Plots[0], frame, p => p.Donchian.FirstOrDefault(c => c.Period == channel.Period)?.Lower, $"Donchian {channel.Period} lower", channel.Color);
        }
    }

    private void AddZones(DesktopFrame frame, bool higher)
    {
        if (frame.View.CurrentMarketState is not { } market) return;
        IEnumerable<StructuralZone> zones = higher ? market.HigherZones : market.LocalZones;
        foreach (StructuralZone zone in zones.Where(static z => z.Active))
        {
            double start = Math.Max(_times[0], zone.RoleAvailableAt.Value.UtcDateTime.ToOADate());
            double end = market.Cursor.AsOf.Value.UtcDateTime.ToOADate();
            if (start > end) continue;
            var line = Plots[0].Add.Line(start, (double)zone.Anchor, end, (double)zone.Anchor);
            line.Color = higher ? Amber.WithAlpha(.65) : Text.WithAlpha(.6);
            line.LineWidth = higher ? 1.5f : 1;
            line.LinePattern = higher ? LinePattern.Dashed : LinePattern.Dotted;
            line.LegendText = $"{(higher ? "HTF" : "Local")} {zone.Role} {zone.Anchor}";
        }
    }

    private void AddKemad(DesktopFrame frame)
    {
        AddSeries(Plots[0], frame, p => p.Features?.KemadMtr?.Center, "KEMAD/MTR center · diagnostic", Amber);
        AddSeries(Plots[0], frame, p => p.Features?.KemadMtr?.Lower, "KEMAD/MTR lower · diagnostic", Amber.WithAlpha(.35), dashed: true);
        AddSeries(Plots[0], frame, p => p.Features?.KemadMtr?.Upper, "KEMAD/MTR upper · diagnostic", Amber.WithAlpha(.35), dashed: true);
    }

    private void AddPivot(DesktopFrame frame) => AddSeries(Plots[0], frame,
        p => p.ExitFeatures is { } e ? e.OriginalPivotDirection switch
        {
            ResearchChannelDirection.Bullish => e.OriginalPivotLower,
            ResearchChannelDirection.Bearish => e.OriginalPivotUpper,
            _ => null
        } : null, "Confirmed HL2 Pivot SuperTrend · alternative exit", Green, dashed: true);

    private void AddSignalLevels(DesktopFrame frame, string? signalId)
    {
        var signal = frame.View.Signals.FirstOrDefault(s => s.SignalId == signalId);
        if (signal is null || !DateTimeOffset.TryParse(signal.DecisionAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateTimeOffset decision) || frame.CapturedAt is not { } cut || decision > cut) return;
        double from = decision.UtcDateTime.ToOADate();
        double to = cut.UtcDateTime.ToOADate();
        Level(from, to, signal.ReferencePrice.Price, "Entry · modeled reference", Blue);
        SignalExitScenarioData[] scenarios = frame.View.ExitScenarios.Where(e => e.Data.SignalId == signalId).Select(static e => e.Data).ToArray();
        decimal? initialStop = scenarios.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
        Level(from, to, initialStop, "Initial protective SL", Red);
        Level(from, to, signal.PriceLevels.TakeProfit1, "TP1 · modeled", Green);
        Level(from, to, signal.PriceLevels.TakeProfit2, "TP2 · modeled", Green);
        foreach (SignalExitScenarioData scenario in scenarios)
        {
            Level(from, to, scenario.Target, $"{scenario.PolicyKey} target", Green.WithAlpha(.7));
            if (scenario.CurrentStop != initialStop)
                Level(scenario.UpdatedAt.Value.UtcDateTime.ToOADate(), to, scenario.CurrentStop, scenario.PolicyKey + " stop", Red.WithAlpha(.7));
        }
    }

    private void Level(double start, double end, decimal? price, string label, Color color)
    {
        if (price is not { } value || start > end) return;
        var line = Plots[0].Add.Line(start, (double)value, end, (double)value);
        line.Color = color;
        line.LinePattern = LinePattern.Dashed;
        line.LineWidth = 1.5f;
        line.LegendText = label;
    }

    private void AddEvents(DesktopFrame frame, string? signalId)
    {
        if (frame.CapturedAt is not { } cut) return;
        foreach (var signal in frame.View.Signals.Where(s => signalId is null || s.SignalId == signalId))
        {
            if (!DateTimeOffset.TryParse(signal.DecisionAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out DateTimeOffset at) || at > cut) continue;
            var entry = Plots[0].Add.Marker(at.UtcDateTime.ToOADate(), (double)signal.ReferencePrice.Price);
            entry.MarkerShape = MarkerShape.FilledCircle;
            entry.MarkerSize = 8;
            entry.Color = Blue;
        }
        foreach (SignalScenarioEvent e in frame.Snapshot.ScenarioEvents.Where(e => e.Kind == SignalScenarioEventKind.ExitScenarioCompleted
            && e.ExitScenario is not null && (signalId is null || e.SignalId == signalId) && e.AvailabilityTime.Value <= cut))
        {
            // Outcomes are price bounds, not fills. Place the event on its saved source candle, never invent an exit price.
            DesktopCandle? source = frame.Candles.FirstOrDefault(c => c.EventId == e.ExitScenario!.SourceEventId);
            if (source is null) continue;
            var marker = Plots[0].Add.Marker(e.AvailabilityTime.Value.UtcDateTime.ToOADate(), (double)source.Close);
            marker.MarkerShape = MarkerShape.OpenDiamond;
            marker.MarkerSize = 9;
            marker.Color = Amber;
        }
    }

    private void AddIndicatorPanels(DesktopFrame frame)
    {
        var bars = frame.Candles.Select((c, i) => new ScottPlot.Bar
        {
            Position = _times[i],
            Value = (double)c.Volume,
            Size = frame.Selection.Interval.TotalDays * .8,
            FillColor = c.Close >= c.Open ? Green.WithAlpha(.6) : Red.WithAlpha(.6),
            LineWidth = 0
        }).ToList();
        Plots[1].Add.Bars(bars);
        AddSeries(Plots[2], frame, p => p.ExitFeatures?.Obv, "OBV OHLC4", Blue);
        AddSeries(Plots[2], frame, p => p.ExitFeatures?.ObvHma22, "HMA22 [11/22/4]", Amber);
        AddSeries(Plots[3], frame, p => p.ExitFeatures?.PlusDi60, "DI+ 60", Green);
        AddSeries(Plots[3], frame, p => p.ExitFeatures?.MinusDi60, "DI− 60", Red);
        AddSeries(Plots[4], frame, p => p.Features?.Atr8, "ATR8", Blue);
        AddSeries(Plots[4], frame, p => p.Features?.Mtr8, "MTR8", Amber);
        Scatter? ratio = AddSeries(Plots[4], frame, p => p.Features?.AtrMtr, "ATR/MTR · right axis", Green.WithAlpha(.75));
        if (ratio is not null) ratio.Axes.YAxis = Plots[4].Axes.Right;
        string[] titles = ["PRICE · closed Core history + LIVE visualization", "VOLUME · base asset", "OBV / HMA22 · closed alternative-exit evidence", "DI60 + / − · closed alternative-exit evidence", "ATR8 / MTR8 · closed diagnostic; ratio: right axis"];
        for (int i = 0; i < Plots.Length; i++)
        {
            Plots[i].Title(titles[i]);
            Plots[i].Axes.Title.Label.FontSize = 10;
            Plots[i].Axes.Title.Label.ForeColor = Text;
        }
    }

    private Scatter? AddSeries(Plot plot, DesktopFrame frame, Func<SavedOverlayPoint, decimal?> value,
        string label, Color color, bool dashed = false)
    {
        double[] values = frame.Overlays.Select(p => value(p) is { } v ? (double)v : double.NaN).ToArray();
        int knownCount = values.Count(double.IsFinite);
        if (knownCount == 0) return null;
        Scatter line = plot.Add.Scatter(_times, values);
        line.MarkerSize = knownCount == 1 ? 3 : 0;
        line.LineWidth = 1.2f;
        line.Color = color;
        line.LegendText = label;
        if (dashed) line.LinePattern = LinePattern.Dashed;
        return line;
    }

    public string? MoveCrosshair(Pixel pixel)
    {
        Plot? active = Multiplot.GetPlotAtPixel(pixel);
        if (active is null || _times.Length == 0 && _liveCandles.Length == 0) return null;
        Coordinates coordinate = active.GetCoordinates(pixel);
        for (int i = 0; i < Plots.Length; i++)
        {
            _crosshairs[i].IsVisible = true;
            _crosshairs[i].X = coordinate.X;
            _crosshairs[i].Y = coordinate.Y;
            _crosshairs[i].HorizontalLine.IsVisible = ReferenceEquals(active, Plots[i]);
        }
        if (LiveReadout(coordinate.X) is { } liveText) return liveText;
        if (_frame is null || _times.Length == 0) return null;
        int index = Array.BinarySearch(_times, coordinate.X);
        if (index < 0) index = Math.Clamp(~index, 0, _times.Length - 1);
        if (index > 0 && Math.Abs(_times[index - 1] - coordinate.X) < Math.Abs(_times[index] - coordinate.X)) index--;
        DesktopCandle c = _frame.Candles[index];
        return $"{DisplayText.Utc(c.ClosedAt)} UTC  O {DisplayText.Number(c.Open)}  H {DisplayText.Number(c.High)}  L {DisplayText.Number(c.Low)}  C {DisplayText.Number(c.Close)}  V {DisplayText.Number(c.Volume)}";
    }

    public void HideCrosshair() { foreach (Crosshair cross in _crosshairs) cross.IsVisible = false; }

    private static void Style(Plot plot, bool last)
    {
        plot.FigureBackground.Color = Background;
        plot.DataBackground.Color = Background;
        plot.Axes.DateTimeTicksBottom();
        plot.Axes.Color(Text);
        plot.Axes.FrameWidth(0);
        plot.Grid.MajorLineColor = Color.FromHex("#25303B");
        plot.Axes.Bottom.TickLabelStyle.FontSize = 10;
        plot.Axes.Left.TickLabelStyle.FontSize = 10;
        plot.Axes.Right.TickLabelStyle.FontSize = 10;
        plot.Axes.Bottom.TickLabelStyle.IsVisible = last;
        plot.Legend.BackgroundColor = Colors.Transparent;
        plot.Legend.FontColor = Text;
        plot.Legend.OutlineColor = Background;
        plot.Legend.ShadowColor = Colors.Transparent;
        plot.Legend.FontSize = 9;
        plot.Legend.Orientation = Orientation.Horizontal;
        plot.Legend.Alignment = Alignment.UpperLeft;
        plot.Legend.Padding = new PixelPadding(3, 3);
        plot.Legend.Margin = new PixelPadding(2, 2);
        plot.Layout.Fixed(new PixelPadding(72, 60, last ? 28 : 4, 17));
    }

    public void Dispose() { foreach (Plot plot in Plots) plot.Dispose(); GC.SuppressFinalize(this); }
}
