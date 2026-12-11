using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly HistoryWorkspacePreferences historyPreferences;
    private TerminalViewModel? viewModel;
    private HistoryView? history;
    private bool historyRestored;
    private bool btcArchiveActive;
    private bool closed;
    private bool savingWindowState, stateSaved;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        historyPreferences = new(Program.Options.RepositoryRoot);
        this.FindControl<TabStrip>("SignalChartTabs")!.SelectionChanged += async (_, args) =>
        {
            if (ReferenceEquals(args.Source, this.FindControl<TabStrip>("SignalChartTabs"))) await UpdateSignalChartAsync();
        };
        Closing += async (_, args) =>
        {
            if (stateSaved) return;
            args.Cancel = true;
            if (savingWindowState) return;
            savingWindowState = true;
            try
            {
                await this.FindControl<SignalChartView>("SignalProChart")!.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
                if (history is not null) await history.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
                stateSaved = true; Close();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.Text.Json.JsonException or TimeoutException)
            {
                if (DataContext is TerminalViewModel model) model.CursorText = "Вид графика не сохранён: " + error.GetType().Name + ". Повторите закрытие.";
            }
            finally { savingWindowState = false; }
        };
        Closed += (_, _) =>
        {
            closed = true;
            if (viewModel is not null) viewModel.PropertyChanged -= ViewModelChanged;
            if (history is not null)
            {
                history.IntervalChanged -= HistoryIntervalChanged;
                history.OpenCatalogRequested -= OpenHistoryCatalog;
                history.Dispose();
            }
            this.FindControl<SignalChartView>("SignalProChart")!.Dispose();
            this.FindControl<TerminalChartControl>("MarketChart")!.Dispose();
        };
    }

    public MainWindow(TerminalViewModel model) : this()
    {
        ArgumentNullException.ThrowIfNull(model);
        viewModel = model;
        DataContext = model;
        model.PropertyChanged += ViewModelChanged;
        this.FindControl<TerminalChartControl>("MarketChart")!.CursorChanged += text => model.CursorText = text;
        this.FindControl<TerminalChartControl>("MarketChart")!.OlderHistoryRequested += () => model.LoadOlderCommand.Execute(null);
        Opened += async (_, _) =>
        {
            model.StartMonitoring();
            UpdateTimeframeButtons();
            await EnsureHistoryRestoredAsync(activate: false);
        };
        Closed += async (_, _) => await model.DisposeAsync();
    }

    private async void ViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed || viewModel is null) return;
        if (args.PropertyName == nameof(TerminalViewModel.SelectedInstrument) && !viewModel.IsBitcoinSelected && btcArchiveActive)
            await SetBtcArchiveModeAsync(false);
        else if (args.PropertyName == nameof(TerminalViewModel.SelectedSignal) && viewModel.SelectedSignal is not null && btcArchiveActive)
            await SetBtcArchiveModeAsync(false);
        else if (args.PropertyName is nameof(TerminalViewModel.SelectedTimeframe) or nameof(TerminalViewModel.SelectedInstrument))
            UpdateTimeframeButtons();
    }

    private void HistoryIntervalChanged(string _) => UpdateTimeframeButtons();

    private async void SelectMarketTimeframe(object? sender, RoutedEventArgs args)
    {
        if (closed || viewModel is null || sender is not Button { Content: string tf }) return;
        if (btcArchiveActive && tf is "1h" or "4h" or "1d")
        {
            await SetBtcArchiveModeAsync(true, tf);
            return;
        }
        if (btcArchiveActive) await SetBtcArchiveModeAsync(false);
        viewModel.SelectedTimeframe = tf;
        UpdateTimeframeButtons();
    }

    private async void SelectHistoryTimeframe(object? sender, RoutedEventArgs args)
    {
        if (closed || viewModel is null || sender is not Button { Content: string tf }) return;
        if (!viewModel.IsBitcoinSelected) viewModel.SelectedSymbol = "BTCUSDT";
        await SetBtcArchiveModeAsync(true, tf);
    }

    private async void ToggleBtcArchive(object? sender, RoutedEventArgs args)
    {
        if (closed) return;
        bool target = this.FindControl<ToggleButton>("BtcArchiveToggle")!.IsChecked == true;
        string? initialInterval = target && viewModel?.SelectedTimeframe is "1h" or "4h" or "1d" ? viewModel.SelectedTimeframe : null;
        await SetBtcArchiveModeAsync(target, initialInterval);
    }

    private async Task SetBtcArchiveModeAsync(bool active, string? interval = null)
    {
        if (closed) return;
        btcArchiveActive = active;
        this.FindControl<ToggleButton>("BtcArchiveToggle")!.IsChecked = active;
        this.FindControl<Grid>("BtcHistoryLayer")!.IsVisible = active;
        await UpdateSignalChartAsync();
        if (!active)
        {
            history?.Deactivate();
            UpdateTimeframeButtons();
            return;
        }
        await EnsureHistoryRestoredAsync(activate: true, interval: interval);
        UpdateTimeframeButtons();
    }

    private void UpdateTimeframeButtons()
    {
        string activeTf = btcArchiveActive && history is not null ? history.ActiveInterval : viewModel?.SelectedTimeframe ?? "30m";
        SetActive("Tf30mButton", !btcArchiveActive && activeTf == "30m");
        SetActive("Tf1hButton", activeTf == "1h");
        SetActive("Tf4hButton", activeTf == "4h");
        SetActive("Tf1dButton", activeTf == "1d");
        SetActive("Tf1wButton", btcArchiveActive && activeTf == "1w");
        SetActive("Tf1MButton", btcArchiveActive && activeTf == "1M");
        this.FindControl<ToggleButton>("BtcArchiveToggle")!.IsChecked = btcArchiveActive;

        void SetActive(string name, bool isActive) =>
            this.FindControl<Button>(name)?.Classes.Set("active", isActive);
    }

    private async Task EnsureHistoryRestoredAsync(bool activate, string? interval = null)
    {
        await RunHistoryAsync(async () =>
        {
            if (!historyRestored)
            {
                historyRestored = true;
                string? path = historyPreferences.Read();
                if (path is not null && File.Exists(path))
                    await ShowHistoryAsync(path, remember: false, activate: activate, interval: interval);
            }
            else if (activate && history is not null)
            {
                await history.ActivateAsync(interval);
            }
        });
    }

    private async Task UpdateSignalChartAsync()
    {
        bool pro = this.FindControl<TabStrip>("SignalChartTabs")!.SelectedIndex == 0;
        bool showMarket = !btcArchiveActive;
        this.FindControl<SignalChartView>("SignalProChart")!.IsVisible = showMarket && pro;
        this.FindControl<TerminalChartControl>("MarketChart")!.IsVisible = showMarket && !pro;
        await this.FindControl<SignalChartView>("SignalProChart")!.SetActiveAsync(showMarket && pro);
    }

    private async void OpenHistoryCatalog(object? sender, RoutedEventArgs args)
    {
        Button? open = this.FindControl<Button>("OpenHistoryCatalogButton");
        if (open is not null) open.IsEnabled = false;
        history?.Deactivate();
        try
        {
            await RunHistoryAsync(async () =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "Локальный History catalog / workspace",
                    AllowMultiple = false,
                    FileTypeFilter = [new("History JSON") { Patterns = ["*.json"] }]
                });
                if (closed) return;
                if (files.Count == 0)
                {
                    if (btcArchiveActive && history is not null) await history.ActivateAsync();
                    return;
                }
                await ShowHistoryAsync(files[0].Path.LocalPath, remember: true, activate: btcArchiveActive);
            });
        }
        finally { if (open is not null) open.IsEnabled = true; }
    }

    private async Task ShowHistoryAsync(string path, bool remember, bool activate, string? interval = null)
    {
        HistoryLibraryCatalog[] libraries = HistoryWorkspaceCatalog.ReadLibraries(path);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (libraries.Any(c => !string.Equals(Path.GetFullPath(c.RepositoryRoot), Program.Options.RepositoryRoot, comparison)))
            throw new InvalidDataException("History catalog belongs to another checkout.");
        HistoryWorkspaceViewModel nextModel = new(new HistoryClient(Program.Options.RepositoryRoot), libraries);
        HistoryView? next = null;
        try
        {
            if (remember) historyPreferences.Save(path);
            next = new() { DataContext = nextModel };
        }
        finally { if (next is null) nextModel.Dispose(); }
        if (history is not null)
        {
            history.IntervalChanged -= HistoryIntervalChanged;
            history.OpenCatalogRequested -= OpenHistoryCatalog;
            history.Dispose();
        }
        history = next;
        history.IntervalChanged += HistoryIntervalChanged;
        history.OpenCatalogRequested += OpenHistoryCatalog;
        historyRestored = true;
        this.FindControl<ContentControl>("HistoryHost")!.Content = next;
        this.FindControl<TextBlock>("HistoryCatalogStatus")!.Text = string.Join(", ", libraries.Select(c => c.Series[0].Series.Instrument))
            + " · локальный каталог 2017–2026 · только чтение";
        this.FindControl<Border>("HistoryCatalogError")!.IsVisible = false;
        if (activate) await next.ActivateAsync(interval);
        UpdateTimeframeButtons();
    }

    private async Task RunHistoryAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or KeyNotFoundException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            this.FindControl<TextBlock>("HistoryCatalogErrorText")!.Text = "Каталог истории не открыт: " + error.GetType().Name
                + ". Выберите доступный локальный каталог; текущие данные сохранены.";
            this.FindControl<Border>("HistoryCatalogError")!.IsVisible = true;
            if (!closed && btcArchiveActive && history is not null) await history.ActivateAsync();
        }
    }
}
