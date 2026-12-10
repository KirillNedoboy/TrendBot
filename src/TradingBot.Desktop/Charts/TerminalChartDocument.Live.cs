using ScottPlot;
using ScottPlot.Plottables;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Charts;

public sealed partial class TerminalChartDocument
{
    private readonly List<IPlottable> _livePlottables = [];
    private LiveCandle[] _liveCandles = [];
    private LiveMarketView? _liveView;
    private bool _lastLiveFollow;
    public int LiveCandleCount => _liveCandles.Length;
    public decimal? LastLivePrice { get; private set; }

    public void UpdateLive(LiveMarketView? live, bool followLatest)
    {
        if (_frame is not null && live is not null
            && (_frame.Selection.Symbol != live.Symbol || _frame.Selection.Timeframe != live.Timeframe)) live = null;
        if (ReferenceEquals(_liveView, live) && _lastLiveFollow == followLatest) return;
        bool changedStream = _liveView?.Symbol != live?.Symbol || _liveView?.Timeframe != live?.Timeframe;
        foreach (IPlottable item in _livePlottables) { Plots[0].Remove(item); Plots[1].Remove(item); }
        _livePlottables.Clear();
        _liveView = live;
        _lastLiveFollow = followLatest;
        LastLivePrice = live?.Price;
        _liveCandles = live?.Candles.Where(c => _frame?.LastClosedAt is not { } closed || c.OpenAt >= closed).ToArray() ?? [];
        if (live is null || _liveCandles.Length == 0) return;
        Color color = live.IsFresh ? Amber : Text;
        OHLC[] prices = _liveCandles.Select(c => new OHLC((double)c.Open, (double)c.High, (double)c.Low,
            (double)c.Close, c.ClosedAt.UtcDateTime, live.Interval)).ToArray();
        CandlestickPlot candles = Plots[0].Add.Candlestick(prices);
        candles.RisingColor = color;
        candles.FallingColor = color;
        _livePlottables.Add(candles);
        var volumes = _liveCandles.Select(c => new ScottPlot.Bar
        {
            Position = c.ClosedAt.UtcDateTime.ToOADate(),
            Value = (double)c.Volume,
            Size = live.Interval.TotalDays * .8,
            FillColor = color.WithAlpha(.55),
            LineWidth = 0
        }).ToList();
        _livePlottables.Add(Plots[1].Add.Bars(volumes));
        if (followLatest || changedStream && _times.Length == 0)
        {
            Plots[0].Axes.AutoScale();
            Plots[1].Axes.AutoScale();
            double left = _times.Length == 0 ? _liveCandles[0].ClosedAt.UtcDateTime.ToOADate() - live.Interval.TotalDays * 2 : _times[0] - live.Interval.TotalDays;
            double right = _liveCandles[^1].ClosedAt.UtcDateTime.ToOADate() + live.Interval.TotalDays * 2;
            foreach (Plot plot in Plots) plot.Axes.SetLimitsX(left, right);
        }
        if (live.Price is { } price)
        {
            AxisLimits limits = Plots[0].Axes.GetLimits();
            var guide = Plots[0].Add.Line(limits.Left, (double)price, limits.Right, (double)price);
            guide.Color = color.WithAlpha(.7); guide.LinePattern = LinePattern.Dotted;
            _livePlottables.Add(guide);
        }
        if (_crosshairs.Length == 0) CreateCrosshairs(_liveCandles[^1].ClosedAt.UtcDateTime.ToOADate());
        Plots[0].Title($"PRICE · closed Core history + LIVE {(live.Candles[^1].IsClosed ? "awaiting snapshot" : "forming")} · not signal input");
        Plots[0].Axes.Title.Label.FontSize = 10;
        Plots[0].Axes.Title.Label.ForeColor = Text;
    }

    private void CreateCrosshairs(double anchor) => _crosshairs = Plots.Select(plot =>
    {
        Crosshair crosshair = plot.Add.Crosshair(anchor, 0);
        crosshair.LineColor = Text.WithAlpha(.55);
        crosshair.LineWidth = 1;
        crosshair.LinePattern = LinePattern.Dotted;
        crosshair.IsVisible = false;
        return crosshair;
    }).ToArray();

    private string? LiveReadout(double x)
    {
        if (_liveCandles.Length == 0 || _times.Length != 0
            && x < (_times[^1] + _liveCandles[0].ClosedAt.UtcDateTime.ToOADate()) / 2) return null;
        LiveCandle candle = _liveCandles.MinBy(c => Math.Abs(c.ClosedAt.UtcDateTime.ToOADate() - x))!;
        return $"LIVE {(candle.IsClosed ? "ожидает snapshot" : "формируется")} {DisplayText.Utc(candle.OpenAt)} → {DisplayText.Utc(candle.ClosedAt)} UTC  O {DisplayText.Number(candle.Open)}  H {DisplayText.Number(candle.High)}  L {DisplayText.Number(candle.Low)}  C {DisplayText.Number(candle.Close)}  V {DisplayText.Number(candle.Volume)}";
    }
}
