using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using ScottPlot;
using TradingBot.Core;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.ChartProbe;

internal static class Program
{
    internal static readonly JsonSerializerOptions OutputJson = new() { WriteIndented = true };
    public static string Renderer { get; private set; } = "scottplot";
    public static string Repository { get; private set; } = Directory.GetCurrentDirectory();
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length != 0) Renderer = args[0];
        if (args.Length > 1) Repository = Path.GetFullPath(args[1]);
        if (Renderer == "audit") { DesktopAudit.RunAsync(Repository).GetAwaiter().GetResult(); return; }
        if (Renderer is not ("scottplot" or "kline" or "lightweight")) throw new ArgumentException("Unknown chart probe renderer.");
        AppBuilder.Configure<ProbeApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class ProbeApp : Application
{
    public override void Initialize() { Styles.Add(new FluentTheme()); RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark; }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new ProbeWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class ProbeWindow : Window, IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TextBlock _status = new() { Text = "Загрузка настоящей истории из отдельного Desktop cache…", Margin = new(12) };
    private readonly Grid _chart = new();
    private readonly string _output;
    private NativeWebView? _web;
    private Task? _loading;
    private DesktopFrame? _frame;
    private DesktopHistoryService? _history;
    private Task? _paging;
    private bool _disposed;

    public ProbeWindow()
    {
        Title = "TrendBot Chart Probe — " + Program.Renderer;
        Width = 1320; Height = 940;
        _output = Path.Combine(Program.Repository, "artifacts", "desktop-history-acceptance");
        Directory.CreateDirectory(_output);
        Grid grid = new() { RowDefinitions = new("Auto,*"), Background = Brush.Parse("#10161D") };
        grid.Children.Add(_status); Grid.SetRow(_chart, 1); grid.Children.Add(_chart); Content = grid;
        Opened += (_, _) => _loading = LoadAsync();
        Closed += async (_, _) => await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        try
        {
            if (_loading is not null) await _loading;
            if (_paging is not null) await _paging;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            if (_history is not null) await _history.DisposeAsync();
            _stop.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    private async Task LoadAsync()
    {
        try
        {
            using SavedStateReader saved = new(Program.Repository);
            DesktopFrame original = await saved.ReadAsync(new("BTCUSDT", "30m", DesktopScope.Experiment), _stop.Token);
            _history = new(Program.Repository, TimeProvider.System);
            Stopwatch load = Stopwatch.StartNew();
            _frame = await _history.ReadAsync(original, _stop.Token);
            _status.Text = $"{Program.Renderer} · BTCUSDT 30m · {_frame.Candles.Count} реальных закрытых свечей · загрузка/Core {load.ElapsedMilliseconds} ms · аналитический journal не изменяется";
            if (Program.Renderer == "scottplot") { ShowScottPlot(_frame); return; }
            DetailedWebViewAdapterInfo adapter = WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2);
            if (!adapter.IsInstalled)
            {
                _status.Text += " · WebView2 unavailable: " + adapter.UnavailableReason;
                await SaveAsync(new { renderer = Program.Renderer, unavailable = adapter.UnavailableReason, candles = _frame.Candles.Count });
                return;
            }
            _web = new NativeWebView { AdapterPreference = [WebViewAdapterType.WebView2] };
            _web.EnvironmentRequested += (_, args) =>
            {
                args.EnableDevTools = false;
                if (args is WindowsWebView2EnvironmentRequestedEventArgs windows)
                {
                    windows.UserDataFolder = Path.Combine(_output, "webview-profile-" + Program.Renderer);
                    windows.ProfileName = "TrendBotChartProbe";
                    windows.IsInPrivateModeEnabled = true;
                    windows.AllowSingleSignOnUsingOSPrimaryAccount = false;
                }
            };
            _web.WebMessageReceived += async (_, args) =>
            {
                try
                {
                    if (args.Body is not { } body) return;
                    using JsonDocument document = JsonDocument.Parse(body);
                    JsonElement message = document.RootElement.Clone();
                    if (message.GetProperty("kind").GetString() == "ready")
                        await _web.InvokeScript("window.loadSaved(" + JsonSerializer.Serialize(Payload(_frame!)) + ")");
                    else if (message.GetProperty("kind").GetString() == "needOlder")
                    {
                        _paging = LoadOlderAsync(original);
                        await _paging;
                    }
                    else
                    {
                        await SaveAsync(new { renderer = Program.Renderer, candles = _frame!.Candles.Count, message });
                        _status.Text = Program.Renderer + " · " + body;
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    _status.Text = "Chart bridge: " + e.GetType().Name;
                }
            };
            string html = Path.Combine(AppContext.BaseDirectory, "www", "index.html");
            Uri source = new(new Uri(html).AbsoluteUri + "?renderer=" + Program.Renderer);
            _web.NavigationStarted += (_, args) => args.Cancel = args.Request != source;
            _web.NewWindowRequested += (_, args) => args.Handled = true;
            _web.Source = source;
            _chart.Children.Add(_web);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or PlatformNotSupportedException)
        {
            _status.Text = "Probe unavailable: " + e.GetType().Name;
            await SaveAsync(new { renderer = Program.Renderer, error = e.GetType().Name });
        }
    }

    private async Task LoadOlderAsync(DesktopFrame original)
    {
        _frame = await _history!.LoadOlderAsync(original, _stop.Token);
        await _web!.InvokeScript("window.prependSaved(" + JsonSerializer.Serialize(Payload(_frame)) + ")");
    }

    private void ShowScottPlot(DesktopFrame frame)
    {
        HashSet<string> layers = ["donchian", "kemad", "pivot", "levels", "structure", "htf"];
        using TerminalChartDocument document = new();
        Stopwatch compose = Stopwatch.StartNew();
        document.Update(frame, layers, null, true);
        long compositionMs = compose.ElapsedMilliseconds;
        var first = document.Multiplot.Render(1280, 800);
        first.SavePng(Path.Combine(_output, "scottplot-30days.png"));
        Stopwatch render = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            var bitmap = document.Multiplot.Render(1280, 800);
            if ((object)bitmap is IDisposable disposable) disposable.Dispose();
        }
        render.Stop();
        if ((object)first is IDisposable firstDisposable) firstDisposable.Dispose();
        _ = SaveAsync(new { renderer = "scottplot", candles = frame.Candles.Count, compositionMs, warmRasterMeanMs = render.Elapsed.TotalMilliseconds / 20 });
        TerminalChartControl control = new() { Frame = frame, FollowLatest = true };
        _chart.Children.Add(control);
    }

    private async Task SaveAsync(object metrics)
    {
        using Process process = Process.GetCurrentProcess();
        string json = JsonSerializer.Serialize(new
        {
            atUtc = DateTimeOffset.UtcNow,
            pid = Environment.ProcessId,
            hostWorkingSetBytes = process.WorkingSet64,
            metrics
        }, Program.OutputJson);
        await File.WriteAllTextAsync(Path.Combine(_output, "chart-probe-" + Program.Renderer + ".json"), json);
    }

    private static object Payload(DesktopFrame frame) => new
    {
        symbol = frame.Selection.Symbol,
        timeframe = frame.Selection.Timeframe,
        canLoadOlder = frame.History?.CanLoadOlder == true,
        bars = frame.Candles.Select((c, i) =>
        {
            SavedOverlayPoint point = frame.Overlays[i];
            BoberExitResearchPoint? exit = point.ExitFeatures;
            var channel = point.Features?.KemadMtr;
            return new
            {
                timestamp = c.OpenAt.ToUnixTimeMilliseconds(),
                open = c.Open,
                high = c.High,
                low = c.Low,
                close = c.Close,
                volume = c.Volume,
                saved = new
                {
                    volume = c.Volume,
                    obv = exit?.Obv,
                    hma = exit?.ObvHma22,
                    dp = exit?.PlusDi60,
                    dm = exit?.MinusDi60,
                    atr = point.Features?.Atr8,
                    mtr = point.Features?.Mtr8,
                    ratio = point.Features?.AtrMtr,
                    kemad = channel?.Center,
                    ku = channel?.Upper,
                    kl = channel?.Lower,
                    d55u = point.Donchian.FirstOrDefault(d => d.Period == 55)?.Upper,
                    d55l = point.Donchian.FirstOrDefault(d => d.Period == 55)?.Lower,
                    pivot = exit?.OriginalPivotDirection switch
                    {
                        ResearchChannelDirection.Bullish => exit.OriginalPivotLower,
                        ResearchChannelDirection.Bearish => exit.OriginalPivotUpper,
                        _ => null
                    }
                }
            };
        }).ToArray()
    };
}
