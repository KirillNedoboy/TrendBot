using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Exchange.Binance.History;

namespace TradingBot.Desktop;

public sealed partial class HistoryView : UserControl, IDisposable
{
    private readonly FinancialChartSurface web = new();
    private readonly HistoryChartControl legacy = new();
    private readonly TabStrip comparison;
    private readonly ComboBox ranges, speeds;
    private readonly TextBox seek;
    private readonly CheckBox observed, log;
    private HistoryWorkspaceViewModel Model => (HistoryWorkspaceViewModel)DataContext!;
    private PublicSignalProfileConfiguration? profile;
    private SignalResearchStrategyPolicy? research;
    private CancellationTokenSource? live;
    private bool started, active, disposed, pageReady, reloadOnActivate, nativeAction;
    private bool liveRequested, resumeLive, resumeAfterSelection;
    private int bridgeDepth;
    private long revision, liveGeneration;
    private long fitRevision;

    private readonly Dictionary<DateTimeOffset, TradingBot.Infrastructure.History.HistoryReadBar> displayClosed = [];
    public HistoryView()
    {
        AvaloniaXamlLoader.Load(this);
        ranges = this.FindControl<ComboBox>("RangePicker")!;
        speeds = this.FindControl<ComboBox>("SpeedPicker")!;
        seek = this.FindControl<TextBox>("SeekTime")!;
        observed = this.FindControl<CheckBox>("ObservedMode")!;
        log = this.FindControl<CheckBox>("LogScale")!;
        comparison = this.FindControl<TabStrip>("ChartTabs")!;
        this.FindControl<ContentControl>("LegacyHistoryHost")!.Content = legacy;
        legacy.CursorChanged += text => this.FindControl<TextBlock>("CursorText")!.Text = text;
        legacy.OlderRequested += async () => await RunAsync(() => Model.OlderAsync());
        comparison.SelectionChanged += async (_, args) =>
        {
            if (!ReferenceEquals(args.Source, comparison) || !started) return;
            if (pageReady) await web.ScriptAsync("setHistoryActive", comparison.SelectedIndex == 0);
            this.FindControl<ContentControl>("WebChartHost")!.IsVisible = comparison.SelectedIndex == 0;
            this.FindControl<ContentControl>("LegacyHistoryHost")!.IsVisible = comparison.SelectedIndex == 1;
            Dispatcher.UIThread.Post(() => Redraw(true), DispatcherPriority.Loaded);
        };
        ranges.ItemsSource = new[] { "1M", "3M", "6M", "1Y", "3Y", "5Y", "All" }; ranges.SelectedIndex = 0;
        speeds.ItemsSource = new[] { "1× · 1с", "2× · 0.5с", "5× · 0.2с" }; speeds.SelectedIndex = 0;
        observed.IsCheckedChanged += async (_, _) =>
        {
            if (started && active) await RunAsync(() => Model.SelectAsync(Model.Series.Instrument, Model.Series.Product,
                Model.RequestedInterval, observed.IsChecked == true ? HistoryAvailabilityMode.Observed : HistoryAvailabilityMode.Modeled));
        };
        log.IsCheckedChanged += async (_, _) =>
        {
            if (pageReady) await ScriptAsync("setHistoryLog", log.IsChecked == true);
            if (started && comparison.SelectedIndex == 1) ShowLegacy(true);
        };
        web.MessageReceived += MessageAsync;
        this.FindControl<ContentControl>("WebChartHost")!.Content = web;
    }

    public event Action<string>? IntervalChanged;
    public event EventHandler<RoutedEventArgs>? OpenCatalogRequested;
    public string ActiveInterval => started && DataContext is HistoryWorkspaceViewModel m ? m.Series.Interval.Code : "1h";

    public async Task ActivateAsync(string? interval = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this); active = true;
        if (!started)
        {
            profile = SavedStateReader.LoadProfile(Program.Options.RepositoryRoot, new("BTCUSDT", "1h", DesktopScope.Experiment));
            research = SavedStateReader.LoadResearchPolicy(Program.Options.RepositoryRoot, DesktopScope.Experiment);
            seek.Text = Model.CutUtc.AddDays(-7).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            Model.ChartChanged += Redraw;
            await Model.SelectAsync(Model.Series.Instrument, Model.Series.Product, interval ?? "1h", HistoryAvailabilityMode.Modeled);
            started = true; web.Start();
            IntervalChanged?.Invoke(Model.Series.Interval.Code);
        }
        else if (interval is not null && !string.Equals(Model.Series.Interval.Code, interval, StringComparison.Ordinal))
        {
            reloadOnActivate = false;
            await RunAsync(() => Model.SelectAsync(Model.Series.Instrument, Model.Series.Product, interval, Model.AvailabilityMode));
            IntervalChanged?.Invoke(Model.Series.Interval.Code);
        }
        else if (reloadOnActivate && !resumeLive)
        {
            reloadOnActivate = false;
            await RunAsync(() => Model.ReloadAsync());
        }
        if (pageReady) await web.ScriptAsync("setHistoryActive", comparison.SelectedIndex == 0);
        if (resumeLive) { resumeLive = false; reloadOnActivate = false; _ = StartLiveAsync(); }
    }

    public async Task SelectIntervalAsync(string interval)
    {
        if (!started) { await ActivateAsync(interval); return; }
        if (string.Equals(Model.Series.Interval.Code, interval, StringComparison.Ordinal)) return;
        await RunAsync(() => Model.SelectAsync(Model.Series.Instrument, Model.Series.Product, interval, Model.AvailabilityMode));
        IntervalChanged?.Invoke(Model.Series.Interval.Code);
    }

    private void OpenCatalog(object? sender, RoutedEventArgs args) => OpenCatalogRequested?.Invoke(this, args);

    public void Deactivate()
    {
        bool hadLive = liveRequested || live is not null;
        resumeLive = hadLive;
        active = false; StopLive();
        if (pageReady) _ = web.ScriptAsync("setHistoryActive", false);
        if (DataContext is not HistoryWorkspaceViewModel current) return;
        reloadOnActivate = current.Busy && current.Bars.Length == 0;
        reloadOnActivate |= hadLive;
        current.Suspend();
    }

    private object Snapshot()
    {
        var series = Model.Series;
        var native = Model.SelectedLibrary.Series.Single(s => s.Series.Product == series.Product
            && s.Series.Interval.Code == (series.Interval.Code == "1d" ? "1d" : "1h"));
        string coreLabel = series.Interval.Code == "1h"
            ? "Core · визуальная реконструкция / прогрев окна · не исходный journal"
            : series.Interval.Code == "4h" ? "Core · frozen HTF 4h · Bober несовместим; без изменения формул"
            : "Bober: несовместимый TF Core · объём доступен; формулы не масштабируются";
        this.FindControl<TextBlock>("CoreStatus")!.Text = coreLabel;
        this.FindControl<TextBlock>("CursorText")!.Text =
            $"{series.Instrument} · {series.Product} · {series.Interval.Code} · cut {Model.CutUtc:yyyy-MM-dd HH:mm} UTC · наведите курсор";
        HistoryChartData projection = HistoryChartProjection.Project(Model.Bars, series, Model.CutUtc, profile, research);
        return new
        {
            revision = ++revision,
            fitRevision,
            loading = Model.Busy,
            instrument = series.Instrument,
            product = series.Product.ToString(),
            interval = series.Interval.Code,
            pricePrecision = HistoryChartProjection.PricePrecision(Model.Bars.TakeLast(256)),
            cut = Model.CutUtc.ToUnixTimeMilliseconds(),
            replay = Model.ReplayState.ToString(),
            more = Model.VisibleRange is { } range && range.StartUtc > series.Interval.Floor(native.FirstAvailableOpenUtc),
            coreLabel,
            bars = projection.Bars,
            overlays = projection.Overlays,
            gaps = Model.Gaps.Select(g => new
            {
                start = g.Range.StartUtc.ToUnixTimeMilliseconds(),
                end = g.Range.EndExclusiveUtc.ToUnixTimeMilliseconds(),
                label = $"{g.Range.StartUtc:yyyy-MM-dd HH:mm} — {g.Range.EndExclusiveUtc:yyyy-MM-dd HH:mm} UTC"
            }).ToArray()
        };
    }

    private async Task MessageAsync(string body)
    {
        if (disposed || body.Length > 16384) return;
        int? id = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement message = document.RootElement;
            string kind = message.GetProperty("kind").GetString()!;
            if (message.TryGetProperty("id", out JsonElement identity)) id = identity.GetInt32();
            if (kind == "ready")
            {
                pageReady = true;
                var symbols = Model.SelectedLibrary.Series.Where(s => s.Series.Interval.Code == "1h").Select(s => new
                {
                    ticker = s.Series.Instrument + " · " + s.Series.Product,
                    shortName = s.Series.Instrument + (s.Series.Product == HistoryMarketProduct.Spot ? " · Spot" : " · USD-M"),
                    instrument = s.Series.Instrument,
                    product = s.Series.Product.ToString(),
                    name = s.Series.Product == HistoryMarketProduct.Spot ? "Bitcoin / USDT · Spot" : "Bitcoin / USDT · USD-M Perpetual",
                    exchange = "BINANCE",
                    market = s.Series.Product.ToString(),
                    priceCurrency = "USDT",
                    pricePrecision = 2,
                    volumePrecision = 3
                }).ToArray();
                await ScriptAsync("startHistory", new { symbols, catalog = FinancialIndicatorCatalog.All, snapshot = Snapshot() });
            }
            else if (kind is "select" or "older")
            {
                if (!active) throw new InvalidOperationException("History workspace is suspended.");
                bridgeDepth++;
                bool restartLive = kind == "select" && liveRequested;
                try
                {
                    if (kind == "select")
                    {
                        StopLive();
                        string instrument = message.GetProperty("instrument").GetString()!;
                        HistoryMarketProduct product = message.GetProperty("product").GetString() switch
                        {
                            "Spot" => HistoryMarketProduct.Spot,
                            "UsdMPerpetual" => HistoryMarketProduct.UsdMPerpetual,
                            _ => throw new ArgumentException("Unsupported History product.")
                        };
                        await Model.SelectAsync(instrument, product, message.GetProperty("interval").GetString()!, Model.AvailabilityMode);
                        IntervalChanged?.Invoke(Model.Series.Interval.Code);
                    }
                    else await Model.OlderAsync();
                    await ScriptAsync("historyReply", new { id, data = Snapshot() });
                    resumeAfterSelection = restartLive;
                }
                finally { bridgeDepth--; }
            }
            else if (kind == "subscribed" && resumeAfterSelection && active
                && message.GetProperty("product").GetString() == Model.Series.Product.ToString()
                && message.GetProperty("interval").GetString() == Model.Series.Interval.Code)
            {
                resumeAfterSelection = false; _ = StartLiveAsync();
            }
            else if (kind == "cursor" && active && message.GetProperty("product").GetString() == Model.Series.Product.ToString()
                && message.GetProperty("interval").GetString() == Model.Series.Interval.Code
                && message.GetProperty("cut").GetInt64() == Model.CutUtc.ToUnixTimeMilliseconds()
                && (message.GetProperty("timestamp").GetInt64() < Model.CutUtc.ToUnixTimeMilliseconds()
                    || live is not null && Model.ReplayState == HistoryReplayState.Off))
                this.FindControl<TextBlock>("CursorText")!.Text = message.GetProperty("text").GetString();
            else if (kind == "metrics")
            {
                this.FindControl<TextBlock>("RendererStatus")!.Text =
                    $"Pro buffer {message.GetProperty("bars").GetInt32()} · pages {message.GetProperty("pages").GetInt32()} · live {message.GetProperty("liveUpdates").GetInt32()} · future {message.GetProperty("futureRows").GetInt32()} · drawings {message.GetProperty("drawings").GetInt32()}";
            }
            else if (kind == "error") this.FindControl<TextBlock>("RendererStatus")!.Text = message.GetProperty("message").GetString();
        }
        catch (Exception error) when (IsReadError(error))
        {
            Model.ReportError(error);
            if (id is not null && pageReady) await ScriptAsync("historyReply", new { id, error = error.GetType().Name });
        }
    }
    private Task<string?> ScriptAsync(string function, object value) => web.ScriptAsync(function, value);
    private async void Redraw(bool reset)
    {
        if (!disposed && active && comparison.SelectedIndex == 1) { ShowLegacy(reset); return; }
        if (!pageReady || disposed || !active || bridgeDepth != 0 && !nativeAction) return;
        try { await ScriptAsync("showHistory", Snapshot()); }
        catch (Exception error) when (IsReadError(error)) { Model.ReportError(error); }
    }
    private void ShowLegacy(bool reset) => legacy.Show(Model.Bars, Model.Series, Model.CutUtc, log.IsChecked == true,
        reset, Model.Gaps, Model.VisibleRange);


    private async Task RunAsync(Func<Task> action)
    {
        StopLive(); nativeAction = true;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsReadError(error)) { Model.ReportError(error); }
        finally { nativeAction = false; }
    }
    private static bool IsReadError(Exception error) => error is IOException or InvalidDataException or InvalidOperationException
        or ArgumentException or FormatException or TimeoutException or UnauthorizedAccessException or JsonException
        or Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception;

    private async void ApplyRange(object? sender, RoutedEventArgs args) => await FitRangeAsync((string)ranges.SelectedItem!);
    private async void AllHistory(object? sender, RoutedEventArgs args) => await FitRangeAsync("All");
    private async Task FitRangeAsync(string range)
    {
        fitRevision++;
        await RunAsync(() => Model.RangeAsync(range));
        IntervalChanged?.Invoke(Model.Series.Interval.Code);
    }
    private async void Latest(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.LatestAsync());
    private async void First(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.FirstAsync());
    private async void Older(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.OlderAsync());
    private async void Newer(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.NewerAsync());
    private async void Navigate(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.NavigateAsync(DateTimeOffset.ParseExact(
        seek.Text ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)));
    private async void Seek(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.SeekAsync(DateTimeOffset.ParseExact(
        seek.Text ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)));
    private async void Rewind(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.StepAsync(backwards: true));
    private async void Step(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.StepAsync());
    private async void Play(object? sender, RoutedEventArgs args) => await RunAsync(() => Model.PlayAsync(TimeSpan.FromMilliseconds(
        speeds.SelectedIndex switch { 1 => 500, 2 => 200, _ => 1000 })));
    private void Pause(object? sender, RoutedEventArgs args) { Model.Pause(); Redraw(false); }

    private async void Live(object? sender, RoutedEventArgs args) => await StartLiveAsync();

    private async Task StartLiveAsync()
    {
        Task latest = RunAsync(() => Model.LatestAsync());
        long own = liveGeneration; liveRequested = true;
        await latest;
        if (disposed || !active || own != liveGeneration) return;
        CancellationTokenSource owned = new(); live = owned;
        var series = Model.Series;
        var native = Model.SelectedLibrary.Series.Single(s => s.Series.Product == series.Product
            && s.Series.Interval.Code == (series.Interval.Code == "1d" ? "1d" : "1h"));
        DateTimeOffset pinnedThrough = series.Interval.Floor(native.ClosedThroughUtc);
        displayClosed.Clear();
        foreach (var bar in Model.Bars) displayClosed[bar.OpenUtc] = bar;
        HistoryAccessPolicy displayPolicy = new(Model.SelectedLibrary.Grants.Append(new(series,
            new(pinnedThrough, DateTimeOffset.MaxValue))), Model.SelectedLibrary.Exclusions);
        using BinanceHistoryPublicSource source = new(displayPolicy,
            new(256, 1024 * 1024, 16384, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)));
        try
        {
            await new HistoryChartLiveSession(source).RunAsync(series, pinnedThrough,
                async update => await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (disposed || !active || own != liveGeneration) return;
                    this.FindControl<TextBlock>("LiveBadge")!.Text = $"Live: подключён · {update.ReceivedAt:HH:mm:ss} UTC";
                    this.FindControl<TextBlock>("LiveStatus")!.Text = $"Live: подключён · {series.Product} {series.Interval.Code}\nБиржа {update.ExchangeAt:HH:mm:ss.fff} UTC\nПолучение {update.ReceivedAt:HH:mm:ss.fff} UTC\nLive — нативная свеча Binance; архив старших TF — строгая агрегация. Store и Signal Engine не изменяются.";
                    await ScriptAsync("showHistoryLive", new
                    {
                        product = series.Product.ToString(),
                        interval = series.Interval.Code,
                        through = update.IsClosed ? (long?)update.EndExclusiveUtc.ToUnixTimeMilliseconds() : null,
                        bar = update.IsClosed ? ClosedDisplay(update) : HistoryChartProjection.Preview(update)
                    });
                }), state => Dispatcher.UIThread.Post(() =>
                {
                    if (!disposed && own == liveGeneration)
                    {
                        string label = state.StartsWith("Blocked", StringComparison.Ordinal) ? "источник заблокирован"
                            : state.StartsWith("Reconnecting", StringComparison.Ordinal) ? "переподключение"
                            : state.StartsWith("History gap", StringComparison.Ordinal) ? "пробел восстановления"
                            : state == "Connected" ? "подключён" : state == "Stopped" ? "остановлен" : "подключение";
                        this.FindControl<TextBlock>("LiveBadge")!.Text = "Live: " + label;
                        this.FindControl<TextBlock>("LiveStatus")!.Text = $"Live: {label} · {state} · только отображение";
                    }
                }), owned.Token, async (page, range, contiguousThrough) => await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (disposed || !active || own != liveGeneration) return;
                    foreach (HistoryDisplayBar bar in page.Bars) AddClosed(bar);
                    var input = displayClosed.Values.OrderBy(b => b.OpenUtc).ToArray();
                    var recoveredBars = page.Bars.ToDictionary(r => r.OpenUtc.ToUnixTimeMilliseconds());
                    var recovered = HistoryChartProjection.Create(input, series, page.RetrievedAt, profile, research)
                        .Where(b => recoveredBars.ContainsKey(b.Timestamp))
                        .Select(b => b with { Preview = true, Exact = HistoryChartProjection.DisplayExact(recoveredBars[b.Timestamp]) }).ToArray();
                    var missing = new List<object>();
                    var known = page.Bars.Select(b => b.OpenUtc).ToHashSet();
                    var missingOpens = new HashSet<DateTimeOffset>();
                    for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = series.Interval.EndExclusive(open))
                        if (!known.Contains(open)) missingOpens.Add(open);
                    foreach (HistoryRestIssue issue in page.Issues)
                        if (issue.OpenUtc >= range.StartUtc && issue.OpenUtc < range.EndExclusiveUtc) missingOpens.Add(issue.OpenUtc);
                    foreach (DateTimeOffset open in missingOpens.Order())
                        missing.Add(new
                        {
                            start = open.ToUnixTimeMilliseconds(),
                            end = series.Interval.EndExclusive(open).ToUnixTimeMilliseconds(),
                            label = "Пробел публичного восстановления; не интерполирован"
                        });
                    await ScriptAsync("showHistoryRecovered", new
                    {
                        product = series.Product.ToString(),
                        interval = series.Interval.Code,
                        bars = recovered,
                        start = range.StartUtc.ToUnixTimeMilliseconds(),
                        end = range.EndExclusiveUtc.ToUnixTimeMilliseconds(),
                        through = contiguousThrough.ToUnixTimeMilliseconds(),
                        gaps = missing
                    });
                }));
        }
        catch (Exception error) when (IsReadError(error))
        {
            this.FindControl<TextBlock>("LiveBadge")!.Text = "Live: ошибка";
            this.FindControl<TextBlock>("LiveStatus")!.Text = "Live: " + error.GetType().Name;
        }
        finally { if (ReferenceEquals(live, owned)) { live = null; liveRequested = false; } owned.Dispose(); }
    }
    private void StopLive()
    {
        liveGeneration++; liveRequested = false; resumeAfterSelection = false; live?.Cancel(); live = null;
        if (!disposed)
        {
            this.FindControl<TextBlock>("LiveBadge")!.Text = "Live: выключен";
            this.FindControl<TextBlock>("LiveStatus")!.Text = "Live: выключен · Store не изменяется";
        }
    }
    private void AddClosed(HistoryDisplayBar bar)
    {
        // Numerical display input only: this payload hash is not a canonical catalog revision.
        displayClosed[bar.OpenUtc] = new(bar.OpenUtc, bar.EndExclusiveUtc, bar.Values, bar.ReceivedAt, bar.PayloadHash, null);
        while (displayClosed.Count > 1024) displayClosed.Remove(displayClosed.Keys.Min());
    }

    private HistoryChartBar ClosedDisplay(HistoryDisplayBar observedBar)
    {
        AddClosed(observedBar);
        var input = displayClosed.Values.OrderBy(b => b.OpenUtc).ToArray();
        HistoryChartBar bar = HistoryChartProjection.Create(input, observedBar.Series, observedBar.ReceivedAt, profile, research)[^1];
        return bar with { Preview = true, Exact = HistoryChartProjection.DisplayExact(observedBar) };
    }

    public Task FlushAsync() => web.FlushAsync();
    public void Dispose()
    {
        if (disposed) return;
        Deactivate(); disposed = true;
        if (DataContext is HistoryWorkspaceViewModel current) { current.ChartChanged -= Redraw; current.Dispose(); }
        if ((object)web is IDisposable resource) resource.Dispose();
        legacy.Dispose();
        GC.SuppressFinalize(this);
    }
}
