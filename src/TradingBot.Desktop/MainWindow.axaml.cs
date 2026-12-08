using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly TabStrip workspaces;
    private readonly HistoryWorkspacePreferences historyPreferences;
    private HistoryView? history;
    private bool historyRestored;
    private bool closed;
    private bool savingWindowState, stateSaved;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        workspaces = this.FindControl<TabStrip>("WorkspaceTabs")!;
        historyPreferences = new(Program.Options.RepositoryRoot);
        workspaces.SelectionChanged += WorkspaceChanged;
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
            history?.Dispose();
            this.FindControl<SignalChartView>("SignalProChart")!.Dispose();
            this.FindControl<TerminalChartControl>("MarketChart")!.Dispose();
        };
    }

    public MainWindow(TerminalViewModel model) : this()
    {
        ArgumentNullException.ThrowIfNull(model);
        DataContext = model;
        this.FindControl<TerminalChartControl>("MarketChart")!.CursorChanged += text => model.CursorText = text;
        this.FindControl<TerminalChartControl>("MarketChart")!.OlderHistoryRequested += () => model.LoadOlderCommand.Execute(null);
        Opened += (_, _) => model.StartMonitoring();
        Closed += async (_, _) => await model.DisposeAsync();
    }

    private async void WorkspaceChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (closed || !ReferenceEquals(args.Source, workspaces)) return;
        bool showHistory = workspaces.SelectedIndex == 1;
        this.FindControl<Grid>("SignalWorkspace")!.IsVisible = !showHistory;
        this.FindControl<Grid>("HistoryWorkspace")!.IsVisible = showHistory;
        await UpdateSignalChartAsync();
        if (!showHistory) { history?.Deactivate(); return; }
        await RunHistoryAsync(async () =>
        {
            if (!historyRestored)
            {
                historyRestored = true;
                string? path = historyPreferences.Read();
                if (path is not null) await ShowHistoryAsync(path, remember: false);
            }
            else if (history is not null) await history.ActivateAsync();
        });
    }

    private async Task UpdateSignalChartAsync()
    {
        bool pro = this.FindControl<TabStrip>("SignalChartTabs")!.SelectedIndex == 0;
        this.FindControl<SignalChartView>("SignalProChart")!.IsVisible = pro;
        this.FindControl<TerminalChartControl>("MarketChart")!.IsVisible = !pro;
        await this.FindControl<SignalChartView>("SignalProChart")!.SetActiveAsync(workspaces.SelectedIndex == 0 && pro);
    }

    private async void OpenHistoryCatalog(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        Button open = this.FindControl<Button>("OpenHistoryCatalogButton")!;
        open.IsEnabled = false;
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
                    if (history is not null) await history.ActivateAsync();
                    return;
                }
                await ShowHistoryAsync(files[0].Path.LocalPath, remember: true);
            });
        }
        finally { open.IsEnabled = true; }
    }

    private async Task ShowHistoryAsync(string path, bool remember)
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
        history?.Dispose();
        history = next;
        historyRestored = true;
        this.FindControl<ContentControl>("HistoryHost")!.Content = next;
        this.FindControl<TextBlock>("HistoryCatalogStatus")!.Text = string.Join(", ", libraries.Select(c => c.Series[0].Series.Instrument))
            + " · локальный каталог · только чтение";
        this.FindControl<Border>("HistoryCatalogError")!.IsVisible = false;
        if (workspaces.SelectedIndex == 1) await next.ActivateAsync();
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
            if (!closed && workspaces.SelectedIndex == 1 && history is not null) await history.ActivateAsync();
        }
    }
}
