using System.ComponentModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;

namespace TradingBot.Desktop;

/// <summary>Read-only journal adapter. Signal lifecycle and live transport stay in their existing owners.</summary>
public sealed class SignalChartView : UserControl, IDisposable
{
    private readonly FinancialChartSurface surface = new();
    private TerminalViewModel? model;
    private bool ready, disposed, queued, sending, active = true;
    private long revision;
    private int bridge;
    private DesktopFrame? rendered;
    private int renderedRevision = -1;
    private int renderedFit = -1;
    private LiveMarketView? renderedLive;

    public SignalChartView()
    {
        Content = surface;
        surface.MessageReceived += Receive;
        Loaded += (_, _) => { Bind(); surface.Start(); };
        DataContextChanged += (_, _) => Bind();
    }

    private void Bind()
    {
        if (ReferenceEquals(model, DataContext)) return;
        if (model is not null) model.PropertyChanged -= Changed;
        model = DataContext as TerminalViewModel;
        if (model is not null) model.PropertyChanged += Changed;
        Queue();
    }
    private void Changed(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(TerminalViewModel.LiveView) && model?.LiveView is { } live
            && renderedLive is { } previous && live.Symbol == previous.Symbol && live.Timeframe == previous.Timeframe
            && live.CandleRevision == previous.CandleRevision) return;
        if (args.PropertyName is nameof(TerminalViewModel.ChartRevision) or nameof(TerminalViewModel.ChartFrame)
            or nameof(TerminalViewModel.LiveView) or nameof(TerminalViewModel.FitRevision)) Queue();
    }
    private void Queue()
    {
        if (!ready || disposed || !active || bridge != 0) return;
        if (sending) { queued = true; return; }
        if (queued) return;
        queued = true;
        Dispatcher.UIThread.Post(async () =>
        {
            queued = false;
            if (disposed || model is null) return;
            sending = true;
            try
            {
                if (!ReferenceEquals(rendered, model.ChartFrame) || renderedRevision != model.ChartRevision)
                {
                    rendered = model.ChartFrame; renderedRevision = model.ChartRevision; renderedLive = null;
                    await surface.ScriptAsync("showHistory", Snapshot());
                }
                if (!ReferenceEquals(renderedLive, model.LiveView))
                {
                    LiveMarketView nextLive = model.LiveView;
                    if (renderedLive is null || renderedLive.Symbol != nextLive.Symbol || renderedLive.Timeframe != nextLive.Timeframe
                        || renderedLive.CandleRevision != nextLive.CandleRevision)
                        foreach (LiveCandle candle in nextLive.Candles.Where(c => rendered?.LastClosedAt is not { } end || c.OpenAt >= end))
                            await surface.ScriptAsync("showHistoryLive", new
                            {
                                product = "UsdMPerpetual",
                                interval = model.SelectedTimeframe,
                                bar = new HistoryChartBar(candle.OpenAt.ToUnixTimeMilliseconds(), candle.Open, candle.High, candle.Low, candle.Close, candle.Volume,
                                    new Dictionary<string, decimal?>(), $"LIVE · {candle.OpenAt:u} · C {candle.Close} · только отображение / нет Core", true)
                            });
                    renderedLive = nextLive;
                }
                if (renderedFit != model.FitRevision)
                {
                    renderedFit = model.FitRevision;
                    await surface.InvokeScript("window.fitHistory()");
                }
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException)
            { model.CursorText = "Pro недоступен: " + error.GetType().Name; }
            finally { sending = false; if (queued) { queued = false; Queue(); } }
        });
    }

    private object Snapshot()
    {
        DesktopFrame? frame = model?.ChartFrame;
        return new
        {
            revision = ++revision,
            instrument = model?.SelectedSymbol ?? "BTCUSDT",
            product = "UsdMPerpetual",
            pricePrecision = frame is null ? 2 : HistoryChartProjection.PricePrecision(frame.Candles.TakeLast(256)),
            interval = model?.SelectedTimeframe ?? "30m",
            replay = "Off",
            more = frame?.History?.CanLoadOlder == true,
            cut = (frame?.LastClosedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            selectedSignalId = model?.SelectedSignalId,
            selectedSignalTimestamp = model?.SelectedSignal?.DecisionAt?.ToUnixTimeMilliseconds(),
            signalOverlayEnabled = model?.SignalOverlayEnabled ?? true,
            coreLabel = "Сохранённые Core + визуальная история · без новых сигналов",
            bars = frame is null ? [] : FinancialChartProjection.Bars(frame),
            overlays = frame is null ? [] : FinancialChartProjection.Overlays(frame, model?.SelectedSignalId),
            layers = model?.Layers.Where(l => !l.Enabled).Select(l => l.Key).ToArray() ?? [],
            gaps = Array.Empty<object>()
        };
    }

    private async Task Receive(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement message = document.RootElement;
        string? kind = message.GetProperty("kind").GetString();
        if (kind == "ready")
        {
            ready = true;
            await surface.ScriptAsync("startHistory", new
            {
                catalog = FinancialIndicatorCatalog.All,
                periods = new[]
                {
                    new { multiplier = 30, timespan = "minute", text = "30m" },
                    new { multiplier = 1, timespan = "hour", text = "1h" },
                    new { multiplier = 4, timespan = "hour", text = "4h" },
                    new { multiplier = 1, timespan = "day", text = "1d" }
                },
                symbols = (model?.Instruments.Select(i => i.Symbol) ?? ["BTCUSDT"]).Select(symbol => new
                {
                    ticker = symbol + " · USD-M",
                    shortName = symbol + " · USD-M",
                    instrument = symbol,
                    product = "UsdMPerpetual",
                    name = symbol + " · бессрочный USD-M",
                    exchange = "BINANCE",
                    market = "UsdMPerpetual",
                    priceCurrency = "USDT",
                    pricePrecision = 2,
                    volumePrecision = 3
                }).ToArray(),
                snapshot = Snapshot()
            });
            await surface.ScriptAsync("setHistoryActive", active);
            Queue();
        }
        else if (kind == "metrics" && model is not null)
        {
            int sourceBars = message.GetProperty("sourceBars").GetInt32();
            int renderedBars = message.GetProperty("bars").GetInt32();
            int visibleSignalOverlays = message.GetProperty("visibleSignalOverlays").GetInt32();
            int createdSignalOverlayInstances = message.GetProperty("createdSignalOverlayInstances").GetInt32();
            bool overlayEnabled = message.GetProperty("signalOverlayEnabled").GetBoolean();
            model.ChartRendererDiagnostics = $"bars {renderedBars}/{sourceBars} · signal overlay instances {createdSignalOverlayInstances}/{visibleSignalOverlays} · overlay {(overlayEnabled ? "on" : "off")}";
        }
        else if (kind == "signalOverlay" && model is not null)
            model.SignalOverlayEnabled = message.GetProperty("enabled").GetBoolean();
        else if (kind is "select" or "older" && model is not null)
        {
            bridge++;
            try
            {
                if (kind == "select")
                {
                    string symbol = message.GetProperty("instrument").GetString()!;
                    string timeframe = message.GetProperty("interval").GetString()!;
                    if (!model.Instruments.Any(i => i.Symbol == symbol) || !model.Timeframes.Contains(timeframe)) throw new ArgumentException("Unsupported journal stream.");
                    if (model.SelectedSymbol != symbol || model.SelectedTimeframe != timeframe)
                        await model.NavigateChartAsync(symbol, timeframe);
                }
                else await model.ChangeHistoryAsync(-1);
                await surface.ScriptAsync("historyReply", new { id = message.GetProperty("id").GetInt32(), data = Snapshot() });
            }
            finally { bridge--; Queue(); }
        }
        else if (kind == "cursor" && model is not null && message.TryGetProperty("instrument", out var instrument)
            && instrument.GetString() == model.SelectedSymbol && message.GetProperty("interval").GetString() == model.SelectedTimeframe)
            model.CursorText = message.GetProperty("text").GetString()!;
    }

    public Task FlushAsync() => surface.FlushAsync();

    public async Task SetActiveAsync(bool value)
    {
        active = value;
        if (ready && !disposed) await surface.ScriptAsync("setHistoryActive", value);
        if (value) { renderedRevision = -1; Queue(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (model is not null) model.PropertyChanged -= Changed;
        surface.Dispose(); GC.SuppressFinalize(this);
    }
}
